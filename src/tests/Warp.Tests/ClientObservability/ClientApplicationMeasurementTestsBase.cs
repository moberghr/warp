using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// Not a regression test: what the frontend reads cost (§8.23/§8.27) with two applications at the default cap of stored
/// events, one that fills it within a day and one that takes a week. Every statement is captured, then run once more for
/// its actual plan. Explicit, so it never runs in CI:
/// <c>dotnet test ... -- --filter-class "*ClientApplicationMeasurement*" --explicit only</c>. Results go to the test
/// output and to <c>warp-client-measure.txt</c> in the temp directory.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration", SkipSqlite = "an explicit measurement on the two server databases; it reads their actual plans")]
public abstract partial class ClientApplicationMeasurementTestsBase : IAsyncLifetime
{
    // Seeding is genuinely slow; this budget is for an explicit measurement, never a flake fix.
    private const int Budget = 900_000;
    private const int EventsPerApp = 100_000;
    private const int Fingerprints = 300;
    private const int WarmRuns = 7;
    private const string Breadcrumb = """{"type":"click","data":"BUTTON#pay"}""";

    private static readonly string[] Vitals = ["LCP", "INP", "CLS", "FCP", "TTFB"];
    private static readonly List<string> Issues = [.. Enumerable.Range(0, Fingerprints).Select(FingerprintOf)];

    private readonly IDatabaseFixture _fixture;

    protected ClientApplicationMeasurementTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public async ValueTask DisposeAsync()
    {
        var ctx = _fixture.CreateContext();
        ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await ctx.Set<ClientEventLog>().ExecuteDeleteAsync(CancellationToken.None);
        await _fixture.ResetAsync();
    }

    [TimedFact(Budget, Explicit = true)]
    public async Task Measure()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(now);

        var report = new StringBuilder();
        var options = Options.Create(new WarpConfiguration());
        var fingerprint = FingerprintOf(1);
        foreach (var app in new[] { "busy-web", "calm-web" })
        {
            await MeasureAsync(report, $"GET client/overview ({app})", async x => (await new ClientApplicationQueryService(x, TimeProvider.System, options).GetOverview(app, Ct)).ShouldNotBeNull());
            await MeasureAsync(report, $"GET client/issues/fp/events ({app})", async x => (await new ClientApplicationQueryService(x, TimeProvider.System, options).GetIssueEvents(app, fingerprint, Ct)).ShouldNotBeEmpty());
            await MeasureAsync(report, $"GET issues ({app})", async x => (await new ErrorGroupQueryService<TestContext>(x, TimeProvider.System, new WarpConfiguration()).GetGroups(ErrorSource.Client, ErrorGroupStatus.Unresolved, app, kind: null, page: 1, pageSize: 20, Ct)).ShouldNotBeNull());
        }

        var occurrences = Enumerable.Range(0, 1_000)
            .Select(x => ErrorOccurrenceFactory.FromError(ErrorSource.Client, "TypeError", message: null, ErrorStack(x % Fingerprints), "/page", traceId: null, "busy-web", now))
            .ToList();
        var denylist = new WarpConfiguration().InAppNamespaceDenylist.ToList();
        occurrences.ConvertAll(x => ErrorFingerprint.ComputeForOccurrence(x, denylist)).Count.ShouldBe(1_000);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        occurrences.ConvertAll(x => ErrorFingerprint.ComputeForOccurrence(x, denylist)).Count.ShouldBe(1_000);
        report.AppendLine(CultureInfo.InvariantCulture, $"\n#### 1,000 fingerprints: {watch.Elapsed.TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024d / 1024d:F1} MB");

        await MeasureAsync(report, "GET applications", async x => (await new ApplicationQueryService<TestContext>(x, TimeProvider.System, options).GetApplications(Ct)).Count.ShouldBe(2));

        await MeasureIndexesAsync(report);
        await MeasureFlushAsync(report, now);

