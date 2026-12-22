using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Worker.Services;

namespace Warp.Tests.Scheduling;

/// <summary>
/// Not a regression test: the cost of keeping a running parent's children out of ExpirationCleanup (#578). Seeds
/// 1,000,000 standalone completed jobs (half expired), 10,000 completed batches with 10 completed children each, and
/// one running batch whose 100,000 completed children hold the OLDEST expiries (the worst case: both passes meet them
/// first), then prints each delete-selection statement, before (no parent predicate) and after, with its plan and
/// actual rows. Explicit, so it never runs in CI:
/// <c>dotnet test ... -- --filter-class "*ExpirationCleanupMeasurement*" --explicit only</c>. Results go to the test
/// output and to <c>warp-expiration-cleanup-measure.txt</c> in the temp directory.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration", SkipSqlite = "an explicit measurement on the two server databases; its set-based seeding SQL is PostgreSQL and SQL Server only")]
public abstract class ExpirationCleanupMeasurementTestsBase : IAsyncLifetime
{
    // Seeding 1.2 million rows is genuinely slow; this budget is for an explicit measurement, never a flake fix.
    private const int Budget = 900_000;
    private const int Standalone = 1_000_000;
    private const int EndedBatches = 10_000;
    private const int HeldChildren = 100_000;

    private readonly IDatabaseFixture _fixture;

    protected ExpirationCleanupMeasurementTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    // The fixture's reset runs under its default command timeout, which a million-row delete exceeds on SQL Server.
    public async ValueTask DisposeAsync()
    {
        var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await ctx.Set<Job>()
            .Where(x => x.ParentJobId != null)
            .ExecuteDeleteAsync(CancellationToken.None);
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
        await Seed(ctx, postgres);
        seed.Stop();

        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"{(postgres ? "PostgreSQL" : "SQL Server")}: {Standalone:N0} standalone + {EndedBatches:N0} ended batches x 10 + 1 running batch x {HeldChildren:N0} (oldest expiries), seeded in {seed.Elapsed.TotalSeconds:F1} s"),
        };

        var planned = _fixture.CreateContext();
        planned.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await planned.Database.OpenConnectionAsync(Ct);
        var now = DateTime.UtcNow;
        var firstAgeBatch = await ExpirationCleanup<TestContext>.ExpiredJobsQuery(planned, now, 1000, null).ToListAsync(Ct);
        var firstBatch = await ExpirationCleanup<TestContext>.OldestExpirableJobsQuery(planned, 1000, null).ToListAsync(Ct);
        var statements = new (string Name, IQueryable Query)[]
        {
            ("age pass, before", Before(planned).Where(x => x.ExpireAt < now).Select(x => x.Id).Take(1000)),
            ("age pass, after, first batch of a run", ExpirationCleanup<TestContext>.ExpiredJobsQuery(planned, now, 1000, null)),
            ("age pass, after, next batch (from the first batch's last expiry)", ExpirationCleanup<TestContext>.ExpiredJobsQuery(planned, now, 1000, firstAgeBatch[^1].ExpireAt)),
            ("count, before", planned.Set<Job>().Where(x => x.ExpireAt != null).Select(x => x.Id)),
            ("count, after", ExpirationCleanup<TestContext>.CountedQuery(planned).Select(x => x.Id)),
            ("count trim, before", Before(planned).OrderBy(x => x.ExpireAt).Select(x => x.Id).Take(1000)),
            ("count trim, after, first batch of a pass", ExpirationCleanup<TestContext>.OldestExpirableJobsQuery(planned, 1000, null)),
            ("count trim, after, next batch (from the first batch's last expiry)", ExpirationCleanup<TestContext>.OldestExpirableJobsQuery(planned, 1000, firstBatch[^1].ExpireAt)),
            ("age pass, next batch with an (ExpireAt, Id) cursor (considered, not used)", TieBroken(planned, now, firstAgeBatch[^1].ExpireAt, firstAgeBatch[^1].Id)),
        };
        foreach (var (name, query) in statements)
        {
            lines.Add($"  {name}:");
            var command = query.CreateDbCommand();
            if (name.StartsWith("count,", StringComparison.Ordinal))
            {
                command.CommandText = $"SELECT COUNT(*) FROM ({command.CommandText}) AS q";
            }

            lines.Add(await Explain(command, postgres));
        }

        await planned.Database.CloseConnectionAsync();

        var report = string.Join(Environment.NewLine, lines);
        Xunit.TestContext.Current.TestOutputHelper?.WriteLine(report);
        await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "warp-expiration-cleanup-measure.txt"), report + Environment.NewLine, Ct);

        firstBatch.Count.ShouldBe(1000);
    }

    // A cursor on (ExpireAt, Id), measured against the inclusive expiry cursor the passes use (review of #578).
    private static IQueryable<Guid> TieBroken(DbContext context, DateTime now, DateTime from, Guid id) =>
        ExpirationCleanup<TestContext>.ExpirableQuery(context)
            .Where(x => x.ExpireAt < now)
            .Where(x => x.ExpireAt >= from)
            .Where(x => x.ExpireAt > from || x.Id.CompareTo(id) > 0)
            .OrderBy(x => x.ExpireAt)
            .ThenBy(x => x.Id)
            .Select(x => x.Id)
            .Take(1000);

    // The statements as they were before #578: no parent predicate. The count before #578 was every row with an
    // expiry (no leaf predicate), written out where it is measured.
    private static IQueryable<Job> Before(DbContext context) =>
        context.Set<Job>()
            .Where(x => x.ExpireAt != null)
            .Where(x => !x.ChildJobs.Any());

    private static string Table(IEntityType entity, bool postgres)
    {
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var schema = entity.GetSchema();

        return schema is null ? Quote(table.Name, postgres) : $"{Quote(schema, postgres)}.{Quote(table.Name, postgres)}";
    }

    private static string Column(IEntityType entity, string property, bool postgres)
    {
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());

        return Quote(entity.FindProperty(property)!.GetColumnName(table)!, postgres);
    }

    private static string Quote(string name, bool postgres) => postgres ? $"\"{name}\"" : $"[{name}]";

    // Expiry is "seconds from now": negative = expired. Running batch's children: -2,000,000 - i (oldest of all).
    // Standalone i: i - 500,000 (half expired). Ended batch b: parent -1,500,000 + b (expired, has children), its ten
    // children -1,400,000 + 10 b + k.
    private static async Task Seed(TestContext ctx, bool postgres)
    {
        var job = ctx.Model.FindEntityType(typeof(Job))!;
        var table = Table(job, postgres);
        var columns = string.Join(", ", new[] { nameof(Job.Id), nameof(Job.Kind), nameof(Job.CreateTime), nameof(Job.ScheduleTime), nameof(Job.CurrentState), nameof(Job.Queue), nameof(Job.JobCount), nameof(Job.CancellationMode), nameof(Job.ParentJobId), nameof(Job.ExpireAt) }
            .Select(x => Column(job, x, postgres)));
        string Id(string tag, string i) => postgres ? $"md5('{tag}' || ({i})::text)::uuid" : $"CONVERT(uniqueidentifier, HASHBYTES('MD5', CONCAT('{tag}', {i})))";
        string Numbers(long total) => postgres
            ? $"FROM generate_series(1::bigint, {total}) AS n(i)"
            : $"FROM (SELECT TOP ({total}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS bigint) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c) AS n";
        string At(string seconds) => postgres ? $"(now() + make_interval(secs => ({seconds})::double precision))" : $"DATEADD(second, CAST({seconds} AS int), SYSUTCDATETIME())";
        var now = postgres ? "now()" : "SYSUTCDATETIME()";

        string Insert(string id, int kind, int state, string parent, string expireAt, long total, int jobCount = 0) => $"""
            INSERT INTO {table} ({columns})
            SELECT {id}, {kind}, {now}, {now}, {state}, 'default', {jobCount}, 0, {parent}, {expireAt}
            {Numbers(total)}
            """;

        // The running batch, then its children.
        await ctx.Database.ExecuteSqlRawAsync(Insert(Id("running", "1"), (int)JobKind.Batch, (int)State.Processing, "NULL", "NULL", 1, HeldChildren), Ct);
        await ctx.Database.ExecuteSqlRawAsync(Insert(Id("held", "i"), (int)JobKind.Job, (int)State.Completed, Id("running", "1"), At("-2000000 - i"), HeldChildren), Ct);
        await ctx.Database.ExecuteSqlRawAsync(Insert(Id("solo", "i"), (int)JobKind.Job, (int)State.Completed, "NULL", At($"i - {Standalone / 2}"), Standalone), Ct);
        await ctx.Database.ExecuteSqlRawAsync(Insert(Id("ended", "i"), (int)JobKind.Batch, (int)State.Completed, "NULL", At("-1500000 + i"), EndedBatches, 10), Ct);
        await ctx.Database.ExecuteSqlRawAsync(Insert(Id("child", "i"), (int)JobKind.Job, (int)State.Completed, Id("ended", "(i - 1) / 10 + 1"), At("-1400000 + i"), EndedBatches * 10), Ct);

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

        // Plain runs first: the second is the warm time, without the cost of collecting a plan.
        long plain = 0;
        for (var run = 0; run < 2; run++)
        {
            var timer = Stopwatch.StartNew();
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                while (await reader.ReadAsync(Ct))
                {
                }
            }

            plain = timer.ElapsedMilliseconds;
        }

        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    warm, no plan: {plain} ms"));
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
