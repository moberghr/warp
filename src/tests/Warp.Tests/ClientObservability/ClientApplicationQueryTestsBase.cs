using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// One frontend's overview (§8.27). Issues are grouped by the real <see cref="ErrorGroupAggregator{TContext}"/>, so these
/// tests also hold the fingerprint recomputed on read to the one the aggregator stored.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClientApplicationQueryTestsBase : IAsyncLifetime
{
    private const string App = "shop-web";

    private readonly IDatabaseFixture _fixture;

    protected ClientApplicationQueryTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetOverview_NoStoredEvents_IsNull()
    {
        await InsertAsync(Event("other-web", ClientEventType.Error, DateTime.UtcNow));

        (await CreateService().GetOverview(App, Ct)).ShouldBeNull();
    }

    [TimedFact]
    public async Task GetOverview_ComparesWithThePeriodBefore()
    {
        var now = DateTime.UtcNow;
        await InsertAsync(
            Event(App, ClientEventType.Error, now.AddHours(-1), session: "a"),
            Event(App, ClientEventType.Log, now.AddHours(-1), session: "a"),
            Event(App, ClientEventType.Log, now.AddHours(-2), session: "b"),
            Event(App, ClientEventType.Event, now.AddHours(-2), session: "b"),
            Event(App, ClientEventType.Request, now.AddHours(-2), session: "b"),
            Event(App, ClientEventType.Error, now.AddHours(-30), session: "c"),
            Event(App, ClientEventType.Error, now.AddHours(-30), session: "c"),
            Event(App, ClientEventType.Log, now.AddHours(-60), session: "d"),
            Event("other-web", ClientEventType.Error, now.AddHours(-1), session: "e"));

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.Current.ErrorCount.ShouldBe(1);
        overview.Current.EventCount.ShouldBe(5); // every type, the request too
        overview.Current.ErrorRate.ShouldBe(0.2);
        overview.Current.SessionCount.ShouldBe(2);
        overview.Current.SessionsWithErrors.ShouldBe(1);

        var previous = overview.Previous.ShouldNotBeNull();
        previous.ErrorCount.ShouldBe(2);
        previous.EventCount.ShouldBe(2);
        previous.SessionCount.ShouldBe(1);
        previous.SessionsWithErrors.ShouldBe(1);

        overview.Hours.Count.ShouldBe(25);
        overview.Hours.Sum(x => x.Errors).ShouldBe(1);
        overview.Hours.Sum(x => x.Events).ShouldBe(5);
    }

    [TimedFact]
    public async Task GetOverview_PeriodStartsWithinAnHour_HoursAddUpToThePeriod()
    {
        // 12:45 yesterday is in the period, 12:15 is not; both are in the first clock hour.
        var now = new DateTime(2026, 5, 12, 12, 30, 0, DateTimeKind.Utc);
        var fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        var error = Error("TypeError", "/cart", now.AddHours(-24).AddMinutes(15), "a", "1.0");
        await InsertAsync(
            error,
            Event(App, ClientEventType.Error, now.AddHours(-24).AddMinutes(-15)),
            Event(App, ClientEventType.Log, now.AddHours(-24).AddMinutes(20)),
            Event(App, ClientEventType.Log, now));
        await GroupAsync(error);
        await InsertAsync(new Statistic { Key = ErrorGroupKeys.HourlyAppKey(fingerprint, App, error.Timestamp), Value = 1 });

        var overview = (await CreateService(now: now).GetOverview(App, Ct)).ShouldNotBeNull();

        overview.Hours.Count.ShouldBe(25);
        overview.Hours[0].Hour.ShouldBe(new DateTime(2026, 5, 11, 12, 0, 0, DateTimeKind.Utc));
        (overview.Hours[0].Errors, overview.Hours[0].Events).ShouldBe((1, 2));
        (overview.Hours[^1].Errors, overview.Hours[^1].Events).ShouldBe((0, 1));
        overview.Hours.Sum(x => x.Errors).ShouldBe(overview.Current.ErrorCount);
        overview.Hours.Sum(x => x.Events).ShouldBe(overview.Current.EventCount);

        var issue = overview.Issues.ShouldHaveSingleItem();
        issue.Trend.Count.ShouldBe(25);
        issue.Trend[0].ShouldBe(1);
        issue.RecentCount.ShouldBe(issue.Trend.Sum());
    }

    [TimedFact]
    public async Task GetOverview_BrowserClockAheadIntoTheNextHour_CountsInTheCurrentHour()
    {
        var now = new DateTime(2026, 5, 12, 12, 58, 0, DateTimeKind.Utc);
        await InsertAsync(Event(App, ClientEventType.Error, now.AddMinutes(4)));

        var overview = (await CreateService(now: now).GetOverview(App, Ct)).ShouldNotBeNull();

        overview.Current.ErrorCount.ShouldBe(1);
        (overview.Hours[^1].Errors, overview.Hours[^1].Events).ShouldBe((1, 1));
    }

    [TimedFact]
    public async Task GetOverview_NameInAnotherCase_IsTheStoredFrontendWithItsTrend()
    {
        var now = Now();
        var error = Error("TypeError", "/cart", now.AddHours(-1), "a", "1.0");
        await InsertAsync(error);
        await GroupAsync(error);
        await InsertAsync(new Statistic { Key = ErrorGroupKeys.HourlyAppKey(ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart"), App, error.Timestamp), Value = 3 });

        var overview = (await CreateService().GetOverview("Shop-Web", Ct)).ShouldNotBeNull();

        overview.Application.ShouldBe(App);
        overview.Issues.ShouldHaveSingleItem().RecentCount.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetIssueEvents_NameInAnotherCase_FindsTheStoredFrontendsEvents()
    {
        var error = Error("TypeError", "/cart", Now(), "a", "1.0");
        await InsertAsync(error);

        var events = await CreateService().GetIssueEvents("Shop-Web", ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart"), Ct);

        events.ShouldHaveSingleItem().Id.ShouldBe(error.Id);
    }

    [TimedFact]
    public async Task GetOverview_EventsDoNotReachThePeriodBefore_HasNothingToCompareWith()
    {
        await InsertAsync(Event(App, ClientEventType.Log, DateTime.UtcNow.AddHours(-30)));

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.Previous.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetOverview_MoreErrorsThanOneReadCounts_SaysSoAndDoesNotCompare()
    {
        var now = DateTime.UtcNow;
        await InsertAsync(
            Event(App, ClientEventType.Error, now.AddHours(-1), session: "a"),
            Event(App, ClientEventType.Error, now.AddHours(-2), session: "b"),
            Event(App, ClientEventType.Error, now.AddHours(-30), session: "c"),
            Event(App, ClientEventType.Log, now.AddHours(-60), session: "d"));

        var capped = (await CreateService(maxCountedErrors: 1).GetOverview(App, Ct)).ShouldNotBeNull();
        capped.ErrorCountsAreCapped.ShouldBeTrue();
        capped.Current.ErrorCount.ShouldBe(1);
        capped.Current.SessionsWithErrors.ShouldBe(2); // counted in full
        capped.Previous.ShouldBeNull();

        var exact = (await CreateService(maxCountedErrors: 3).GetOverview(App, Ct)).ShouldNotBeNull();
        exact.ErrorCountsAreCapped.ShouldBeFalse();
        exact.Current.ErrorCount.ShouldBe(2);
        exact.Previous.ShouldNotBeNull().ErrorCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetOverview_SessionIdsDifferOnlyInCase_AreTheSameSessionsInBothCounts()
    {
        // One session or two, as the database compares them: never more sessions with errors than sessions.
        var now = DateTime.UtcNow;
        await InsertAsync(
            Event(App, ClientEventType.Error, now.AddHours(-1), session: "Tab-A"),
            Event(App, ClientEventType.Error, now.AddHours(-1), session: "tab-a"),
            Event(App, ClientEventType.Error, now.AddHours(-30), session: "Tab-B"),
            Event(App, ClientEventType.Error, now.AddHours(-30), session: "tab-b"),
            Event(App, ClientEventType.Log, now.AddHours(-60), session: "old"));

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.Current.SessionsWithErrors.ShouldBe(overview.Current.SessionCount);
        var previous = overview.Previous.ShouldNotBeNull();
        previous.SessionsWithErrors.ShouldBe(previous.SessionCount);
    }

    [TimedFact]
    public async Task GetOverview_SessionWithAnErrorStoredBetweenTheTwoCounts_IsNoMoreSessionsWithErrorsThanSessions()
    {
        var now = DateTime.UtcNow;
        await InsertAsync(Event(App, ClientEventType.Error, now.AddHours(-1), session: "a"));
        var late = Event(App, ClientEventType.Error, now.AddMinutes(-1), session: "b");
        var flush = new StoreBeforeSecondSessionCount(() => InsertAsync(late));
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(flush).Options);

        var overview = (await new ClientApplicationQueryService(ctx, TimeProvider.System, Options.Create(new WarpConfiguration())).GetOverview(App, Ct)).ShouldNotBeNull();

        flush.HasStored.ShouldBeTrue();
        overview.Current.SessionCount.ShouldBe(1);
        overview.Current.SessionsWithErrors.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetOverview_JobFailedAnAttempt_IsListedWhileItRetriesAndNotOnceItSucceeded()
    {
        var now = DateTime.UtcNow;
        var trace = Guid.NewGuid();
        Job JobIn(State state)
        {
            var job = FailedJob(Guid.NewGuid(), trace, now.AddHours(-2));
            job.CurrentState = state;

            return job;
        }

        var failed = JobIn(State.Failed);
        var scheduled = JobIn(State.Scheduled);
        var processing = JobIn(State.Processing);
        var succeeded = JobIn(State.Completed);
        var deleted = JobIn(State.Deleted);
        var neverFailed = JobIn(State.Enqueued);
        await InsertAsync(
            Request("/api/orders", 100, """{"status":202}""", now.AddHours(-2), trace),
            failed,
            scheduled,
            processing,
            succeeded,
            deleted,
            neverFailed,
            new JobLog { JobId = scheduled.Id, EventType = "Failed", Timestamp = now.AddMinutes(-9) },
            new JobLog { JobId = scheduled.Id, EventType = "Failed", Timestamp = now.AddMinutes(-1) },
            new JobLog { JobId = scheduled.Id, EventType = "Scheduled", Timestamp = now },
            new JobLog { JobId = processing.Id, EventType = "Failed", Timestamp = now.AddMinutes(-2) },
            new JobLog { JobId = failed.Id, EventType = "Failed", Timestamp = now.AddMinutes(-3) },
            new JobLog { JobId = succeeded.Id, EventType = "Failed", Timestamp = now.AddMinutes(-4) },
            new JobLog { JobId = deleted.Id, EventType = "Failed", Timestamp = now.AddMinutes(-5) },
            new JobLog { JobId = neverFailed.Id, EventType = "Enqueued", Timestamp = now.AddMinutes(-6) });

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.ServerFailures.Select(x => (x.JobId, x.IsRetrying))
            .ShouldBe([(scheduled.Id, true), (processing.Id, true), (failed.Id, false)]);
        overview.ServerFailures[0].Timestamp.ShouldBe(now.AddMinutes(-1), TimeSpan.FromMilliseconds(1));
    }

    [TimedFact]
    public async Task GetOverview_MoreEventsThanOneReadTakes_SaysSo()
    {
        var now = DateTime.UtcNow;
        await InsertAsync(Vital(App, "LCP", 1000, now.AddMinutes(-1)), Vital(App, "LCP", 9000, now.AddMinutes(-2)));

        var capped = (await CreateService(maxLatestEvents: 1).GetOverview(App, Ct)).ShouldNotBeNull();
        capped.LatestEventsAreCapped.ShouldBeTrue();
        capped.Vitals.ShouldHaveSingleItem().P75Value.ShouldBe(1000);

        (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull().LatestEventsAreCapped.ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetOverview_Issues_CarrySessionsAndTheReleaseThatBroughtThem()
    {
        var now = Now();
        var old = Error("TypeError", "/cart", now.AddHours(-40), "a", "1.0");
        var oldAgain = Error("TypeError", "/cart", now.AddHours(-2), "b", "2.0");
        var brandNew = Error("RangeError", "/checkout", now.AddHours(-1), "b", "2.0");
        await InsertAsync(old, oldAgain, brandNew);
        await GroupAsync(old, oldAgain, brandNew);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.IssueCount.ShouldBe(2);
        overview.Issues.Select(x => x.ExceptionType).ShouldBe(["RangeError", "TypeError"]);

        var range = overview.Issues[0];
        range.FirstRelease.ShouldBe("2.0");
        range.IsNewInCurrentRelease.ShouldBeTrue();
        range.SessionsAffected.ShouldBe(1);
        range.LastEventId.ShouldBe(brandNew.Id);
        range.LastSessionId.ShouldBe("b");

        var type = overview.Issues[1];
        type.Count.ShouldBe(2);
        type.FirstRelease.ShouldBe("1.0");
        type.IsNewInCurrentRelease.ShouldBeFalse();
        type.SessionsAffected.ShouldBe(2);

        overview.Releases.Select(x => (x.Release, x.IsCurrent, x.ErrorCount, x.SessionsWithErrors, x.NewIssueCount))
            .ShouldBe([("2.0", true, 2, 1, 1), ("1.0", false, 1, 1, 1)]);
        overview.ErrorSessions.Select(x => (x.SessionId, x.ErrorCount, x.LastError))
            .ShouldBe([("b", 2, "RangeError"), ("a", 1, "TypeError")]);
    }

    [TimedFact]
    public async Task GetOverview_FirstOccurrenceNoLongerStored_DoesNotGuessItsRelease()
    {
        var now = Now();
        var trimmed = Error("TypeError", "/cart", now.AddDays(-3), "a", "1.0");
        var stored = Error("TypeError", "/cart", now.AddHours(-1), "b", "2.0");
        await InsertAsync(stored, Event(App, ClientEventType.Log, now.AddHours(-5), release: "1.0"));
        await GroupAsync(trimmed, stored);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        var issue = overview.Issues.ShouldHaveSingleItem();
        issue.Count.ShouldBe(2);
        issue.FirstRelease.ShouldBeNull();
        issue.IsNewInCurrentRelease.ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetOverview_FirstOccurrenceNoLongerStored_ItsRecordedReleaseStillCounts()
    {
        var now = Now();
        var trimmed = Error("TypeError", "/cart", now.AddHours(-3), "a", "2.0");
        var stored = Error("TypeError", "/cart", now.AddHours(-1), "b", "2.0");
        await InsertAsync(stored, Event(App, ClientEventType.Log, now.AddHours(-5), release: "1.0"));
        await GroupAsync(withReleases: true, trimmed, stored);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        var issue = overview.Issues.ShouldHaveSingleItem();
        issue.FirstRelease.ShouldBe("2.0");
        issue.IsNewInCurrentRelease.ShouldBeTrue();
    }

    [TimedFact]
    public async Task GetOverview_IssueAnotherApplicationHadFirst_IsListedWithOnlyItsOwnTrend()
    {
        var now = Now();
        var theirs = Error("TypeError", "/cart", now.AddHours(-3), "x", release: null, app: "admin-web");
        var ours = Error("TypeError", "/cart", now.AddHours(-1), "y", release: null);
        var foreign = Error("RangeError", "/admin", now.AddHours(-1), "x", release: null, app: "admin-web");
        await InsertAsync(theirs, ours, foreign);
        await GroupAsync(theirs, ours, foreign);

        var fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        await InsertAsync(
            new Statistic { Key = ErrorGroupKeys.HourlyAppKey(fingerprint, App, now.AddHours(-1)), Value = 3 },
            new Statistic { Key = ErrorGroupKeys.HourlyAppKey(fingerprint, "admin-web", now.AddHours(-1)), Value = 40 });

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        var issue = overview.Issues.ShouldHaveSingleItem();
        issue.Fingerprint.ShouldBe(fingerprint);
        issue.RecentCount.ShouldBe(3);
        issue.Trend.Count.ShouldBe(25);
        issue.Trend[^2].ShouldBe(3);
        issue.SessionsAffected.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetOverview_ResolvedIssue_IsNotListed()
    {
        var error = Error("TypeError", "/cart", Now().AddHours(-1), "a", "1.0");
        await InsertAsync(error);
        await GroupAsync(error);

        var ctx = _fixture.CreateContext();
        (await ctx.Set<ErrorGroup>().SingleAsync(Ct)).Status = ErrorGroupStatus.Resolved;
        await ctx.SaveChangesAsync(Ct);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.Issues.ShouldBeEmpty();
        overview.IssueCount.ShouldBe(0);
    }

    [TimedFact]
    public async Task GetOverview_VitalsAndRequests_AreThisApplicationsOwn()
    {
        var now = DateTime.UtcNow;
        var trace = Guid.NewGuid();
        await InsertAsync(
            Vital(App, "LCP", 1000, now.AddHours(-1)),
            Vital(App, "LCP", 2000, now.AddHours(-1)),
            Vital(App, "LCP", 3000, now.AddHours(-1)),
            Vital(App, "LCP", 4000, now.AddHours(-1)),
            Vital(App, "made-up", 1, now.AddHours(-1)),
            Vital("other-web", "LCP", 90_000, now.AddHours(-1)),
            Request("/api/orders/17", 100, """{"status":500}""", now.AddMinutes(-3), trace),
            Request("/api/orders/18", 300, """{"status":0}""", now.AddMinutes(-4), traceId: null),
            Request("/api/orders/19", 200, """{"status":404}""", now.AddMinutes(-5), traceId: null),
            Request("/api/cart", 900, "not json", now.AddMinutes(-5), traceId: null));

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        var vital = overview.Vitals.ShouldHaveSingleItem();
        vital.Name.ShouldBe("LCP");
        vital.SampleCount.ShouldBe(4);
        vital.P75Value.ShouldBe(3000);

        overview.Requests.Count.ShouldBe(2);
        var orders = overview.Requests[0];
        orders.Path.ShouldBe("/api/orders/<num>");
        orders.Count.ShouldBe(3);
        orders.FailedCount.ShouldBe(2); // 500 and no response; a 404 is an answer
        orders.P75Ms.ShouldBe(300);
        orders.LastFailedTraceId.ShouldBe(trace);
        overview.Requests[1].FailedCount.ShouldBe(0);
    }

    [TimedFact]
    public async Task GetOverview_ServerWorkFailedOnARequestsTrace_IsListed()
    {
        var now = DateTime.UtcNow;
        var trace = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await InsertAsync(
            Request("/api/orders", 100, """{"status":202}""", now.AddMinutes(-3), trace),
            new EndpointCallLog { Method = "POST", RouteTemplate = "/api/orders", Outcome = AdapterCallOutcome.Failed, Timestamp = now.AddMinutes(-2), TraceId = trace, Application = "shop-api" },
            new EndpointCallLog { Method = "GET", RouteTemplate = "/unrelated", Outcome = AdapterCallOutcome.Failed, Timestamp = now.AddMinutes(-2), TraceId = Guid.NewGuid() },
            FailedJob(jobId, trace, now.AddMinutes(-1)),
            FailedJob(Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(-1)));

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.ServerFailures.Select(x => (x.Source, x.TraceId, x.JobId, x.SessionId))
            .ShouldBe([(ErrorSource.Job, trace, jobId, "r"), (ErrorSource.Endpoint, trace, null, "r")]);
        overview.ServerFailures[1].Name.ShouldBe("POST /api/orders");
    }

    [TimedFact]
    public async Task GetIssueEvents_ReturnsOnlyThatIssuesErrorsNewestFirst()
    {
        var now = Now();
        var first = Error("TypeError", "/cart", now.AddHours(-2), "a", "1.0");
        var second = Error("TypeError", "/cart", now.AddHours(-1), "b", "1.0");
        second.TraceId = Guid.NewGuid();
        await InsertAsync(
            first,
            second,
            Error("RangeError", "/cart", now, "b", "1.0"),
            Error("TypeError", "/cart", now, "x", release: null, app: "admin-web"));

        var events = await CreateService().GetIssueEvents(App, ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart"), Ct);

        events.Select(x => (x.Id, x.RelatedTraceId)).ShouldBe([(second.Id, second.TraceId), (first.Id, null)]);
    }

    [TimedFact]
    public async Task GetIssueEvents_RowsFromBeforeTheColumn_AreFoundBesideStoredFingerprints()
    {
        var now = Now();
        var fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        var before = Error("TypeError", "/cart", now.AddHours(-2), "a", "1.0");

        // Its own columns would give another fingerprint, so finding it proves the stored one was read.
        var stored = Error("Renamed", "/elsewhere", now.AddHours(-1), "b", "1.0");
        stored.Fingerprint = fingerprint;
        await InsertAsync(before, stored, Error("RangeError", "/cart", now.AddHours(-3), "c", "1.0"));

        var events = await CreateService().GetIssueEvents(App, fingerprint, Ct);

        events.Select(x => x.Id).ShouldBe([stored.Id, before.Id]);
    }

    [TimedFact]
    public async Task GetIssueEvents_RowFromBeforeTheColumnNewerThanAFullPage_ComesFirst()
    {
        // A browser clock a day behind puts rows stored after the upgrade below one stored before it.
        var now = Now();
        var fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        var before = Error("TypeError", "/cart", now.AddHours(-1), "a", "1.0");
        var stored = Enumerable.Range(0, 20)
            .Select(x =>
            {
                var row = Error("TypeError", "/cart", now.AddHours(-2).AddMinutes(-x), "b", "1.0");
                row.Fingerprint = fingerprint;

                return row;
            })
            .ToList();
        await InsertAsync([before, .. stored]);

        var events = await CreateService().GetIssueEvents(App, fingerprint, Ct);

        events.Count.ShouldBe(20);
        events[0].Id.ShouldBe(before.Id);
        events[^1].Id.ShouldBe(stored[18].Id);
    }

    [TimedFact]
    public async Task GetIssueEvents_OldestErrorHasAFingerprint_StillFindsALaterRowFromBeforeTheColumn()
    {
        var now = Now();
        var fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        var stored = Error("TypeError", "/cart", now.AddHours(-3), "a", "1.0");
        stored.Fingerprint = fingerprint;
        var before = Error("TypeError", "/cart", now.AddHours(-1), "b", "1.0");
        await InsertAsync(stored, before);

        var events = await CreateService().GetIssueEvents(App, fingerprint, Ct);

        events.Select(x => x.Id).ShouldBe([before.Id, stored.Id]);
    }

    [TimedFact]
    public async Task GetOverview_MoreSharedIssuesThanTwoHundred_CountsEveryOne()
    {
        // Every group was first seen by admin-web; this frontend has a stored error of each.
        var now = Now();
        var groups = Enumerable.Range(0, 201)
            .Select(x => new ErrorGroup
            {
                Fingerprint = $"fp-{x}",
                Source = ErrorSource.Client,
                Kind = ErrorKind.Exception,
                ExceptionType = "TypeError",
                Title = "boom",
                Culprit = "/cart",
                Application = "admin-web",
                FirstSeenAt = now.AddHours(-2),
                LastSeenAt = now.AddHours(-1),
                Count = 1,
                Status = ErrorGroupStatus.Unresolved,
            });
        var errors = Enumerable.Range(0, 201)
            .Select(x =>
            {
                var row = Error("TypeError", "/cart", now.AddMinutes(-x), "a", "1.0");
                row.Fingerprint = $"fp-{x}";

                return row;
            });
        await InsertAsync([.. groups, .. errors]);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.IssueCount.ShouldBe(201);
    }

    [TimedFact]
    public async Task GetOverview_JobCreatedLongAgoFailedNow_IsTheLatestServerFailureAtItsFailureTime()
    {
        var now = DateTime.UtcNow;
        var trace = Guid.NewGuid();
        var old = Guid.NewGuid();
        var recent = Guid.NewGuid();
        await InsertAsync(
            Request("/api/orders", 100, """{"status":202}""", now.AddMinutes(-3), trace),
            FailedJob(old, trace, now.AddDays(-3)),
            FailedJob(recent, trace, now.AddMinutes(-10)),
            new JobLog { JobId = old, EventType = "Failed", Timestamp = now.AddMinutes(-1) },
            new JobLog { JobId = old, EventType = "Failed", Timestamp = now.AddDays(-3) },
            new JobLog { JobId = recent, EventType = "Failed", Timestamp = now.AddMinutes(-9) });

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.ServerFailures.Select(x => x.JobId).ShouldBe([old, recent]);
        overview.ServerFailures[0].Timestamp.ShouldBe(now.AddMinutes(-1), TimeSpan.FromMilliseconds(1));
    }

    [TimedFact]
    public async Task GetOverview_MoreFailedJobsThanListed_KeepsTheLatestFailuresNotTheLatestCreated()
    {
        // Ten jobs without a failure log, so known by their creation, and an older one that failed last.
        var now = DateTime.UtcNow;
        var trace = Guid.NewGuid();
        var old = Guid.NewGuid();
        await InsertAsync(
            [
                Request("/api/orders", 100, """{"status":202}""", now.AddMinutes(-3), trace),
                FailedJob(old, trace, now.AddDays(-3)),
                new JobLog { JobId = old, EventType = "Failed", Timestamp = now.AddMinutes(-1) },
                .. Enumerable.Range(0, 10).Select(x => FailedJob(Guid.NewGuid(), trace, now.AddMinutes(-10 - x))),
            ]);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.ServerFailures.Count.ShouldBe(10);
        overview.ServerFailures[0].JobId.ShouldBe(old);
        overview.ServerFailures[^1].Timestamp.ShouldBe(now.AddMinutes(-18), TimeSpan.FromMilliseconds(1));
    }

    [TimedFact]
    public async Task GetOverview_FailureBehindTheOldestOfManyTraces_IsListed()
    {
        // The request itself succeeded, so nothing puts its trace ahead of the 200 newer ones.
        var now = DateTime.UtcNow;
        var trace = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await InsertAsync(
            [
                .. Enumerable.Range(0, 200).Select(x => Request("/api/cart", 100, """{"status":200}""", now.AddMinutes(-1).AddSeconds(-x), Guid.NewGuid())),
                Request("/api/orders", 100, """{"status":202}""", now.AddHours(-1), trace),
                FailedJob(jobId, trace, now.AddHours(-1)),
            ]);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        overview.ServerFailures.ShouldHaveSingleItem().JobId.ShouldBe(jobId);
        overview.LatestEventsAreCapped.ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetOverview_StoredFingerprints_ReachPastTheNewestThousandErrors()
    {
        var now = Now();
        var rare = Error("TypeError", "/cart", now.AddHours(-5), "rare", "1.0");
        rare.Fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        var noise = Enumerable.Range(0, 1_001)
            .Select(x =>
            {
                var row = Error("RangeError", "/noise", now.AddSeconds(-x), "noise", "1.0");
                row.Fingerprint = ErrorFingerprint.Compute(ErrorSource.Client, "RangeError", "/noise");

                return row;
            });
        await InsertAsync([rare, .. noise]);
        await GroupAsync(rare);

        var overview = (await CreateService().GetOverview(App, Ct)).ShouldNotBeNull();

        var issue = overview.Issues.ShouldHaveSingleItem();
        issue.SessionsAffected.ShouldBe(1);
        issue.LastEventId.ShouldBe(rare.Id);
        overview.ErrorsAreCapped.ShouldBeFalse();
    }

    // Whole seconds: SQL Server and PostgreSQL round finer ones differently, and these tests compare a first occurrence.
    private static DateTime Now()
    {
        var now = DateTime.UtcNow;

        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
    }

    private static ClientEventLog Event(string app, ClientEventType type, DateTime at, string? session = null, string? release = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Application = app,
            Type = type,
            Timestamp = at,
            ReceivedAt = at,
            SessionId = session,
            Release = release,
        };

    private static ClientEventLog Error(string name, string url, DateTime at, string session, string? release, string app = App)
    {
        var row = Event(app, ClientEventType.Error, at, session, release);
        row.Name = name;
        row.Message = "boom 42";
        row.Url = url;

        return row;
    }

    private static ClientEventLog Vital(string app, string name, double value, DateTime at)
    {
        var row = Event(app, ClientEventType.Vital, at);
        row.Name = name;
        row.Value = value;

        return row;
    }

    private static ClientEventLog Request(string url, double duration, string properties, DateTime at, Guid? traceId)
    {
        var row = Event(App, ClientEventType.Request, at, session: "r");
        row.Name = "POST";
        row.Url = url;
        row.Value = duration;
        row.Properties = properties;
        row.TraceId = traceId;

        return row;
    }

    private static Job FailedJob(Guid id, Guid traceId, DateTime at)
        => new()
        {
            Id = id,
            Kind = JobKind.Job,
            Type = "Shop.ShipOrder",
            CurrentState = State.Failed,
            CreateTime = at,
            ScheduleTime = at,
            TraceId = traceId,
        };

    // A flush that lands between the period's session count and its count of sessions with errors.
    private sealed class StoreBeforeSecondSessionCount(Func<Task> store) : DbCommandInterceptor
    {
        private int _distinctCounts;

        public bool HasStored { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("DISTINCT", StringComparison.OrdinalIgnoreCase) && ++_distinctCounts == 2)
            {
                await store();
                HasStored = true;
            }

            return result;
        }
    }

    private ClientApplicationQueryService CreateService(int maxCountedErrors = 10_000, int maxLatestEvents = 3_000, DateTime? now = null)
        => new(_fixture.CreateContext(), now is null ? TimeProvider.System : new FakeTimeProvider(new DateTimeOffset(now.Value, TimeSpan.Zero)), Options.Create(new WarpConfiguration()), maxCountedErrors, maxLatestEvents);

    private async Task InsertAsync(params object[] rows)
    {
        var ctx = _fixture.CreateContext();
        ctx.AddRange(rows);

        await ctx.SaveChangesAsync(Ct);
    }

    // The occurrences the client-event flusher appends for these errors, grouped by the real task.
    private Task GroupAsync(params ClientEventLog[] errors) => GroupAsync(withReleases: false, errors);

    // Without releases: as an issue from before they were recorded.
    private async Task GroupAsync(bool withReleases, params ClientEventLog[] errors)
    {
        await InsertAsync(
        [
            .. errors.Select(x => ErrorOccurrenceFactory.FromError(
                ErrorSource.Client, x.Name, x.Message, x.Stack, x.Url ?? string.Empty, traceId: null, x.Application, x.Timestamp, withReleases ? x.Release : null)),
        ]);

        await new ErrorGroupAggregator<TestContext>(
            new TestServerContext(_fixture.CreateContext()),
            Options.Create(new WarpServerConfiguration()),
            TimeProvider.System,
            TestNotifiers.EmptyDispatcher(),
            new ClientIssueAdmissions(),
            NullLogger<ErrorGroupAggregator<TestContext>>.Instance).ExecuteAsync(Ct);
    }
}
