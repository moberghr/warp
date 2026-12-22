using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Logging;
using Warp.Core.Notifiers;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.ErrorGrouping;

/// <summary>
/// The engine (§8.29): <see cref="ErrorGroupAggregator{TContext}"/> drains the <see cref="ErrorOccurrence"/>
/// inbox into durable <see cref="ErrorGroup"/> issues off the hot path — grouping by fingerprint, folding the
/// hourly trend Counter, draining exactly-once, and re-opening a resolved group on a later occurrence. Both
/// providers.
/// </summary>
[GenerateDatabaseTests]
public abstract class ErrorGroupAggregatorTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ErrorGroupAggregatorTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private const string NreStack =
        "System.NullReferenceException: boom\n   at Acme.Orders.ProcessOrderHandler.Handle(Cmd c) in P.cs:line 42";

    // The fingerprint the JobNre occurrence resolves to: hash(Job, type, top-in-app-frame). The frame in NreStack
    // (Acme.Orders.ProcessOrderHandler.Handle) isn't framework/plumbing, so it — not the culprit — is the locus.
    private static readonly string NreFingerprint =
        ErrorFingerprint.Compute(ErrorSource.Job, "System.NullReferenceException", "Acme.Orders.ProcessOrderHandler.Handle");

    private ErrorGroupAggregator<TestContext> Aggregator(
        TimeSpan? interval = null,
        bool captureErrorSamples = true,
        int? maxDistinctErrorGroups = null,
        WarpNotifierDispatcher? dispatcher = null,
        Action<WarpServerConfiguration>? configure = null,
        TimeProvider? time = null,
        ClientIssueAdmissions? admissions = null,
        TestContext? context = null)
    {
        var config = new WarpServerConfiguration
        {
            ErrorGroupingInterval = interval ?? TimeSpan.FromSeconds(15),
            CaptureErrorSamples = captureErrorSamples,
        };

        if (maxDistinctErrorGroups is { } cap)
        {
            config.MaxDistinctErrorGroups = cap;
        }

        configure?.Invoke(config);

        return new(
            new TestServerContext(context ?? _fixture.CreateContext()),
            Options.Create(config),
            time ?? TimeProvider.System,
            dispatcher ?? TestNotifiers.EmptyDispatcher(),
            admissions ?? new ClientIssueAdmissions(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ErrorGroupAggregator<TestContext>>.Instance);
    }

    // A distinct-fingerprint Job (or Client) error: no stack, so the aggregator's locus falls back to Culprit
    // — a different culprit ⇒ a different fingerprint ⇒ a different issue. Used to drive the cardinality guard.
    private static ErrorOccurrence SourceError(ErrorSource source, string culprit, DateTime at)
        => new()
        {
            Source = source,
            Kind = ErrorKind.Exception,
            ExceptionType = "System.InvalidOperationException",
            Message = $"failure in {culprit}",
            Stack = null,
            Culprit = culprit,
            Timestamp = at,
        };

    private static ErrorOccurrence JobNre(string message, DateTime at, string? version = null, string? environment = null)
        => new()
        {
            Source = ErrorSource.Job,
            Kind = ErrorKind.Exception,
            ExceptionType = "System.NullReferenceException",
            Message = message,
            Stack = NreStack,
            Culprit = "Acme.Orders.ProcessOrderRequest",
            Application = "worker",
            Version = version,
            Environment = environment,
            Timestamp = at,
        };

    [TimedFact]
    public async Task Aggregator_GroupsByFingerprintAndDrainsInbox()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();

        // Two occurrences of the same error (message-varying) + one different-typed error.
        ctx.Set<ErrorOccurrence>().Add(JobNre("Order 12345 failed", basis));
        ctx.Set<ErrorOccurrence>().Add(JobNre("Order 67890 failed", basis.AddSeconds(1)));
        ctx.Set<ErrorOccurrence>().Add(new ErrorOccurrence
        {
            Source = ErrorSource.Job,
            Kind = ErrorKind.Exception,
            ExceptionType = "System.TimeoutException",
            Message = "timed out",
            Stack = "System.TimeoutException: x\n   at Acme.Reports.GenerateReportHandler.Handle()",
            Culprit = "Acme.Reports.GenerateReportRequest",
            Timestamp = basis.AddSeconds(2),
        });
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);

        var read = _fixture.CreateContext();
        var groups = await read.Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct);
        groups.Count.ShouldBe(2);

        var nre = groups
            .Where(x => string.Equals(x.ExceptionType, "System.NullReferenceException", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        nre.Count.ShouldBe(2);                                  // both occurrences folded into one issue
        nre.Title.ShouldBe("Order <num> failed");               // normalized (message-varying collapsed)
        nre.Status.ShouldBe(ErrorGroupStatus.Unresolved);
        nre.LastSample.ShouldNotBeNull();

        // Inbox fully drained; hourly trend Counter written (survives raw-row cleanup).
        (await read.Set<ErrorOccurrence>().CountAsync(Ct)).ShouldBe(0);
        (await read.Set<Counter>().Where(x => x.Key.StartsWith("errorgroup:")).CountAsync(Ct)).ShouldBeGreaterThan(0);
    }

    [TimedFact]
    public async Task Aggregator_BridgeOccurrencesWithoutAStack_GroupPerCulprit()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().AddRange(
            Unmappable("q · A", "unknown type 'A'", basis),
            Unmappable("q · A", "unknown type 'A'", basis.AddSeconds(1)),
            Unmappable("q · B", "unknown type 'B'", basis.AddSeconds(2)));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);

        var groups = await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().OrderBy(x => x.Culprit).ToListAsync(Ct);
        groups.Select(x => (x.Source, x.Culprit, x.Count)).ShouldBe([(ErrorSource.Bridge, "q · A", 2), (ErrorSource.Bridge, "q · B", 1)]);
        groups[0].Title.ShouldBe("unknown type <str>");

        static ErrorOccurrence Unmappable(string culprit, string message, DateTime at) =>
            ErrorOccurrenceFactory.FromError(ErrorSource.Bridge, "UnmappableMessage", message, stack: null, culprit, traceId: null, application: null, at);
    }

    [TimedFact]
    public async Task Aggregator_DrainIsExactlyOnce_AcrossTwoRuns()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().Add(JobNre("boom", basis));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);   // nothing left to drain

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.Count.ShouldBe(1);               // not double-counted
    }

    [TimedFact]
    public async Task Aggregator_ABatchOfOccurrences_IsDeletedByOneStatement()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().AddRange(
            JobNre("one", basis),
            JobNre("two", basis.AddSeconds(1)),
            JobNre("three", basis.AddSeconds(2)));
        await ctx.SaveChangesAsync(Ct);

        var deletes = new DeleteStatementCounter();
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var counted = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(deletes).Options);

        await Aggregator(context: counted).ExecuteAsync(Ct);

        // Removed through the change tracker, each occurrence was a DELETE of its own (one per failure in a pass).
        deletes.Count.ShouldBe(1);
        (await _fixture.CreateContext().Set<ErrorOccurrence>().AnyAsync(Ct)).ShouldBeFalse();
        (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem().Count.ShouldBe(3);
    }

    [TimedFact]
    public async Task Aggregator_BatchDrainedByAnotherPassBeforeItsDelete_FailsAndFoldsNothing()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().AddRange(JobNre("one", basis), JobNre("two", basis.AddSeconds(1)));
        await ctx.SaveChangesAsync(Ct);

        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        var drained = TableDrainedBeforeTheDelete.For<ErrorOccurrence>(_fixture.CreateContext());
        await using var racing = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(drained).Options);

        // In one transaction, as the task runner runs a pass.
        await using (await racing.Database.BeginTransactionAsync(Ct))
        {
            // Two passes overlapping after a lease takeover: the other one deleted the batch after this one read it.
            // A tracked delete failed the save; the one-statement delete must fail the pass as well.
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Aggregator(context: racing).ExecuteAsync(Ct));
        }

        // Rolled back: no group, no trend counter, and the occurrences are still there for the next pass.
        (await _fixture.CreateContext().Set<ErrorGroup>().AnyAsync(Ct)).ShouldBeFalse();
        (await _fixture.CreateContext().Set<Counter>().AnyAsync(Ct)).ShouldBeFalse();
        (await _fixture.CreateContext().Set<ErrorOccurrence>().CountAsync(Ct)).ShouldBe(2);
    }

    [TimedFact]
    public async Task Aggregator_ResolvedGroup_ReopensOnLaterOccurrence()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var fingerprint = ErrorFingerprint.Compute(ErrorSource.Job, "System.NullReferenceException", "Acme.Orders.ProcessOrderHandler.Handle");

        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(new ErrorGroup
        {
            Fingerprint = fingerprint,
            Source = ErrorSource.Job,
            Kind = ErrorKind.Exception,
            ExceptionType = "System.NullReferenceException",
            Title = "boom",
            Culprit = "Acme.Orders.ProcessOrderRequest",
            FirstSeenAt = basis,
            LastSeenAt = basis,
            Count = 5,
            Status = ErrorGroupStatus.Resolved,
            StatusChangedAt = basis.AddMinutes(1),
        });

        // An occurrence AFTER the resolve instant → regression.
        ctx.Set<ErrorOccurrence>().Add(JobNre("again", basis.AddMinutes(2)));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.Status.ShouldBe(ErrorGroupStatus.Unresolved);    // re-opened
        group.Count.ShouldBe(6);
    }

    [TimedFact]
    public async Task Aggregator_StampsVersionAndEnvironment_OnInsert()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().Add(JobNre("boom", basis, version: "1.4.2", environment: "prod"));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.FirstSeenVersion.ShouldBe("1.4.2");
        group.LastSeenVersion.ShouldBe("1.4.2");
        group.Environment.ShouldBe("prod");
        group.RecentSamples.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task Aggregator_LaterOccurrence_UpdatesLastSeenVersion_NotFirstSeen()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        var first = _fixture.CreateContext();
        first.Set<ErrorOccurrence>().Add(JobNre("boom", basis, version: "1.4.2", environment: "prod"));
        await first.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var second = _fixture.CreateContext();
        second.Set<ErrorOccurrence>().Add(JobNre("boom again", basis.AddMinutes(5), version: "1.5.0", environment: "prod"));
        await second.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.FirstSeenVersion.ShouldBe("1.4.2");        // unchanged
        group.LastSeenVersion.ShouldBe("1.5.0");         // advanced
        group.Environment.ShouldBe("prod");
    }

    [TimedFact]
    public async Task Aggregator_TwoVersionsInOneBatch_FirstSeenIsTheEarliest_AndALateOneDoesNotTakeLastSeenBack()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        var first = _fixture.CreateContext();
        first.Set<ErrorOccurrence>().Add(JobNre("new", basis.AddMinutes(5), version: "1.5.0"));
        first.Set<ErrorOccurrence>().Add(JobNre("old", basis, version: "1.4.2"));
        await first.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var late = _fixture.CreateContext();
        late.Set<ErrorOccurrence>().Add(JobNre("late", basis.AddMinutes(1), version: "1.4.2"));
        await late.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.FirstSeenVersion.ShouldBe("1.4.2");
        group.LastSeenVersion.ShouldBe("1.5.0");
    }

    [TimedFact]
    public async Task Aggregator_RecordsWhenAnIssueWasFirstSeenInEachRelease()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var first = _fixture.CreateContext();

        // Two names a case-insensitive database takes for one, and an occurrence without a version.
        first.Set<ErrorOccurrence>().AddRange(
            JobNre("a", basis.AddMinutes(1), version: "1.0-RC"),
            JobNre("b", basis, version: "1.0-RC"),
            JobNre("c", basis.AddMinutes(2), version: "1.0-rc"),
            JobNre("d", basis.AddMinutes(3)));
        await first.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var second = _fixture.CreateContext();
        second.Set<ErrorOccurrence>().AddRange(
            JobNre("e", basis.AddMinutes(4), version: "1.0-RC"),
            JobNre("f", basis.AddMinutes(5), version: "2.0"));
        await second.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var rows = await _fixture.CreateContext().Set<ErrorGroupRelease>().OrderBy(x => x.FirstSeenAt).ToListAsync(Ct);
        rows.Select(x => (x.Application, x.Release, x.FirstSeenAt)).ShouldBe(
        [
            ("worker", "1.0-RC", basis),
            ("worker", "1.0-rc", basis.AddMinutes(2)),
            ("worker", "2.0", basis.AddMinutes(5)),
        ]);
    }

    [TimedFact]
    public async Task Aggregator_PastFiftyReleases_KeepsTheEarliest()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        for (var fold = 0; fold < 2; fold++)
        {
            var ctx = _fixture.CreateContext();
            ctx.Set<ErrorOccurrence>().AddRange(Enumerable.Range(fold * 40, 40).Select(x => JobNre("boom", basis.AddMinutes(x), version: $"v{x}")));
            await ctx.SaveChangesAsync(Ct);
            await Aggregator().ExecuteAsync(Ct);
        }

        var rows = await _fixture.CreateContext().Set<ErrorGroupRelease>().OrderBy(x => x.FirstSeenAt).Select(x => x.Release).ToListAsync(Ct);
        rows.ShouldBe(Enumerable.Range(0, 50).Select(x => $"v{x}"));
    }

    [TimedFact]
    public async Task Aggregator_FullReleases_AnEarlierOneDisplacesTheLatest_AndALaterOneIsNotStored()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var first = _fixture.CreateContext();
        first.Set<ErrorOccurrence>().AddRange(Enumerable.Range(10, 50).Select(x => JobNre("boom", basis.AddMinutes(x), version: $"v{x}")));
        await first.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var second = _fixture.CreateContext();
        second.Set<ErrorOccurrence>().AddRange(
            JobNre("early", basis, version: "v0"),
            JobNre("late", basis.AddMinutes(99), version: "v99"));
        await second.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var rows = await _fixture.CreateContext().Set<ErrorGroupRelease>().OrderBy(x => x.FirstSeenAt).Select(x => x.Release).ToListAsync(Ct);
        rows.ShouldBe(Enumerable.Range(9, 50).Select(x => x == 9 ? "v0" : $"v{x}"));
    }

    [TimedFact]
    public async Task Aggregator_OlderOccurrenceInALaterFlush_MovesFirstSeenAndTheReleaseRowEarlier()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var first = _fixture.CreateContext();
        first.Set<ErrorOccurrence>().Add(JobNre("boom", basis.AddMinutes(10), version: "2.0"));
        await first.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var late = _fixture.CreateContext();
        late.Set<ErrorOccurrence>().AddRange(
            JobNre("older", basis.AddMinutes(5), version: "2.0"),
            JobNre("oldest", basis, version: "1.0"));
        await late.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var read = _fixture.CreateContext();
        var group = (await read.Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.FirstSeenAt.ShouldBe(basis);
        group.FirstSeenVersion.ShouldBe("1.0");
        group.LastSeenVersion.ShouldBe("2.0");
        var rows = await read.Set<ErrorGroupRelease>().OrderBy(x => x.FirstSeenAt).ToListAsync(Ct);
        rows.Select(x => (x.Release, x.FirstSeenAt)).ShouldBe([("1.0", basis), ("2.0", basis.AddMinutes(5))]);
    }

    [TimedFact]
    public async Task Aggregator_NewestClientOccurrenceWithoutARelease_ClearsLastSeenVersion()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var first = _fixture.CreateContext();
        var tagged = SourceError(ErrorSource.Client, "app.js", basis);
        tagged.Version = "srv-1.0";
        first.Set<ErrorOccurrence>().Add(tagged);
        await first.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var second = _fixture.CreateContext();
        second.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Client, "app.js", basis.AddMinutes(1)));
        await second.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.LastSeenVersion.ShouldBeNull();
        group.FirstSeenVersion.ShouldBe("srv-1.0");
    }

    [TimedFact]
    public async Task Aggregator_OneFingerprintAcrossTwoApplicationsAndHours_CountsEachBucket()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var api = JobNre("c", basis.AddMinutes(30));
        api.Application = "api";
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().AddRange(
            JobNre("a", basis),
            JobNre("b", basis.AddMinutes(10)),
            api,
            JobNre("d", basis.AddMinutes(65)));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);

        var counters = (await _fixture.CreateContext().Set<Counter>().AsNoTracking().ToListAsync(Ct))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.Value), StringComparer.Ordinal);
        var nextHour = basis.AddHours(1);
        counters.GetValueOrDefault(ErrorGroupKeys.HourlyKey(NreFingerprint, basis)).ShouldBe(3);
        counters.GetValueOrDefault(ErrorGroupKeys.HourlyKey(NreFingerprint, nextHour)).ShouldBe(1);
        counters.GetValueOrDefault(ErrorGroupKeys.HourlyAppKey(NreFingerprint, "worker", basis)).ShouldBe(2);
        counters.GetValueOrDefault(ErrorGroupKeys.HourlyAppKey(NreFingerprint, "api", basis)).ShouldBe(1);
        counters.GetValueOrDefault(ErrorGroupKeys.HourlyAppKey(NreFingerprint, "worker", nextHour)).ShouldBe(1);
    }

    [TimedFact]
    public async Task Aggregator_RecentSamples_NewestFirst_CappedAtTen_AcrossFolds()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        // Fold A: occurrences 0..5, then fold B: 6..11 — 12 total, prepended newest-first, re-capped to 10.
        await FoldRange(basis, 0, 6);
        await FoldRange(basis, 6, 12);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.RecentSamples.ShouldNotBeNull();

        using var doc = JsonDocument.Parse(group.RecentSamples!);
        var arr = doc.RootElement;
        arr.GetArrayLength().ShouldBe(10);                                   // capped
        arr[0].GetProperty("message").GetString().ShouldBe("occ-11");        // newest first
        arr[9].GetProperty("message").GetString().ShouldBe("occ-2");         // oldest retained
    }

    // The job id a worker stamps on a job occurrence goes into that occurrence's recent sample; an occurrence without
    // one (another source, or a server older than 10.1) writes no jobId at all.
    [TimedFact]
    public async Task Aggregator_JobOccurrenceWithAJobId_PutsItInItsRecentSample()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var jobId = Guid.NewGuid();
        var withJob = JobNre("with-job", basis.AddSeconds(1));
        withJob.JobId = jobId;
        await AddAsync(withJob, JobNre("from-an-older-server", basis));

        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        using var doc = JsonDocument.Parse(group.RecentSamples!);
        var arr = doc.RootElement;
        arr.GetArrayLength().ShouldBe(2);
        arr[0].GetProperty("message").GetString().ShouldBe("with-job");
        arr[0].GetProperty("jobId").GetGuid().ShouldBe(jobId);
        arr[1].GetProperty("message").GetString().ShouldBe("from-an-older-server");
        arr[1].TryGetProperty("jobId", out _).ShouldBeFalse();
    }

    // A group whose samples were stored before 10.1 keeps them, still without a job id, behind the new one.
    [TimedFact]
    public async Task Aggregator_SamplesStoredWithoutAJobId_KeepThemBesideANewOneWithIt()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var jobId = Guid.NewGuid();
        const string oldShape = """[{"traceId":null,"timestamp":"2026-07-28T10:00:00Z","message":"old-shape","version":"1.4.2"}]""";
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(NreGroup(basis, basis, ErrorGroupStatus.Unresolved, statusChangedAt: null, count: 1, recentSamples: oldShape));
        var fresh = JobNre("fresh", basis.AddMinutes(1));
        fresh.JobId = jobId;
        ctx.Set<ErrorOccurrence>().Add(fresh);
        await ctx.SaveChangesAsync(Ct);

        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        using var doc = JsonDocument.Parse(group.RecentSamples!);
        var arr = doc.RootElement;
        arr.GetArrayLength().ShouldBe(2);
        arr[0].GetProperty("jobId").GetGuid().ShouldBe(jobId);
        arr[1].GetProperty("message").GetString().ShouldBe("old-shape");
        arr[1].GetProperty("version").GetString().ShouldBe("1.4.2");
        arr[1].TryGetProperty("jobId", out _).ShouldBeFalse();
    }

    [TimedFact]
    public async Task Aggregator_CaptureErrorSamplesOff_LeavesRecentSamplesNull()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().Add(JobNre("boom", basis, version: "1.4.2", environment: "prod"));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator(captureErrorSamples: false).ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.RecentSamples.ShouldBeNull();
        group.LastSample.ShouldBeNull();
        group.FirstSeenVersion.ShouldBe("1.4.2");   // version stamping is independent of sample capture
    }

    [TimedFact]
    public async Task Aggregator_PastCardinalityCap_CollapsesNewFingerprintsIntoOtherBucket_PerSource()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        var ctx = _fixture.CreateContext();

        // ONE source (Job) floods PAST the cap: 3 distinct culprits, cap 2 ⇒ first two become real issues, the
        // third collapses into the per-source {other} bucket. A DIFFERENT source (Client) gets its full cap so we
        // can prove flooding Job didn't consume Client's capacity (per-source isolation).
        ctx.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Job, "Acme.A", basis));
        ctx.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Job, "Acme.B", basis.AddSeconds(1)));
        ctx.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Job, "Acme.C", basis.AddSeconds(2)));   // overflow
        ctx.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Client, "Web.X", basis.AddSeconds(3)));
        ctx.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Client, "Web.Y", basis.AddSeconds(4)));
        await ctx.SaveChangesAsync(Ct);

        await Aggregator(maxDistinctErrorGroups: 2).ExecuteAsync(Ct);

        var read = _fixture.CreateContext();
        var jobGroups = await read.Set<ErrorGroup>().AsNoTracking().Where(x => x.Source == ErrorSource.Job).ToListAsync(Ct);
        var clientGroups = await read.Set<ErrorGroup>().AsNoTracking().Where(x => x.Source == ErrorSource.Client).ToListAsync(Ct);

        // Job: exactly `cap` real issues + one {other}.
        var jobReal = jobGroups.Where(x => !string.Equals(x.ExceptionType, "{other}", StringComparison.Ordinal)).ToList();
        jobReal.Count.ShouldBe(2);
        var jobOther = jobGroups.Where(x => string.Equals(x.ExceptionType, "{other}", StringComparison.Ordinal)).ShouldHaveSingleItem();
        jobOther.Count.ShouldBe(1);                    // the one overflow occurrence
        jobOther.LastSample.ShouldNotBeNull();         // {other} still carries a debugging sample

        // Client is unaffected: it got its full cap of real issues (Job's overflow did NOT count against Client).
        clientGroups.Count.ShouldBe(2);
        clientGroups.Count(x => string.Equals(x.ExceptionType, "{other}", StringComparison.Ordinal)).ShouldBe(0);

        // A repeat run with a 4th distinct Job culprit keeps folding overflow into the SAME single {other}.
        var more = _fixture.CreateContext();
        more.Set<ErrorOccurrence>().Add(SourceError(ErrorSource.Job, "Acme.D", basis.AddSeconds(10)));
        await more.SaveChangesAsync(Ct);

        await Aggregator(maxDistinctErrorGroups: 2).ExecuteAsync(Ct);

        var afterRead = _fixture.CreateContext();
        var jobOtherAfter = (await afterRead.Set<ErrorGroup>()
                .AsNoTracking()
                .Where(x => x.Source == ErrorSource.Job)
                .Where(x => x.ExceptionType == "{other}")
                .ToListAsync(Ct))
            .ShouldHaveSingleItem();
        jobOtherAfter.Count.ShouldBe(2);               // folded, not a second {other}
        (await afterRead.Set<ErrorGroup>().AsNoTracking().CountAsync(x => x.Source == ErrorSource.Job, Ct)).ShouldBe(3);   // 2 real + 1 {other}
    }

    [TimedFact]
    public async Task Aggregator_ResolvedGroupRegresses_DispatchesIssueRegressedEvent_PostCommit()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(NreGroup(basis, basis, ErrorGroupStatus.Resolved, statusChangedAt: basis.AddMinutes(1)));
        ctx.Set<ErrorOccurrence>().Add(JobNre("again", basis.AddMinutes(2)));   // AFTER the resolve instant ⇒ regression
        await ctx.SaveChangesAsync(Ct);

        var spy = new SpyNotifier();
        var aggregator = Aggregator(dispatcher: TestNotifiers.SpyDispatcher(spy));

        await aggregator.ExecuteAsync(Ct);
        spy.Received.ShouldBeEmpty("nothing dispatches until the post-commit hook");

        await aggregator.OnCommittedAsync(Ct);

        var evt = spy.Received.ShouldHaveSingleItem().ShouldBeOfType<IssueRegressedEvent>();
        evt.Fingerprint.ShouldBe(NreFingerprint);
        evt.Source.ShouldBe(ErrorSource.Job);
        evt.ExceptionType.ShouldBe("System.NullReferenceException");
        evt.Culprit.ShouldBe("Acme.Orders.ProcessOrderRequest");
        evt.Severity.ShouldBe(WarpEventSeverity.Warning);
    }

    [TimedFact]
    public async Task Aggregator_ResolvedGroup_PreResolveBacklog_StaysResolved_NoRegression()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        // Resolved at basis+5; the occurrence is at basis (<= StatusChangedAt) — pre-resolve backlog, not a regression.
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(NreGroup(basis, basis, ErrorGroupStatus.Resolved, statusChangedAt: basis.AddMinutes(5)));
        ctx.Set<ErrorOccurrence>().Add(JobNre("late-arriving backlog", basis));
        await ctx.SaveChangesAsync(Ct);

        var spy = new SpyNotifier();
        var aggregator = Aggregator(dispatcher: TestNotifiers.SpyDispatcher(spy));

        await aggregator.ExecuteAsync(Ct);
        await aggregator.OnCommittedAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.Status.ShouldBe(ErrorGroupStatus.Resolved);   // stays resolved
        group.Count.ShouldBe(6);                            // count still folds
        spy.Received.ShouldBeEmpty();                       // no regression event
    }

    [TimedFact]
    public async Task Aggregator_IgnoredGroup_LaterOccurrence_StaysIgnored_NoRegression()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        // Ignored is a deliberate mute: a later occurrence still counts but never re-opens the group.
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(NreGroup(basis, basis, ErrorGroupStatus.Ignored, statusChangedAt: basis, count: 3));
        ctx.Set<ErrorOccurrence>().Add(JobNre("still happening", basis.AddMinutes(2)));
        await ctx.SaveChangesAsync(Ct);

        var spy = new SpyNotifier();
        var aggregator = Aggregator(dispatcher: TestNotifiers.SpyDispatcher(spy));

        await aggregator.ExecuteAsync(Ct);
        await aggregator.OnCommittedAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.Status.ShouldBe(ErrorGroupStatus.Ignored);   // stays ignored
        group.Count.ShouldBe(4);                           // count still increments
        spy.Received.ShouldBeEmpty();                      // no regression event
    }

    [TimedFact]
    public async Task Aggregator_CorruptRecentSamples_DoesNotThrow_AndRebuildsValidJson()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        // A pre-existing group with a corrupt RecentSamples payload — a bad parse must not abort the whole drain.
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(NreGroup(basis, basis, ErrorGroupStatus.Unresolved, statusChangedAt: null, count: 1, recentSamples: "{not json"));
        ctx.Set<ErrorOccurrence>().Add(JobNre("fresh-sample", basis.AddMinutes(1)));
        await ctx.SaveChangesAsync(Ct);

        // The corrupt prior history is dropped (treated as empty), never propagated or thrown.
        await Aggregator().ExecuteAsync(Ct);

        var group = (await _fixture.CreateContext().Set<ErrorGroup>().AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        group.Count.ShouldBe(2);
        group.RecentSamples.ShouldNotBeNull();

        using var doc = JsonDocument.Parse(group.RecentSamples!);   // valid JSON again
        var arr = doc.RootElement;
        arr.GetArrayLength().ShouldBe(1);                           // only the new sample; corrupt history gone
        arr[0].GetProperty("message").GetString().ShouldBe("fresh-sample");
    }

    private static ErrorGroup NreGroup(
        DateTime firstSeen,
        DateTime lastSeen,
        ErrorGroupStatus status,
        DateTime? statusChangedAt,
        long count = 5,
        string? recentSamples = null)
        => new()
        {
            Fingerprint = NreFingerprint,
            Source = ErrorSource.Job,
            Kind = ErrorKind.Exception,
            ExceptionType = "System.NullReferenceException",
            Title = "boom",
            Culprit = "Acme.Orders.ProcessOrderRequest",
            FirstSeenAt = firstSeen,
            LastSeenAt = lastSeen,
            Count = count,
            Status = status,
            StatusChangedAt = statusChangedAt,
            RecentSamples = recentSamples,
        };

    private async Task FoldRange(DateTime basis, int startInclusive, int endExclusive)
    {
        var ctx = _fixture.CreateContext();
        for (var i = startInclusive; i < endExclusive; i++)
        {
            ctx.Set<ErrorOccurrence>().Add(JobNre($"occ-{i}", basis.AddSeconds(i)));
        }

        await ctx.SaveChangesAsync(Ct);
        await Aggregator().ExecuteAsync(Ct);
    }

    // A browser error of one application: no stack, so the locus is the culprit and a new culprit is a new issue.
    private static ErrorOccurrence ClientError(string application, string culprit, DateTime at, string type = "TypeError")
        => new()
        {
            Source = ErrorSource.Client,
            Kind = ErrorKind.Exception,
            ExceptionType = type,
            Message = "x",
            Culprit = culprit,
            Application = application,
            Timestamp = at,
        };

    private async Task AddAsync(params ErrorOccurrence[] occurrences)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorOccurrence>().AddRange(occurrences);
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task<List<ErrorGroup>> ClientGroupsAsync()
        => await _fixture.CreateContext().Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Source == ErrorSource.Client)
            .ToListAsync(Ct);

    private static ErrorGroup ClientOther(List<ErrorGroup> groups)
        => groups
            .Where(x => string.Equals(x.Fingerprint, ErrorFingerprint.Compute(ErrorSource.Client, "{other}", "{other}"), StringComparison.Ordinal))
            .ShouldHaveSingleItem();

    private async Task<long> FoldedCountAsync()
    {
        var keys = await _fixture.CreateContext().Set<Counter>()
            .AsNoTracking()
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(Ct);

        return keys
            .Where(x => x.Key.StartsWith(DroppedRecordKeys.Base(DropPipeline.Issues) + ":", StringComparison.Ordinal))
            .Sum(x => (long)x.Value);
    }

    [TimedFact]
    public async Task Aggregator_ClientSourceAtItsIssueCap_FoldsNewErrorsOfEveryApplicationAndCountsThem()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        await AddAsync(
            ClientError("blog", "N1", basis),
            ClientError("blog", "N2", basis.AddSeconds(1)),
            ClientError("blog", "N3", basis.AddSeconds(2)),
            ClientError("shop", "S1", basis.AddSeconds(3)));

        await Aggregator(maxDistinctErrorGroups: 2, configure: x => x.MaxNewClientIssuesPerMinute = 0).ExecuteAsync(Ct);

        var groups = await ClientGroupsAsync();
        groups.Count(x => !string.Equals(x.ExceptionType, "{other}", StringComparison.Ordinal)).ShouldBe(2);
        ClientOther(groups).Count.ShouldBe(2);
        (await FoldedCountAsync()).ShouldBe(2);
    }

    [TimedFact]
    public async Task Aggregator_NewClientIssuesPastThePerMinuteLimit_FoldWithoutTakingAPlace()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var time = new FakeTimeProvider(new DateTimeOffset(basis));
        var admissions = new ClientIssueAdmissions();
        await AddAsync(
            ClientError("shop", "A", basis),
            ClientError("shop", "B", basis.AddSeconds(1)),
            ClientError("shop", "C", basis.AddSeconds(2)));

        await Aggregator(configure: x => x.MaxNewClientIssuesPerMinute = 2, time: time, admissions: admissions).ExecuteAsync(Ct);

        var first = await ClientGroupsAsync();
        first.Count(x => !string.Equals(x.ExceptionType, "{other}", StringComparison.Ordinal)).ShouldBe(2);
        ClientOther(first).Count.ShouldBe(1);
        (await FoldedCountAsync()).ShouldBe(1);

        // A minute later the folded error opens its own issue.
        time.Advance(TimeSpan.FromMinutes(1));
        await AddAsync(ClientError("shop", "C", basis.AddMinutes(1)));

        await Aggregator(configure: x => x.MaxNewClientIssuesPerMinute = 2, time: time, admissions: admissions).ExecuteAsync(Ct);

        (await ClientGroupsAsync()).ShouldContain(x => string.Equals(x.Culprit, "C", StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task Aggregator_NewClientIssuesOfTwoApplications_ShareOnePerMinuteLimit()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var time = new FakeTimeProvider(new DateTimeOffset(basis));
        await AddAsync(
            ClientError("shop", "A", basis),
            ClientError("blog", "B", basis.AddSeconds(1)),
            ClientError("shop", "C", basis.AddSeconds(2)),
            ClientError("blog", "D", basis.AddSeconds(3)));

        await Aggregator(configure: x => x.MaxNewClientIssuesPerMinute = 2, time: time).ExecuteAsync(Ct);

        var groups = await ClientGroupsAsync();
        groups.Count(x => !string.Equals(x.ExceptionType, "{other}", StringComparison.Ordinal)).ShouldBe(2);
        ClientOther(groups).Count.ShouldBe(2);
        (await FoldedCountAsync()).ShouldBe(2);
    }

    [TimedFact]
    public async Task Aggregator_NewServerIssuesPastTheClientPerMinuteLimit_AllOpen()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var server = new[] { "A", "B", "C" }
            .Select(x =>
            {
                var error = ClientError("orders", "OrderHandler", basis, type: x + "Exception");
                error.Source = ErrorSource.Job;

                return error;
            })
            .ToArray();
        await AddAsync(server);

        await Aggregator(configure: x => x.MaxNewClientIssuesPerMinute = 1).ExecuteAsync(Ct);

        var groups = await _fixture.CreateContext().Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Source == ErrorSource.Job)
            .ToListAsync(Ct);
        groups.Count.ShouldBe(3);
        (await FoldedCountAsync()).ShouldBe(0);
    }

    [TimedFact]
    public async Task Aggregator_ClientErrorsNamedOther_TakePlacesLikeAnyName()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        await AddAsync(
            ClientError("shop", "X", basis, type: "{other}"),
            ClientError("shop", "Y", basis.AddSeconds(1), type: "{other}"));

        await Aggregator(maxDistinctErrorGroups: 1).ExecuteAsync(Ct);

        var groups = await ClientGroupsAsync();
        groups.Count.ShouldBe(2);
        ClientOther(groups).Count.ShouldBe(1);
    }

    // Counts DELETE statements, not commands: a batched save sends many statements in one command.
    private sealed class DeleteStatementCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            var text = command.CommandText;
            for (var at = text.IndexOf("DELETE ", StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf("DELETE ", at + 1, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