        Xunit.TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "warp-client-measure.txt"), report.ToString(), Ct);
    }

    private static string ErrorStack(int k)
    {
        var frames = Enumerable.Range(0, 20).Select(x => $"    at fn{x} (https://shop.example/assets/chunk-{k}-{x}.js:1:{(k * 31) + x})");

        return $"Error{k % 5}: failed to render item {k}\n{string.Join('\n', frames)}";
    }

    private static string FingerprintOf(int k)
        => ErrorFingerprint.ComputeForOccurrence(
            ErrorOccurrenceFactory.FromError(ErrorSource.Client, $"Error{k % 5}", message: null, ErrorStack(k), $"/page/{k % 40}", traceId: null, "busy-web", DateTime.UtcNow),
            [.. new WarpConfiguration().InAppNamespaceDenylist]);

    private static ClientEventLog Event(string app, int i, DateTime at)
    {
        // Of 100: 8 errors, 30 vitals, 30 requests, 17 logs, 15 custom events.
        var kind = (i * 37) % 100;
        var row = new ClientEventLog
        {
            Application = app,
            Timestamp = at,
            ReceivedAt = at.AddSeconds(2),
            ExpireAt = at.AddDays(7),
            SessionId = $"{app}-{i / 250}",
            Release = $"1.{(i * 4) / EventsPerApp}.0",
            Url = $"/page/{i % 40}",
            UserAgent = new string('u', 120),
        };

        if (kind < 8)
        {
            var k = (i / 100 * 7) % Fingerprints;
            row.Type = ClientEventType.Error;
            row.Name = $"Error{k % 5}";
            row.Message = $"failed to render item {i}";
            row.Stack = ErrorStack(k);
            row.Url = $"/page/{k % 40}";
            row.Fingerprint = Issues[k];
            row.Breadcrumbs = "[" + string.Join(',', Enumerable.Repeat(Breadcrumb, 25)) + "]";
        }
        else if (kind < 38)
        {
            row.Type = ClientEventType.Vital;
            row.Name = Vitals[i % 5];
            row.Value = i % 4000;
        }
        else if (kind < 68)
        {
            row.Type = ClientEventType.Request;
            row.Name = "GET";
            row.Url = $"/api/resource{i % 30}/{i}";
            row.Value = i % 900;
            row.Properties = i % 50 == 0 ? """{"status":500}""" : """{"status":200}""";
            row.TraceId = Guid.NewGuid();
        }
        else
        {
            row.Type = kind < 85 ? ClientEventType.Log : ClientEventType.Event;
            row.Name = "entry";
            row.Message = new string('m', 120);
            row.Properties = """{"cart":"c-1","items":3}""";
        }

        return row;
    }

    private static string Describe(XDocument plan)
    {
        var ns = plan.Root!.Name.Namespace;
        var access = plan.Descendants(ns + "RelOp")
            .Select(x =>
                new
                {
                    Op = (string)x.Attribute("PhysicalOp")!,
                    Object = x.Elements().Elements(ns + "Object").FirstOrDefault(),
                    Counters = x.Element(ns + "RunTimeInformation")?.Elements().ToList() ?? [],
                })
            .Where(x => x.Object is not null)
            .Select(x => $"{x.Op} {(string?)x.Object!.Attribute("Table")}.{(string?)x.Object.Attribute("Index")} read={x.Counters.Sum(y => (long?)y.Attribute("ActualRowsRead") ?? (long?)y.Attribute("ActualRows") ?? 0)} pages={x.Counters.Sum(y => (long?)y.Attribute("ActualLogicalReads") ?? 0)}");

        return string.Join(" | ", access);
    }

    [GeneratedRegex(@"(Scan|Join|Sort|Group|Aggregate|rows=\d+ loops|Rows Removed|Buffers: |Sort Method|Heap Fetches|Execution Time)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex PlanLine();

    private async Task MeasureAsync(StringBuilder report, string name, Func<TestContext, Task> act)
    {
        var capture = new Capture();
        var builder = new DbContextOptionsBuilder<TestContext>((DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>());
        builder.AddInterceptors(capture);
        var options = builder.Options;

        var times = new List<double>();
        for (var run = 0; run <= WarmRuns; run++)
        {
            capture.Commands.Clear();
            await using var ctx = new TestContext(options);
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var watch = Stopwatch.StartNew();
            await act(ctx);
            times.Add(watch.Elapsed.TotalMilliseconds);
            capture.Allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        }

        var warm = times.Skip(1).Order().ToList();
        report.AppendLine(CultureInfo.InvariantCulture, $"\n#### {_fixture.GetType().Name} {name}: {capture.Commands.Count} statements, first {times[0]:F0} ms, warm median {warm[warm.Count / 2]:F1} ms (min {warm[0]:F1}, max {warm[^1]:F1}), {capture.Allocated / 1024d / 1024d:F1} MB allocated");

        await using var replay = _fixture.CreateContext();
        await replay.Database.OpenConnectionAsync(Ct);
        foreach (var (command, index) in capture.Commands.Select((x, i) => (x, i)))
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"-- {index + 1}. {command.Milliseconds:F1} ms: {Regex.Replace(command.Text, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1))[..Math.Min(230, command.Text.Length / 2)]}");
            report.AppendLine(await PlanAsync(replay.Database.GetDbConnection(), command));
        }
    }

    private static async Task<string> PlanAsync(DbConnection connection, Captured captured)
    {
        var postgres = connection is Npgsql.NpgsqlConnection;
        await using var command = connection.CreateCommand();
        if (!postgres)
        {
            command.CommandText = "SET STATISTICS XML ON";
            await command.ExecuteNonQueryAsync(Ct);
        }

        command.CommandText = (postgres ? "EXPLAIN (ANALYZE, BUFFERS) " : string.Empty) + captured.Text;
        foreach (var parameter in captured.Parameters)
        {
            command.Parameters.Add(((ICloneable)parameter).Clone());
        }

        var lines = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            do
            {
                while (await reader.ReadAsync(Ct))
                {
                    if (reader.GetFieldType(0) == typeof(string))
                    {
                        lines.Add(await reader.IsDBNullAsync(0, Ct) ? string.Empty : reader.GetString(0));
                    }
                }
            }
            while (await reader.NextResultAsync(Ct));
        }

        if (postgres)
        {
            return string.Join('\n', lines.Where(x => PlanLine().IsMatch(x)).Select(x => "   " + x));
        }

        command.Parameters.Clear();
        command.CommandText = "SET STATISTICS XML OFF";
        await command.ExecuteNonQueryAsync(Ct);

        return "   " + Describe(XDocument.Parse(lines.Last(x => x.StartsWith("<ShowPlanXML", StringComparison.Ordinal))));
    }

    private async Task MeasureIndexesAsync(StringBuilder report)
    {
        await using var ctx = _fixture.CreateContext();
        var sql = IsPostgres(ctx)
            ? """SELECT indexrelname || ': ' || pg_relation_size(indexrelid) / 1024 || ' KB' AS "Value" FROM pg_stat_user_indexes WHERE relname = 'client_event_log' ORDER BY 1"""
            : "SELECT CONCAT(i.name, ': ', SUM(s.used_page_count) * 8, ' KB') AS Value FROM sys.indexes i JOIN sys.dm_db_partition_stats s ON s.object_id = i.object_id AND s.index_id = i.index_id WHERE i.object_id = OBJECT_ID('warp.ClientEventLog') GROUP BY i.name";
        var sizes = await ctx.Database.SqlQueryRaw<string>(sql).ToListAsync(Ct);
        report.AppendLine(CultureInfo.InvariantCulture, $"\n#### {_fixture.GetType().Name} index sizes: {string.Join(", ", sizes)}");
    }

    // The real flusher with a batch of its default size. The log bytes are what a busy machine does not change.
    private async Task MeasureFlushAsync(StringBuilder report, DateTime now)
    {
        const int Batches = 20;
        var configuration = new WarpConfiguration();
        var cardinality = new ClientEventCardinality(100, 100, 100);
        var times = new List<double>();
        var before = await LogPositionAsync();
        for (var batch = 0; batch < Batches; batch++)
        {
            var records = Enumerable.Range(batch * configuration.CallLogFlushBatchSize, configuration.CallLogFlushBatchSize)
                .Select(x => Event("busy-web", x, now.AddSeconds(x / 100d)))
                .Select(x =>
                    new ClientEventRecord
                    {
                        Application = x.Application!,
                        Type = x.Type,
                        Name = x.Name,
                        Message = x.Message,
                        Stack = x.Stack,
                        Value = x.Value,
                        Url = x.Url,
                        TraceId = x.TraceId,
                        SessionId = x.SessionId,
                        Release = x.Release,
                        UserAgent = x.UserAgent,
                        Properties = x.Properties,
                        Breadcrumbs = x.Breadcrumbs,
                        Timestamp = x.Timestamp,
                    })
                .ToList();
            await using var ctx = _fixture.CreateContext();
            var watch = Stopwatch.StartNew();
            await ClientEventFlusher<TestContext>.PersistBatchAsync(ctx, records, cardinality, configuration, TimeProvider.System, Ct);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        var written = await LogPositionAsync() - before;
        times.Sort();
        report.AppendLine(CultureInfo.InvariantCulture, $"\n#### {_fixture.GetType().Name} flush of {configuration.CallLogFlushBatchSize} events: median {times[Batches / 2]:F1} ms (min {times[0]:F1}), {written / (double)(Batches * configuration.CallLogFlushBatchSize):F0} log bytes per event");
    }

    private async Task<long> LogPositionAsync()
    {
        await using var ctx = _fixture.CreateContext();
        var sql = IsPostgres(ctx)
            ? "SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(), '0/0')::bigint AS \"Value\""
            : "SELECT num_of_bytes_written AS Value FROM sys.dm_io_virtual_file_stats(DB_ID(), 2)";

        return (await ctx.Database.SqlQueryRaw<long>(sql).ToListAsync(Ct))[0];
    }

    private static bool IsPostgres(DbContext ctx) => ctx.Database.ProviderName!.Contains("Npgsql", StringComparison.Ordinal);

    private async Task SeedAsync(DateTime now)
    {
        for (var from = 0; from < EventsPerApp; from += 5_000)
        {
            await using var ctx = _fixture.CreateContext();
            ctx.ChangeTracker.AutoDetectChangesEnabled = false;
            for (var i = from; i < from + 5_000; i++)
            {
                var age = EventsPerApp - i;
                var busy = Event("busy-web", i, now.AddSeconds(-age * 0.8));
                var calm = Event("calm-web", i, now.AddSeconds(-age * 6));
                ctx.AddRange(busy, calm);
                foreach (var request in new[] { busy, calm }.Where(x => x.Type == ClientEventType.Request))
                {
                    ctx.Add(new EndpointCallLog
                    {
                        Method = "GET",
                        RouteTemplate = "/api/resource/{id}",
                        Outcome = i % 50 == 0 ? AdapterCallOutcome.Failed : AdapterCallOutcome.Success,
                        Timestamp = request.Timestamp,
                        TraceId = request.TraceId,
                    });
                    AddJob(ctx, i, request);
                }
            }

            await ctx.SaveChangesAsync(Ct);
        }

        await using (var ctx = _fixture.CreateContext())
        {
            for (var k = 0; k < Fingerprints; k++)
            {
                var fingerprint = FingerprintOf(k);
                ctx.Add(new ErrorGroup { Fingerprint = fingerprint, Source = ErrorSource.Client, Kind = ErrorKind.Exception, Status = ErrorGroupStatus.Unresolved, ExceptionType = $"Error{k % 5}", Title = "failed", Culprit = "/page", Application = "busy-web", FirstSeenAt = now.AddDays(-2), LastSeenAt = now.AddMinutes(-k), Count = 100 });
                for (var hour = 0; hour < 72; hour++)
                {
                    ctx.Add(new Statistic { Key = ErrorGroupKeys.HourlyAppKey(fingerprint, "busy-web", now.AddHours(-hour)), Value = 2 });
                }
            }

            await ctx.SaveChangesAsync(Ct);
            await ctx.Database.ExecuteSqlRawAsync(IsPostgres(ctx) ? "VACUUM ANALYZE" : "EXEC sp_updatestats", Ct);
        }
    }

    // Every request starts a job: of 60, one failed for good, one is retrying, and one succeeded on its second attempt.
    private static void AddJob(TestContext ctx, int i, ClientEventLog request)
    {
        var outcome = (i / 10) % 60;
        var id = Guid.NewGuid();
        ctx.Add(new Job
        {
            Id = id,
            Kind = JobKind.Job,
            Type = "Shop.ShipOrder",
            CurrentState = outcome switch { 0 => State.Failed, 1 => State.Scheduled, _ => State.Completed },
            CreateTime = request.Timestamp,
            ScheduleTime = request.Timestamp,
            TraceId = request.TraceId,
        });
        string[] log = outcome switch
        {
            0 => ["Enqueued", "Processing", "Failed"],
            1 => ["Enqueued", "Processing", "Failed", "Scheduled"],
            2 => ["Enqueued", "Processing", "Failed", "Scheduled", "Processing", "Completed"],
            _ => ["Enqueued", "Processing", "Completed"],
        };
        ctx.AddRange(log.Select((x, n) => new JobLog { JobId = id, EventType = x, Timestamp = request.Timestamp.AddSeconds(n), Level = "Information", Message = x }));
    }

    private sealed record Captured(string Text, List<DbParameter> Parameters, double Milliseconds);

    private sealed class Capture : DbCommandInterceptor
    {
        public List<Captured> Commands { get; } = [];

        public long Allocated { get; set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Commands.Add(new Captured(
                command.CommandText,
                [.. command.Parameters.Cast<DbParameter>().Select(x => (DbParameter)((ICloneable)x).Clone())],
                eventData.Duration.TotalMilliseconds));

            return ValueTask.FromResult(result);
        }
    }
}
