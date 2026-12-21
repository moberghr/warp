using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Warp.Core.Entities;
using Warp.Tests.Fixtures;
using Warp.Worker;

namespace Warp.Tests.Worker;

/// <summary>
/// Not a regression test: the cost of the start-up job type check (#558) on a deep backlog. Seeds 1,000,000 unfinished
/// jobs (enqueued, scheduled, processing, awaiting; 2 % unrouted messages; 40 types on 4 queues) beside 1,000,000
/// finished ones with set-based SQL, then times the check twice and prints the plan of each of its bounded statements (the oldest
/// rows of one kind and state) with their actual rows. Explicit, so it never runs in CI:
/// <c>dotnet test ... -- --filter-class "*UnhandledJobTypeMeasurement*" --explicit only</c>. Results go to the test
/// output and to <c>warp-unhandled-type-measure.txt</c> in the temp directory.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration", SkipSqlite = "an explicit measurement on the two server databases; its set-based seeding SQL is PostgreSQL and SQL Server only")]
public abstract class UnhandledJobTypeMeasurementTestsBase : IAsyncLifetime
{
    // Seeding two million rows is genuinely slow; this budget is for an explicit measurement, never a flake fix.
    private const int Budget = 900_000;

    private readonly IDatabaseFixture _fixture;

    protected UnhandledJobTypeMeasurementTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    // The fixture's reset runs under its default command timeout, which a two-million-row delete exceeds on SQL Server.
    public async ValueTask DisposeAsync()
    {
        var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await ctx.Set<Job>().ExecuteDeleteAsync(CancellationToken.None);
        await _fixture.ResetAsync();
    }

