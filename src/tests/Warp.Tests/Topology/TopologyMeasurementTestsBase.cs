using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Topology;

/// <summary>
/// Not a regression test: the cost measurement the topology spec asks for (§8.35, https://github.com/moberghr/warp/issues/432).
/// Seeds a day of jobs (10 % messages with 3 routed handlers each, 30 % published by a handler, the rest roots;
/// 5 % failed, 5 % enqueued; a terminal log per finished job; one outbound call per finished root job) with set-based SQL, then times the read for 1 h and
/// 24 h with a cold cache, twice (the second run has the database's buffers warm). Explicit, so it never runs in CI:
/// <c>dotnet test ... -- --filter-class "*TopologyMeasurement*" --explicit only</c>. Results go to the test output
/// and to <c>warp-topology-measure.txt</c> in the temp directory.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration", SkipSqlite = "an explicit measurement on the two server databases; its set-based seeding SQL is PostgreSQL and SQL Server only")]
public abstract class TopologyMeasurementTestsBase : IAsyncLifetime
{
    // Seeding a million rows is genuinely slow; this budget is for an explicit measurement, never a flake fix.
    private const int Budget = 900_000;

    private readonly IDatabaseFixture _fixture;

    protected TopologyMeasurementTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    // The fixture's reset runs under its default command timeout, which a million-row delete exceeds on SQL Server.
    public async ValueTask DisposeAsync()
    {
        var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await ctx.Set<JobLog>().ExecuteDeleteAsync(CancellationToken.None);
        await ctx.Set<AdapterCallLog>().ExecuteDeleteAsync(CancellationToken.None);
        await ctx.Set<Job>().ExecuteDeleteAsync(CancellationToken.None);
        await _fixture.ResetAsync();
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact(Budget, Explicit = true)]
    public async Task Measure_100k() => (await Measure(100_000)).ShouldAllBe(x => x > 0);

    [TimedFact(Budget, Explicit = true)]
    public async Task Measure_1M() => (await Measure(1_000_000)).ShouldAllBe(x => x > 0);

    private static string Insert(IEntityType entity, bool postgres, params string[] properties)
    {
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        string Quote(string name) => postgres ? $"\"{name}\"" : $"[{name}]";
        var schema = entity.GetSchema();
        var tableName = schema is null ? Quote(table.Name) : $"{Quote(schema)}.{Quote(table.Name)}";
        var columns = string.Join(", ", properties.Select(x => Quote(entity.FindProperty(x)!.GetColumnName(table)!)));

        return $"INSERT INTO {tableName} ({columns})";
    }

