using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Warp.Core;
using Warp.Core.Logging;
using Warp.Provider.PostgreSql;
using Warp.Provider.SqlServer;
using Warp.Worker;

namespace Warp.ServerBenchmarks.Lab;

/// <summary>
/// Which part of an idle Warp server issues its statements (#353): every server task, the heartbeat, the lease
/// scheduler's claims, the worker polls and the background-service host, per second, on an idle server or
/// cluster.
/// <para>
/// A statement is attributed on the client, to the <c>warp.server_task &lt;name&gt;</c> span it ran under
/// (the scheduler and the heartbeat loop start one around every run); a statement outside any span is
/// classified by its text. Commands are seen through Npgsql's activity source and SqlClient's diagnostic
/// listener, so the raw-connection statements (the lease claims, the heartbeat) count too; transaction
/// begin and commit through an EF interceptor on the server context. The database's own count (PostgreSQL
/// <c>pg_stat_statements</c>, SQL Server Query Store) is printed beside the client's as a check that nothing
/// was missed.
/// </para>
/// </summary>
public static partial class IdleAttributionProbe
{
    private const string OutsideTask = "(outside a task span)";

    public static async Task RunAsync(
        bool sqlServer, int servers, bool push, bool useDispatcher, int workerCount, TimeSpan settle, TimeSpan window)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        await using var database = sqlServer ? (IAsyncDisposable)new MsSqlBuilder().Build() : new PostgreSqlBuilder()
            .WithImage("postgres:latest")
            .WithCommand("-c", "shared_preload_libraries=pg_stat_statements", "-c", "pg_stat_statements.track=top")
            .Build();
        var connectionString = sqlServer
            ? await StartSqlServerAsync((MsSqlContainer)database)
            : await StartPostgresAsync((PostgreSqlContainer)database);

        using var tally = new Tally(sqlServer);
        var hosts = Enumerable.Range(0, servers)
            .Select(_ => BuildHost(connectionString, sqlServer, push, useDispatcher, workerCount, tally))
            .ToList();

        await using (var scope = hosts[0].Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TestContext>().Database.EnsureCreatedAsync();
        }

        foreach (var host in hosts)
        {
            await host.StartAsync();
        }

