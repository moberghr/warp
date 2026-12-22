using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Warp.Core;
using Warp.Provider.PostgreSql;
using Warp.Provider.SqlServer;

namespace Warp.FaultSuite.Controller;

/// <summary>The database a run is on, chosen by its image (<c>--image=</c>).</summary>
public enum SuiteProviderKind
{
    PostgreSql = 1,
    SqlServer = 2,
}

/// <summary>
/// Everything that differs between the suite's databases, in one place: the run's image decides it, and a worker
/// reads it back from its connection string (PostgreSQL's names its <c>Host</c>, SQL Server's its <c>Server</c> or
/// <c>Data Source</c>), so no process needs a setting of its own for it.
/// </summary>
public static class SuiteProvider
{
    public static SuiteProviderKind FromImage(string image) =>
        image.Contains("mssql", StringComparison.OrdinalIgnoreCase) ? SuiteProviderKind.SqlServer : SuiteProviderKind.PostgreSql;

    public static SuiteProviderKind Of(string connectionString) =>
        connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase) ? SuiteProviderKind.PostgreSql : SuiteProviderKind.SqlServer;

    /// <summary>The application context's options, with the suite's naming convention.</summary>
    public static DbContextOptionsBuilder UseSuiteDatabase(this DbContextOptionsBuilder builder, string connectionString) =>
        (Of(connectionString) == SuiteProviderKind.PostgreSql
            ? builder.UseNpgsql(connectionString)
            : builder.UseSqlServer(connectionString))
        .UseSnakeCaseNamingConvention();

    /// <summary>Warp's provider for the connection string's database.</summary>
    public static IWarpBuilder<TContext> UseSuiteProvider<TContext>(this IWarpBuilder<TContext> builder, string connectionString)
        where TContext : DbContext =>
        Of(connectionString) == SuiteProviderKind.PostgreSql ? builder.UsePostgreSql() : builder.UseSqlServer();

    /// <summary>The database's own clock, UTC, as one value named <c>Value</c>.</summary>
    public static string NowSql(string connectionString) =>
        Of(connectionString) == SuiteProviderKind.PostgreSql ? "SELECT now() AS \"Value\"" : "SELECT SYSUTCDATETIME() AS [Value]";

    /// <summary>The database's host and port.</summary>
    public static (string Host, int Port) Target(string connectionString)
    {
        if (Of(connectionString) == SuiteProviderKind.PostgreSql)
        {
            var postgres = new NpgsqlConnectionStringBuilder(connectionString);

            return (postgres.Host!, postgres.Port);
        }

        var source = new SqlConnectionStringBuilder(connectionString).DataSource.Split(',');

        return (source[0], source.Length > 1 ? int.Parse(source[1], System.Globalization.CultureInfo.InvariantCulture) : 1433);
    }

    /// <summary>The connection string pointed at a relay on the loopback port <paramref name="port"/>.</summary>
    // On SQL Server the relayed connection is not encrypted after the login, so the relay can find a statement's text
    // (RelayMode.DropRepliesAfterMarker); the PostgreSQL container uses no TLS.
    public static string ThroughRelay(string connectionString, int port) =>
        Of(connectionString) == SuiteProviderKind.PostgreSql
            ? new NpgsqlConnectionStringBuilder(connectionString) { Host = "127.0.0.1", Port = port }.ConnectionString
            : new SqlConnectionStringBuilder(connectionString) { DataSource = $"127.0.0.1,{port}", Encrypt = SqlConnectionEncryptOption.Optional }.ConnectionString;

    /// <summary>Forgets every pooled connection, after the database went away under them.</summary>
    public static void ClearPools()
    {
        NpgsqlConnection.ClearAllPools();
        SqlConnection.ClearAllPools();
    }

    /// <summary>
    /// Deadlocks the database has broken so far: on PostgreSQL this database's own count; on SQL Server the server's
    /// (the run's container is the suite's alone, so a difference over a trial is that trial's).
    /// </summary>
    public static string DeadlocksSql(string connectionString) =>
        Of(connectionString) == SuiteProviderKind.PostgreSql
            ? "SELECT deadlocks AS \"Value\" FROM pg_stat_database WHERE datname = current_database()"
            : "SELECT cntr_value AS [Value] FROM sys.dm_os_performance_counters WHERE counter_name = 'Number of Deadlocks/sec' AND instance_name = '_Total'";
}