    // Returns the jobs read per run, so the test can assert every run saw the seeded data.
    private async Task<List<long>> Measure(int count)
    {
        var now = DateTime.UtcNow;
        var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        var postgres = ctx.Database.ProviderName!.Contains("Npgsql", StringComparison.Ordinal);

        var seed = Stopwatch.StartNew();
        await Seed(ctx, count, now, postgres);
        seed.Stop();

        var jobsRead = new List<long>();
        var lines = new List<string> { $"{(postgres ? "PostgreSQL" : "SQL Server")} {count:N0} jobs (+ terminal logs), seeded in {seed.Elapsed.TotalSeconds:F1} s" };
        foreach (var range in new[] { "1h", "24h" })
        {
            for (var run = 1; run <= 2; run++)
            {
                var time = new FakeTimeProvider(new DateTimeOffset(now));
                var service = new TopologyQueryService<TestContext>(_fixture.CreateContext(), time, new WarpConfiguration(), new TopologyCache(time), TopologyQueryService<TestContext>.DefaultMaxJobRows, TopologyQueryService<TestContext>.DefaultMaxAdapterRows);
                var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                var watch = Stopwatch.StartNew();
                var result = await service.GetTopology(new TopologyQuery { Range = range }, Ct);
                watch.Stop();
                var allocated = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / 1024d / 1024d;
                var jobs = result.Nodes
                    .Where(x => x.Kind is "job" or "message" or "batch")
                    .Sum(x => x.Count);
                var calls = result.Nodes
                    .Where(x => string.Equals(x.Kind, "adapter", StringComparison.Ordinal))
                    .Sum(x => x.Count);
                jobsRead.Add(jobs);

                lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {range} run {run}: {watch.ElapsedMilliseconds} ms, jobs read {jobs:N0}, calls read {calls:N0}, truncated {result.Truncated}, covered {(result.To - result.CoveredFrom).TotalMinutes:F0} min, {result.Nodes.Count} nodes / {result.Edges.Count} edges, allocated {allocated:F1} MB"));
            }
        }

        var report = string.Join(Environment.NewLine, lines);
        Xunit.TestContext.Current.TestOutputHelper?.WriteLine(report);
        await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "warp-topology-measure.txt"), report + Environment.NewLine, Ct);

        return jobsRead;
    }

    private static async Task Seed(TestContext ctx, int count, DateTime now, bool postgres)
    {
        var job = ctx.Model.FindEntityType(typeof(Job))!;
        var log = ctx.Model.FindEntityType(typeof(JobLog))!;
        var stepMicroseconds = 86_400_000_000L / count;

        // Rows i = 10 .. count + 9 (so every routed handler's message exists). Row i: i % 10 == 0 a message; 1..3 a handler routed from it; 4..6 a job published by handler i - 3; else a root.
        string Id(string prefix, string i) => postgres ? $"md5('{prefix}' || ({i})::text)::uuid" : $"CONVERT(uniqueidentifier, HASHBYTES('MD5', CONCAT('{prefix}', {i})))";
        var created = postgres
            ? $"(@base - make_interval(secs => ({count + 9} - i) * {stepMicroseconds} / 1000000.0))"
            : $"DATEADD(microsecond, -((({count + 9} - i) * {stepMicroseconds}) % 1000000), DATEADD(second, -((({count + 9} - i) * {stepMicroseconds}) / 1000000), @base))";
        var mod = "(i % 10)";
        var state = "(CASE WHEN i % 20 = 7 THEN 5 WHEN i % 20 = 13 THEN 1 ELSE 4 END)";
        var numbers = postgres
            ? $"FROM generate_series(10::bigint, {count + 9}) AS n(i)"
            : $"FROM (SELECT TOP ({count}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS bigint) + 9 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c) AS n";
        var concat = postgres ? "||" : "+";
        var text = postgres ? "(i % 5)::text" : "CAST(i % 5 AS varchar(10))";
        var handlerText = postgres ? $"{mod}::text" : $"CAST({mod} AS varchar(10))";

        var jobSql = $"""
            {Insert(job, postgres, nameof(Job.Id), nameof(Job.Kind), nameof(Job.Type), nameof(Job.HandlerType), nameof(Job.CreateTime), nameof(Job.ScheduleTime), nameof(Job.CurrentState), nameof(Job.Queue), nameof(Job.ParentJobId), nameof(Job.SpawnedByJobId), nameof(Job.TraceId), nameof(Job.JobCount), nameof(Job.CancellationMode))}
            SELECT
                {Id("job", "i")},
                CASE WHEN {mod} = 0 THEN 2 ELSE 1 END,
                CASE WHEN {mod} BETWEEN 4 AND 6 THEN 'Bench.Published' {concat} {handlerText}
                     WHEN {mod} BETWEEN 7 AND 9 THEN 'Bench.Root' {concat} {handlerText}
                     ELSE 'Bench.Message' {concat} {text} END,
                CASE WHEN {mod} BETWEEN 1 AND 3 THEN 'Bench.Handler' {concat} {handlerText} END,
                {created},
                {created},
                CASE WHEN {mod} = 0 THEN 4 ELSE {state} END,
                'default',
                CASE WHEN {mod} BETWEEN 1 AND 3 THEN {Id("job", $"i - {mod}")} END,
                CASE WHEN {mod} BETWEEN 4 AND 6 THEN {Id("job", "i - 3")} END,
                {Id("trace", $"i - {mod}")},
                0,
                0
            {numbers}
            """;

        var logSql = $"""
            {Insert(log, postgres, nameof(JobLog.Id), nameof(JobLog.JobId), nameof(JobLog.EventType), nameof(JobLog.Timestamp), nameof(JobLog.Level), nameof(JobLog.Message), nameof(JobLog.DurationMs))}
            SELECT
                {Id("log", "i")},
                {Id("job", "i")},
                CASE WHEN {state} = 5 THEN 'Failed' ELSE 'Completed' END,
                {created},
                'Information',
                'done',
                (i % 997) + 1
            {numbers}
            WHERE {mod} <> 0 AND {state} <> 1
            """;

        var basis = postgres
            ? (object)new Npgsql.NpgsqlParameter("base", now)
            : new Microsoft.Data.SqlClient.SqlParameter("@base", System.Data.SqlDbType.DateTime2) { Value = now };
        await ctx.Database.ExecuteSqlRawAsync(jobSql, [basis], Ct);

        var logBasis = postgres
            ? (object)new Npgsql.NpgsqlParameter("base", now)
            : new Microsoft.Data.SqlClient.SqlParameter("@base", System.Data.SqlDbType.DateTime2) { Value = now };
        await ctx.Database.ExecuteSqlRawAsync(logSql, [logBasis], Ct);

        // One outbound call per root job (30 %), made at the end of its execution, on the root's trace.
        ctx.Set<AdapterDefinition>().Add(new AdapterDefinition { Name = "bench-api", FirstSeenAt = now.AddDays(-1), LastSeenAt = now });
        await ctx.SaveChangesAsync(Ct);
        var call = ctx.Model.FindEntityType(typeof(AdapterCallLog))!;
        var traceHex = postgres
            ? $"replace(({Id("trace", $"i - {mod}")})::text, '-', '')"
            : $"LOWER(REPLACE(CONVERT(varchar(36), {Id("trace", $"i - {mod}")}), '-', ''))";
        var callSql = $"""
            {Insert(call, postgres, nameof(AdapterCallLog.Id), nameof(AdapterCallLog.AdapterName), nameof(AdapterCallLog.Operation), nameof(AdapterCallLog.Timestamp), nameof(AdapterCallLog.DurationMs), nameof(AdapterCallLog.Attempts), nameof(AdapterCallLog.Outcome), nameof(AdapterCallLog.MachineName), nameof(AdapterCallLog.TraceId))}
            SELECT
                {Id("call", "i")},
                'bench-api',
                CASE WHEN i % 2 = 0 THEN 'Get' ELSE 'Post' END,
                {created},
                (i % 97) + 1,
                1,
                CASE WHEN i % 50 = 7 THEN 2 ELSE 1 END,
                'bench',
                {traceHex}
            {numbers}
            WHERE {mod} BETWEEN 7 AND 9 AND {state} <> 1
            """;
        var callBasis = postgres
            ? (object)new Npgsql.NpgsqlParameter("base", now)
            : new Microsoft.Data.SqlClient.SqlParameter("@base", System.Data.SqlDbType.DateTime2) { Value = now };
        await ctx.Database.ExecuteSqlRawAsync(callSql, [callBasis], Ct);

        // Fresh statistics, as autovacuum/auto-update would have after a day of traffic.
        await ctx.Database.ExecuteSqlRawAsync(postgres ? "ANALYZE" : "EXEC sp_updatestats", Ct);
    }
}