        try
        {
            Console.WriteLine(
                $"{(sqlServer ? "SQL Server" : "PostgreSQL")}, {servers} server(s), {workerCount} workers, "
                + $"dispatcher={useDispatcher}, push={push}: settling {settle.TotalSeconds:N0}s, measuring {window.TotalSeconds:N0}s.");
            await Task.Delay(settle);

            await ResetServerCountAsync(connectionString, sqlServer);
            tally.Start();
            var stopwatch = Stopwatch.StartNew();
            await Task.Delay(window);
            tally.Stop();
            stopwatch.Stop();

            var serverCount = await ReadServerCountAsync(connectionString, sqlServer);
            var queryStore = sqlServer ? await ReadQueryStoreAsync(connectionString, tally) : null;
            Report(tally, stopwatch.Elapsed.TotalSeconds, serverCount, queryStore);
        }
        finally
        {
            foreach (var host in hosts)
            {
                try
                {
                    await host.StopAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  teardown: host stop failed: {ex.Message}");
                }

                host.Dispose();
            }
        }
    }

    private static void Report(Tally tally, double seconds, long? serverCount, Dictionary<string, long>? queryStore)
    {
        var sqlServer = queryStore != null;
        var bySource = tally.Commands
            .GroupBy(x => x.Key.Source, StringComparer.Ordinal)
            .Select(x =>
                new
                {
                    Source = x.Key,
                    Commands = x.Sum(y => y.Value),
                    Transactions = tally.Transactions.GetValueOrDefault(x.Key),
                })
            .Concat(tally.Transactions.Keys
                .Concat(queryStore?.Keys ?? Enumerable.Empty<string>())
                .Distinct(StringComparer.Ordinal)
                .Where(x => !tally.Commands.Keys.Any(y => string.Equals(y.Source, x, StringComparison.Ordinal)))
                .Select(x =>
                    new
                    {
                        Source = x,
                        Commands = 0L,
                        Transactions = tally.Transactions.GetValueOrDefault(x),
                    }))
            .Select(x =>
                new
                {
                    x.Source,
                    x.Commands,
                    x.Transactions,

                    // pg_stat_statements counts BEGIN and COMMIT as statements. Query Store does not, and counts
                    // each statement of a batch, so its own executions are mapped back to the batches' sources.
                    Statements = queryStore?.GetValueOrDefault(x.Source) ?? (x.Commands + (2 * x.Transactions)),
                })
            .OrderByDescending(x => x.Statements)
            .ToList();
        var total = bySource.Sum(x => x.Statements);

        Console.WriteLine();
        Console.WriteLine("| Source | Commands/s | Transactions/s | Statements/s | Share |");
        Console.WriteLine("|---|---:|---:|---:|---:|");
        foreach (var row in bySource)
        {
            Console.WriteLine(
                $"| {row.Source} | {row.Commands / seconds:0.000} | {row.Transactions / seconds:0.000} | "
                + $"{row.Statements / seconds:0.000} | {row.Statements / (double)Math.Max(total, 1):P1} |");
        }

        Console.WriteLine($"| **Total (client)** | | | **{total / seconds:0.000}** | |");
        var counter = sqlServer ? "Query Store" : "pg_stat_statements";
        var counted = serverCount is { } x ? (x / seconds).ToString("0.000", CultureInfo.InvariantCulture) : "n/a";
        Console.WriteLine($"| Database's own count ({counter}) | | | {counted} | |");

        Console.WriteLine();
        Console.WriteLine("Statements by source and text (calls in the window):");
        foreach (var group in tally.Commands
                     .OrderBy(x => x.Key.Source, StringComparer.Ordinal)
                     .ThenByDescending(x => x.Value))
        {
            Console.WriteLine($"  {group.Value,6}  {group.Key.Source,-28} {group.Key.Text}");
        }
    }

    private static IHost BuildHost(
        string connectionString, bool sqlServer, bool push, bool useDispatcher, int workerCount, Tally tally)
    {
        return Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Error))
            .ConfigureServices(services =>
            {
                services.AddDbContext<TestContext>(options =>
                {
                    if (sqlServer)
                    {
                        options.UseSqlServer(connectionString);

                        return;
                    }

                    options.UseLabNpgsql(connectionString).UseSnakeCaseNamingConvention();
                });

                // Shipped intervals, as the idle benchmarks measure; only the shape below varies.
                services.AddWarpServer<TestContext>(config =>
                {
                    if (sqlServer)
                    {
                        config.UseSqlServer();
                    }
                    else
                    {
                        config.UsePostgreSql();
                    }

                    config.WorkerCount = workerCount;
                    config.Queues = ["default"];
                    config.UseDispatcher = useDispatcher;
                    if (push)
                    {
                        config.UseDatabasePush();
                    }
                });

                // Transactions on the server context are counted by an interceptor the configurator adds.
                var configurator = services.Last(x => x.ServiceType == typeof(IWarpServerContextConfigurator));
                services.Remove(configurator);
                var inner = (IWarpServerContextConfigurator)configurator.ImplementationInstance!;
                services.AddSingleton<IWarpServerContextConfigurator>(new CountingConfigurator(inner, tally));
            })
            .Build();
    }

    private static async Task<string> StartPostgresAsync(PostgreSqlContainer container)
    {
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS pg_stat_statements;", connection);
        await command.ExecuteNonQueryAsync();

        return connectionString;
    }

    private static async Task<string> StartSqlServerAsync(MsSqlContainer container)
    {
        await container.StartAsync();
        var builder = new SqlConnectionStringBuilder(container.GetConnectionString());
        var admin = new SqlConnectionStringBuilder(builder.ConnectionString) { InitialCatalog = "master" };
        await using (var connection = new SqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE DATABASE [warpidle];
                ALTER DATABASE [warpidle] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE;
                ALTER DATABASE [warpidle] SET QUERY_STORE = ON (
                    OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL, INTERVAL_LENGTH_MINUTES = 1,
                    MAX_STORAGE_SIZE_MB = 2048, SIZE_BASED_CLEANUP_MODE = OFF);
                """;
            await command.ExecuteNonQueryAsync();
        }

        builder.InitialCatalog = "warpidle";

        return builder.ConnectionString;
    }

    private static async Task ResetServerCountAsync(string connectionString, bool sqlServer)
    {
        if (sqlServer)
        {
            await ExecuteSqlServerAsync(connectionString, "EXEC sys.sp_query_store_flush_db; ALTER DATABASE CURRENT SET QUERY_STORE CLEAR;");

            return;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_stat_statements_reset();", connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Query Store's executions per source: each statement it recorded is found in a batch the client saw, by
    /// its tail (its head carries the parameter declarations), and counted to that batch's source.
    /// </summary>
    private static async Task<Dictionary<string, long>> ReadQueryStoreAsync(string connectionString, Tally tally)
    {
        const string sql = """
            SELECT t.query_sql_text, SUM(rs.count_executions)
            FROM sys.query_store_runtime_stats rs
            JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
            JOIN sys.query_store_query q ON q.query_id = p.query_id
            JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
            WHERE t.query_sql_text NOT LIKE N'%query_store%'
            GROUP BY t.query_sql_text;
            """;
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var text = Whitespace().Replace(reader.GetString(0), " ").Trim();
            var calls = reader.GetInt64(1);
            var probe = text.Length <= 60 ? text : text[^60..];
            var source = tally.Batches
                .Where(x => x.Key.Contains(probe, StringComparison.Ordinal))
                .Select(x => x.Value)
                .FirstOrDefault() ?? "(Query Store, unmatched)";
            if (string.Equals(source, "(Query Store, unmatched)", StringComparison.Ordinal))
            {
                Console.WriteLine($"  unmatched in Query Store: {calls,5}  {(text.Length <= 140 ? text : text[..139])}");
            }

            result[source] = result.GetValueOrDefault(source) + calls;
        }

        return result;
    }

    private static async Task<long?> ReadServerCountAsync(string connectionString, bool sqlServer)
    {
        try
        {
            if (sqlServer)
            {
                const string queryStore = """
                    EXEC sys.sp_query_store_flush_db;
                    SELECT COALESCE(SUM(rs.count_executions), 0)
                    FROM sys.query_store_runtime_stats rs
                    JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
                    JOIN sys.query_store_query q ON q.query_id = p.query_id
                    JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
                    WHERE t.query_sql_text NOT LIKE N'%query_store%';
                    """;

                return await ExecuteSqlServerAsync(connectionString, queryStore);
            }

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COALESCE(SUM(calls), 0)::bigint FROM pg_stat_statements
                WHERE query NOT LIKE '%pg_stat_statements%' AND query NOT LIKE '%pg_stat_activity%';
                """,
                connection);

            return (long)(await command.ExecuteScalarAsync())!;
        }
        catch (DbException ex)
        {
            Console.WriteLine($"  database count failed: {ex.Message}");

            return null;
        }
    }

    private static async Task<long> ExecuteSqlServerAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = await command.ExecuteScalarAsync();

        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>The task span a statement ran under, or its kind by text when it ran outside one.</summary>
    private static string SourceOf(Activity? activity, string sql)
    {
        for (var current = activity; current != null; current = current.Parent)
        {
            if (current.GetTagItem(WarpTelemetryAttributes.WarpTaskName) is string task)
            {
                return task;
            }
        }

        return Classify(sql);
    }

    private static string Classify(string sql)
    {
        var text = sql.ToLowerInvariant();
        if (text.Contains("cluster_task", StringComparison.Ordinal) || text.Contains("clustertask", StringComparison.Ordinal))
        {
            return "lease scheduler (claims)";
        }

        if (text.Contains("background_service", StringComparison.Ordinal) || text.Contains("backgroundservice", StringComparison.Ordinal))
        {
            return "background-service host";
        }

        if (text.Contains("enable_sort", StringComparison.Ordinal)
            || (text.Contains("current_state", StringComparison.Ordinal) && text.Contains("queue", StringComparison.Ordinal))
            || (text.Contains("currentstate", StringComparison.Ordinal) && text.Contains("queue", StringComparison.Ordinal)))
        {
            return "worker polls (claim)";
        }

        if (text.Contains("waitfor", StringComparison.Ordinal) || text.StartsWith("listen", StringComparison.Ordinal)
            || text.Contains("pg_notify", StringComparison.Ordinal) || text.Contains("conversation", StringComparison.Ordinal))
        {
            return "push transport";
        }

        return OutsideTask;
    }

    private static string Normalize(string sql)
    {
        var text = Whitespace().Replace(sql, " ").Trim();

        return text.Length <= 140 ? text : text[..139] + "…";
    }

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();

    private sealed class Tally : IDisposable, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        private readonly ActivityListener _listener;
        private readonly IDisposable? _subscription;
        private readonly List<IDisposable> _sqlClient = [];
        private volatile bool _on;

        public Tally(bool sqlServer)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = x => string.Equals(x.Name, WarpTelemetry.ServiceName, StringComparison.Ordinal)
                                      || (!sqlServer && string.Equals(x.Name, "Npgsql", StringComparison.Ordinal)),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = OnNpgsqlStopped,
            };
            ActivitySource.AddActivityListener(_listener);
            if (sqlServer)
            {
                _subscription = DiagnosticListener.AllListeners.Subscribe(this);
            }
        }

        public ConcurrentDictionary<(string Source, string Text), long> Commands { get; } = new();

        public ConcurrentDictionary<string, long> Transactions { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, string> Batches { get; } = new(StringComparer.Ordinal);

        public void Start() => _on = true;

        public void Stop() => _on = false;

        public void CountTransaction()
        {
            if (_on)
            {
                Transactions.AddOrUpdate(SourceOf(Activity.Current, string.Empty), 1, (_, x) => x + 1);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _subscription?.Dispose();
            foreach (var x in _sqlClient)
            {
                x.Dispose();
            }
        }

        void IObserver<DiagnosticListener>.OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
            {
                lock (_sqlClient)
                {
                    _sqlClient.Add(value.Subscribe(this));
                }
            }
        }

        void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> value)
        {
            if (!_on || !value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal))
            {
                return;
            }

            if (value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is DbCommand command)
            {
                Count(Activity.Current, command.CommandText);
            }
        }

        void IObserver<DiagnosticListener>.OnCompleted()
        {
        }

        void IObserver<DiagnosticListener>.OnError(Exception error)
        {
        }

        void IObserver<KeyValuePair<string, object?>>.OnCompleted()
        {
        }

        void IObserver<KeyValuePair<string, object?>>.OnError(Exception error)
        {
        }

        private void OnNpgsqlStopped(Activity activity)
        {
            if (!_on || !string.Equals(activity.Source.Name, "Npgsql", StringComparison.Ordinal))
            {
                return;
            }

            var statement = activity.GetTagItem("db.statement") as string ?? activity.GetTagItem("db.query.text") as string;
            if (!string.IsNullOrEmpty(statement))
            {
                Count(activity.Parent, statement);
            }
        }

        private void Count(Activity? activity, string sql)
        {
            var source = SourceOf(activity, sql);
            Commands.AddOrUpdate((source, Normalize(sql)), 1, (_, x) => x + 1);
            Batches.TryAdd(Whitespace().Replace(sql, " ").Trim(), source);
        }
    }

    private sealed class CountingConfigurator(IWarpServerContextConfigurator inner, Tally tally) : IWarpServerContextConfigurator
    {
        public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
        {
            inner.Configure(optionsBuilder, applicationServices);
            optionsBuilder.AddInterceptors(new TransactionCounter(tally));
        }

        public bool Supports(DbContextOptions applicationOptions) => inner.Supports(applicationOptions);
    }

    private sealed class TransactionCounter(Tally tally) : DbTransactionInterceptor
    {
        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            tally.CountTransaction();

            return ValueTask.FromResult(result);
        }

        public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
        {
            tally.CountTransaction();

            return result;
        }
    }
}