    [TimedFact(Budget, Explicit = true)]
    public async Task Measure_1M()
    {
        var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        var postgres = ctx.Database.ProviderName!.Contains("Npgsql", StringComparison.Ordinal);

        var seed = Stopwatch.StartNew();
        await Seed(ctx, 1_000_000, postgres);
        seed.Stop();

        var lines = new List<string> { $"{(postgres ? "PostgreSQL" : "SQL Server")}: 1,000,000 unfinished + 1,000,000 finished jobs, seeded in {seed.Elapsed.TotalSeconds:F1} s" };
        var check = new UnhandledJobTypeCheck(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceProviderIsService>(), NullLogger<UnhandledJobTypeCheck>.Instance);
        string[] queues = ["q0", "q1"];
        IReadOnlyList<UnhandledJobTypeFinding>? findings = null;
        for (var run = 1; run <= 2; run++)
        {
            var watch = Stopwatch.StartNew();
            findings = await check.RunAsync(_fixture.CreateContext(), Guid.NewGuid(), queues, Ct);
            watch.Stop();
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"  run {run}: {watch.ElapsedMilliseconds} ms, {findings?.Count} types reported, {findings?.Sum(x => x.Jobs):N0} jobs"));
        }

        var planned = _fixture.CreateContext();
        planned.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await planned.Database.OpenConnectionAsync(Ct);
        foreach (var (kind, state) in UnhandledJobTypeCheck.States)
        {
            lines.Add($"  {kind} / {state}, oldest {UnhandledJobTypeCheck.RowsPerState:N0}:");
            lines.Add(await Explain(UnhandledJobTypeCheck.OldestQuery(planned, kind, state, UnhandledJobTypeCheck.RowsPerState).CreateDbCommand(), postgres));
        }

        await planned.Database.CloseConnectionAsync();

        var report = string.Join(Environment.NewLine, lines);
        Xunit.TestContext.Current.TestOutputHelper?.WriteLine(report);
        await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "warp-unhandled-type-measure.txt"), report + Environment.NewLine, Ct);

        findings.ShouldNotBeNull();
        findings.Count.ShouldBeGreaterThan(0);
    }

    private static string Insert(IEntityType entity, bool postgres, params string[] properties)
    {
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        string Quote(string name) => postgres ? $"\"{name}\"" : $"[{name}]";
        var schema = entity.GetSchema();
        var tableName = schema is null ? Quote(table.Name) : $"{Quote(schema)}.{Quote(table.Name)}";
        var columns = string.Join(", ", properties.Select(x => Quote(entity.FindProperty(x)!.GetColumnName(table)!)));

        return $"INSERT INTO {tableName} ({columns})";
    }

    // Rows i = 1 .. 2 * count: odd i finished (Completed), even i unfinished. Of the unfinished: every 50th an enqueued
    // message, the rest jobs in Enqueued (60 %), Scheduled (20 %), Processing (10 %), Awaiting (10 %). 40 type names
    // that no assembly holds (so every one is reported), 4 queues, of which the check reads 2.
    private static async Task Seed(TestContext ctx, int count, bool postgres)
    {
        var job = ctx.Model.FindEntityType(typeof(Job))!;
        var total = count * 2;
        string Id(string i) => postgres ? $"md5('job' || ({i})::text)::uuid" : $"CONVERT(uniqueidentifier, HASHBYTES('MD5', CONCAT('job', {i})))";
        var numbers = postgres
            ? $"FROM generate_series(1::bigint, {total}) AS n(i)"
            : $"FROM (SELECT TOP ({total}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS bigint) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c) AS n";
        string Text(string expression) => postgres ? $"({expression})::text" : $"CAST({expression} AS varchar(10))";
        var concat = postgres ? "||" : "+";

        // One second apart, the newest last: the bounded read takes the oldest of each state.
        var now = postgres ? $"(now() - make_interval(secs => ({total} - i)::double precision))" : $"DATEADD(second, -CAST({total} - i AS int), SYSUTCDATETIME())";
        var unfinished = "(i % 2 = 0)";
        var message = $"({unfinished} AND i % 100 = 0)";
        var state = $"(CASE WHEN NOT {unfinished} THEN 4 WHEN {message} THEN 1 WHEN i % 20 < 12 THEN 1 WHEN i % 20 < 16 THEN 7 WHEN i % 20 < 18 THEN 3 ELSE 2 END)";

        var sql = $"""
            {Insert(job, postgres, nameof(Job.Id), nameof(Job.Kind), nameof(Job.Type), nameof(Job.CreateTime), nameof(Job.ScheduleTime), nameof(Job.CurrentState), nameof(Job.Queue), nameof(Job.JobCount), nameof(Job.CancellationMode))}
            SELECT
                {Id("i")},
                CASE WHEN {message} THEN 2 ELSE 1 END,
                'Gone.Type' {concat} {Text("i % 40")} {concat} ', Gone.Assembly, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null',
                {now},
                {now},
                {state},
                'q' {concat} {Text("(i / 2) % 4")},
                0,
                0
            {numbers}
            """;
        await ctx.Database.ExecuteSqlRawAsync(sql, Ct);

        // Fresh statistics, as autovacuum / auto-update would have them on a table that grew this large.
        await ctx.Database.ExecuteSqlRawAsync(postgres ? "ANALYZE" : "EXEC sp_updatestats", Ct);
    }

    // Runs the statement with its plan: EXPLAIN (ANALYZE, BUFFERS) on PostgreSQL, STATISTICS PROFILE (actual rows per
    // operator) on SQL Server.
    private static async Task<string> Explain(DbCommand command, bool postgres)
    {
        await using var owned = command;
        owned.CommandTimeout = 600;
        var text = new StringBuilder();
        text.AppendLine("  statement:").AppendLine(command.CommandText);
        var original = command.CommandText;
        if (postgres)
        {
            command.CommandText = "EXPLAIN (ANALYZE, BUFFERS) " + original;
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                text.AppendLine("    " + reader.GetString(0));
            }

            return text.ToString();
        }

        command.CommandText = "SET STATISTICS PROFILE ON; " + original + "; SET STATISTICS PROFILE OFF;";
        var watch = Stopwatch.StartNew();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            do
            {
                var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rowsColumn = names.IndexOf("Rows");
                var textColumn = names.IndexOf("StmtText");
                while (await reader.ReadAsync(Ct))
                {
                    if (rowsColumn >= 0 && textColumn >= 0)
                    {
                        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    rows {reader.GetValue(rowsColumn),10}  {reader.GetValue(textColumn)}"));
                    }
                }
            }
            while (await reader.NextResultAsync(Ct));
        }

        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    elapsed (with profile) {watch.ElapsedMilliseconds} ms"));

        return text.ToString();
    }
}
