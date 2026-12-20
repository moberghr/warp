using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Admin;

// The SQL the dashboard's job reads send (rule 6.15 and the large-table fixes): a state the index filters on goes out as a
// literal, a finished list is ordered by finish time only up to a limit and by create time past it, a page past the
// end only counts, the spawned-jobs read is narrowed to the spawner's trace, the worker's current job is read by kind and state, and the status counts are one grouped count.
// Next to each shape, the rows: what the rewritten read returns for ordinary data is what the old one returned.
[GenerateDatabaseTests]
public abstract class DashboardJobReadShapeTestsBase : IAsyncLifetime
{
    private static readonly DateTime Noon = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected DashboardJobReadShapeTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetJobsList_EveryState_SendsTheStateAsALiteral()
    {
        // One due job per state, so no list stops after its count.
        await SaveAsync([.. Enum.GetValues<State>().Select(x => NewJob(x, Noon))]);

        foreach (var state in Enum.GetValues<State>())
        {
            var recorder = await ObserveAsync(ctx => Queries(ctx).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, state));

            var statements = recorder.Statements
                .Where(x => Mentions(x.Sql, nameof(Job.CurrentState)))
                .ToList();
            statements.Count.ShouldBe(2, $"{state}: the count and the page");
            statements.ShouldAllBe(x => ComparesToLiteral(x.Sql, nameof(Job.CurrentState), (int)state), $"{state}: the state as a literal");
            statements.ShouldAllBe(x => !ComparesToParameter(x.Sql, nameof(Job.CurrentState)), $"{state}: no state parameter");
        }
    }

    [TimedFact]
    public async Task GetJobsByType_WithAState_SendsTheStateAsALiteral()
    {
        var recorder = await ObserveAsync(ctx => Queries(ctx).GetJobsByType(new BaseListRequest { Page = 0, PageSize = 20 }, "Acme.Send", State.Enqueued));

        recorder.Statements.Count.ShouldBe(2);
        recorder.Statements.ShouldAllBe(x => ComparesToLiteral(x.Sql, nameof(Job.CurrentState), (int)State.Enqueued));
        recorder.Statements.ShouldAllBe(x => !ComparesToParameter(x.Sql, nameof(Job.CurrentState)));
    }

    [TimedFact]
    public async Task GetWarpStatus_JobCounts_OneGroupedCountAndTheEnqueuedCountWithALiteralState()
    {
        var recorder = await ObserveAsync(ctx => Stats(ctx, TimeProvider.System).GetWarpStatus());

        var jobStatements = recorder.Statements
            .Where(x => Mentions(x.Sql, nameof(Job.CurrentState)))
            .ToList();
        jobStatements.Count.ShouldBe(2);
        jobStatements.Count(x => x.Sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);

        var enqueued = jobStatements.Single(x => !x.Sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase));
        ComparesToLiteral(enqueued.Sql, nameof(Job.CurrentState), (int)State.Enqueued).ShouldBeTrue(enqueued.Sql);
        ComparesToParameter(enqueued.Sql, nameof(Job.CurrentState)).ShouldBeFalse(enqueued.Sql);
        Mentions(enqueued.Sql, nameof(Job.ScheduleTime)).ShouldBeTrue(enqueued.Sql);
    }

    [TimedFact]
    public async Task GetJobsList_FinishedListUpToTheLimit_OrdersByFinishTime()
    {
        await SaveAsync(NewJob(State.Completed, Noon), NewJob(State.Completed, Noon.AddMinutes(1)));

        var recorder = await ObserveAsync(ctx => Queries(ctx, finishedOrderLimit: 2).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, State.Completed));

        recorder.Statements.Count.ShouldBe(2);
        recorder.Statements.Count(x => MentionsJobLog(x.Sql)).ShouldBe(1, "the page orders by the latest terminal log row");
    }

    [TimedFact]
    public async Task GetJobsList_FinishedListUpToTheLimit_PlanReadsTheJobLogOncePerJob()
    {
        // The finish time falls back to the create time. Written as COALESCE((subquery), CreateTime), SQL Server expands
        // it to a CASE that names the subquery twice and probes the job_log index twice per job; the page's plan must
        // reach job_log through one operator, on every database.
        var first = NewJob(State.Completed, Noon);
        await SaveAsync(first, NewJob(State.Completed, Noon.AddMinutes(1)));
        await SaveLogsAsync([TerminalLog(first.Id, nameof(State.Completed), Noon.AddHours(1))]);

        var recorder = await ObserveAsync(ctx => Queries(ctx, finishedOrderLimit: 2).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, State.Completed));

        var page = recorder.Statements.Single(x => MentionsJobLog(x.Sql));
        Regex.Count(page.Sql, @"job_?log\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).ShouldBe(1, page.Sql);
        (await JobLogAccessesInPlanAsync(page)).ShouldBe(1, page.Sql);
    }

    [TimedFact]
    public async Task GetJobsList_FinishedListPastTheLimit_ReadsNoJobLog()
    {
        await SaveAsync(NewJob(State.Completed, Noon), NewJob(State.Completed, Noon.AddMinutes(1)), NewJob(State.Completed, Noon.AddMinutes(2)));

        var recorder = await ObserveAsync(ctx => Queries(ctx, finishedOrderLimit: 2).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, State.Completed));

        recorder.Statements.Count.ShouldBe(2);
        recorder.Statements.ShouldAllBe(x => !MentionsJobLog(x.Sql));
    }

    [TimedFact]
    public async Task GetJobsList_FinishedPageAtTheEnd_OnlyCounts()
    {
        await SaveAsync(NewJob(State.Completed, Noon), NewJob(State.Completed, Noon.AddMinutes(1)));

        PagedList<JobModel>? page = null;
        var recorder = await ObserveAsync(async ctx => page = await Queries(ctx).GetJobsList(new BaseListRequest { Page = 1, PageSize = 2 }, State.Completed));

        recorder.Statements.Count.ShouldBe(1, "the count, and no ordering query");
        page.ShouldNotBeNull();
        page.Items.ShouldBeEmpty();
        page.TotalCount.ShouldBe(2);
        page.PageCount.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetFailedJobsByType_PageFarPastTheEnd_OnlyCounts()
    {
        await SaveAsync(NewJob(State.Failed, Noon));

        var recorder = await ObserveAsync(ctx => Queries(ctx).GetFailedJobsByType(new BaseListRequest { Page = int.MaxValue, PageSize = 500 }, "Acme.Send"));

        recorder.Statements.Count.ShouldBe(1);
        recorder.Statements.ShouldAllBe(x => !MentionsJobLog(x.Sql));
    }

    [TimedFact]
    public async Task GetFailedJobsByType_UpToTheLimit_OrdersByFinishTime()
    {
        await SaveAsync(NewJob(State.Failed, Noon));

        var recorder = await ObserveAsync(ctx => Queries(ctx).GetFailedJobsByType(new BaseListRequest { Page = 0, PageSize = 20 }, "Acme.Send"));

        recorder.Statements.Count(x => MentionsJobLog(x.Sql)).ShouldBe(1);
    }

    [TimedFact]
    public async Task GetJobDetailById_SpawnedJobs_NarrowedByTheSpawnersTrace()
    {
        var spawner = NewJob(State.Processing, Noon);
        await SaveAsync(spawner);

        var recorder = await ObserveAsync(ctx => Queries(ctx).GetJobDetailById(spawner.Id));

        var spawned = recorder.Statements
            .Where(x => Mentions(x.Sql, nameof(Job.SpawnedByJobId)))
            .Where(x => x.Sql.Contains("WHERE", StringComparison.OrdinalIgnoreCase))
            .Where(x => Matches(x.Sql, Column(nameof(Job.SpawnedByJobId)) + @"[""\]`]?\s*="))
            .ToList();
        spawned.Count.ShouldBe(2, "the count and the list");
        spawned.ShouldAllBe(x => Matches(x.Sql, Column(nameof(Job.TraceId)) + @"[""\]`]?\s*="));
    }

    [TimedFact]
    public async Task GetWorkerById_CurrentJob_ReadByKindAndStateLiterals()
    {
        var workerId = await SeedWorkerAsync(currentJobState: State.Processing);

        var recorder = await ObserveAsync(ctx => Stats(ctx, TimeProvider.System).GetWorkerById(workerId));

        var current = recorder.Statements.Single(x => Mentions(x.Sql, nameof(Job.CurrentWorkerId)));
        ComparesToLiteral(current.Sql, nameof(Job.Kind), (int)JobKind.Job).ShouldBeTrue(current.Sql);
        ComparesToLiteral(current.Sql, nameof(Job.CurrentState), (int)State.Processing).ShouldBeTrue(current.Sql);
    }

    [TimedFact]
    public async Task GetWorkerJobLogs_APage_ReadsThePartialWorkerIndex()
    {
        // The index holds only rows with a worker (WorkerId IS NOT NULL); the read's equality implies that, which is
        // what lets a database use it. A row without a worker and one of another worker sit beside the page.
        var workerId = await SeedWorkerAsync(currentJobState: State.Processing);
        var jobId = Guid.NewGuid();
        await SaveLogsAsync(
        [
            WorkerLog(jobId, workerId, Noon),
            WorkerLog(jobId, workerId, Noon.AddSeconds(1)),
            WorkerLog(jobId, Guid.NewGuid(), Noon),
            WorkerLog(jobId, null, Noon),
        ]);

        PagedSlice<WorkerJobLogModel>? page = null;
        var recorder = await ObserveAsync(async ctx => page = await Stats(ctx, TimeProvider.System).GetWorkerJobLogs(workerId, new BaseListRequest { Page = 0, PageSize = 20 }));

        page.ShouldNotBeNull();
        page.Items.Count.ShouldBe(2);
        var read = recorder.Statements.First(x => MentionsJobLog(x.Sql));
        var (plan, _) = await PlanAsync(read, withoutSequentialScan: true);
        plan.ShouldContain(WorkerLogIndexName(), Case.Insensitive, read.Sql);
    }

    [TimedFact]
    public async Task GetWarpStatus_EveryKindAndState_CountsWhatThePerStateCountsCounted()
    {
        // Arrange: a different number of rows for every (kind, state), and one Enqueued job not yet due.
        var jobs = new List<Job>();
        foreach (var kind in Enum.GetValues<JobKind>())
        {
            foreach (var state in Enum.GetValues<State>())
            {
                var rows = ((((int)kind * 3) + (int)state) % 4) + 1;
                jobs.AddRange(Enumerable.Range(0, rows).Select(_ => NewJob(state, Noon.AddMinutes(-1), kind)));
            }
        }

        jobs.Add(NewJob(State.Enqueued, Noon.AddHours(1)));
        await SaveAsync([.. jobs]);

        int Expected(JobKind kind, params State[] states) => jobs.Count(x => x.Kind == kind && states.Contains(x.CurrentState));

        // Act
        var status = await Stats(_fixture.CreateContext(), new FakeTimeProvider(new DateTimeOffset(Noon))).GetWarpStatus();

        // Assert: the formulas of the per-state counts this replaced.
        var due = jobs.Count(x => x.Kind == JobKind.Job && x.CurrentState == State.Enqueued && x.ScheduleTime <= Noon);
        status.Created.ShouldBe(due);
        status.Pending.ShouldBe(due);
        status.Total.ShouldBe(jobs.Count(x => x.Kind == JobKind.Job));
        status.Scheduled.ShouldBe(Expected(JobKind.Job, State.Scheduled));
        status.Completed.ShouldBe(Expected(JobKind.Job, State.Completed));
        status.Failed.ShouldBe(Expected(JobKind.Job, State.Failed));
        status.Processing.ShouldBe(Expected(JobKind.Job, State.Processing));
        status.Awaiting.ShouldBe(Expected(JobKind.Job, State.Awaiting));
        status.Deleted.ShouldBe(Expected(JobKind.Job, State.Deleted));
        status.Messages.ShouldBe(Expected(JobKind.Message, State.Enqueued, State.Awaiting, State.Processing, State.Scheduled));
        status.Batches.ShouldBe(jobs.Count(x => x.Kind == JobKind.Batch && x.CurrentState != State.Deleted));
        status.BatchesProcessing.ShouldBe(Expected(JobKind.Batch, State.Processing));
        status.BatchesCompleted.ShouldBe(Expected(JobKind.Batch, State.Completed));
        status.BatchesFailed.ShouldBe(Expected(JobKind.Batch, State.Failed));
        status.BatchesAwaiting.ShouldBe(Expected(JobKind.Batch, State.Awaiting));
        status.BatchesDeleted.ShouldBe(Expected(JobKind.Batch, State.Deleted));
        status.MessagesEnqueued.ShouldBe(Expected(JobKind.Message, State.Enqueued));
        status.MessagesProcessing.ShouldBe(Expected(JobKind.Message, State.Processing));
        status.MessagesCompleted.ShouldBe(Expected(JobKind.Message, State.Completed));
        status.MessagesFailed.ShouldBe(Expected(JobKind.Message, State.Failed));
    }

    [TimedFact]
    public async Task GetJobsList_FinishedJobsOutOfCreateOrder_EveryPageMatchesTheWholeFinishOrder()
    {
        // Arrange: 45 completed jobs a minute apart, each finishing 0 to 9 minutes after it was created, so finish order
        // and create order differ, no two at the same time, plus jobs of other states.
        var jobs = Enumerable.Range(0, 45)
            .Select(i => NewJob(State.Completed, Noon.AddMinutes(i)))
            .ToList();
        var finished = jobs
            .Select((x, i) => (Job: x, At: x.CreateTime.AddMinutes((i * 7) % 10).AddSeconds(i)))
            .ToList();
        await SaveAsync([.. jobs, NewJob(State.Failed, Noon), NewJob(State.Enqueued, Noon)]);
        await SaveLogsAsync(finished.Select(x => TerminalLog(x.Job.Id, nameof(State.Completed), x.At)));

        var expected = finished
            .OrderByDescending(x => x.At)
            .Select(x => x.Job.Id)
            .ToList();

        // Act
        var pages = new List<PagedList<JobModel>>();
        for (var page = 0; page < 3; page++)
        {
            pages.Add(await Queries(_fixture.CreateContext()).GetJobsList(new BaseListRequest { Page = page, PageSize = 20 }, State.Completed));
        }

        // Assert
        pages.ShouldAllBe(x => x.TotalCount == 45);
        pages.ShouldAllBe(x => x.PageCount == 3);
        pages.SelectMany(x => x.Items).Select(x => x.Id).ShouldBe(expected);
    }

    [TimedFact]
    public async Task GetFailedJobsByType_FailedJobsOutOfCreateOrder_MatchesTheWholeFinishOrder()
    {
        var jobs = Enumerable.Range(0, 6)
            .Select(i => NewJob(State.Failed, Noon.AddMinutes(i), type: "Acme.Send"))
            .ToList();
        var finished = jobs
            .Select((x, i) => (Job: x, At: x.CreateTime.AddMinutes((i * 7) % 10).AddSeconds(i)))
            .ToList();
        await SaveAsync([.. jobs, NewJob(State.Failed, Noon, type: "Acme.Other")]);
        await SaveLogsAsync(finished.Select(x => TerminalLog(x.Job.Id, nameof(State.Failed), x.At)));

        var result = await Queries(_fixture.CreateContext()).GetFailedJobsByType(new BaseListRequest { Page = 0, PageSize = 20 }, "Acme.Send");

        result.TotalCount.ShouldBe(6);
        result.Items.ConvertAll(x => x.Id).ShouldBe([.. finished.OrderByDescending(x => x.At).Select(x => x.Job.Id)]);
    }

    [TimedFact]
    public async Task GetJobsList_UpToTheLimit_JobCreatedFirstAndFinishedLastIsFirst()
    {
        var first = NewJob(State.Completed, Noon);
        var second = NewJob(State.Completed, Noon.AddMinutes(1));
        var third = NewJob(State.Completed, Noon.AddMinutes(2));
        await SaveAsync(first, second, third);
        await SaveLogsAsync(
        [
            TerminalLog(first.Id, nameof(State.Completed), Noon.AddHours(3)),
            TerminalLog(second.Id, nameof(State.Completed), Noon.AddHours(1)),
            TerminalLog(third.Id, nameof(State.Completed), Noon.AddHours(2)),
        ]);

        var page = await Queries(_fixture.CreateContext(), finishedOrderLimit: 3).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, State.Completed);

        page.Items.ConvertAll(x => x.Id).ShouldBe([first.Id, third.Id, second.Id]);
    }

    [TimedFact]
    public async Task GetJobsList_UpToTheLimit_JobWithoutATerminalLogIsOrderedByItsCreateTime()
    {
        var finishedFirst = NewJob(State.Completed, Noon);
        var noLog = NewJob(State.Completed, Noon.AddHours(2));
        var finishedLast = NewJob(State.Completed, Noon.AddMinutes(1));
        await SaveAsync(finishedFirst, noLog, finishedLast);
        await SaveLogsAsync(
        [
            TerminalLog(finishedFirst.Id, nameof(State.Completed), Noon.AddHours(1)),
            TerminalLog(finishedLast.Id, nameof(State.Completed), Noon.AddHours(3)),
        ]);

        var page = await Queries(_fixture.CreateContext(), finishedOrderLimit: 3).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, State.Completed);

        page.Items.ConvertAll(x => x.Id).ShouldBe([finishedLast.Id, noLog.Id, finishedFirst.Id]);
    }

    [TimedFact]
    public async Task GetJobsList_PastTheLimit_PagesByCreateTimeDisjointAndComplete()
    {
        // Twelve completed jobs whose finish order is the reverse of their create order; the limit is five.
        var jobs = Enumerable.Range(0, 12)
            .Select(i => NewJob(State.Completed, Noon.AddMinutes(i)))
            .ToList();
        await SaveAsync([.. jobs]);
        await SaveLogsAsync(jobs.Select((x, i) => TerminalLog(x.Id, nameof(State.Completed), Noon.AddHours(12 - i))));

        var pages = await ReadPagesAsync(State.Completed, pageSize: 5, pages: 3, finishedOrderLimit: 5);

        pages.ShouldAllBe(x => x.TotalCount == 12);
        pages[0].Items.Count.ShouldBe(5);
        pages[1].Items.Count.ShouldBe(5);
        pages[0].Items.Select(x => x.Id).Intersect(pages[1].Items.Select(x => x.Id)).ShouldBeEmpty();
        pages.SelectMany(x => x.Items).Select(x => x.Id).ShouldBe(jobs.Select(x => x.Id).Reverse());
    }

    [TimedFact]
    public async Task GetJobsList_SameCreateTime_PagesEveryJobExactlyOnceOnBothSidesOfTheLimit()
    {
        // Batch children share one create time; equal finish times too, so only the id orders them.
        var jobs = Enumerable.Range(0, 12)
            .Select(_ => NewJob(State.Completed, Noon))
            .ToList();
        await SaveAsync([.. jobs]);
        await SaveLogsAsync(jobs.Select(x => TerminalLog(x.Id, nameof(State.Completed), Noon.AddHours(1))));

        foreach (var limit in (int[])[5, 12])
        {
            var pages = await ReadPagesAsync(State.Completed, pageSize: 5, pages: 3, finishedOrderLimit: limit);
            var again = await ReadPagesAsync(State.Completed, pageSize: 5, pages: 3, finishedOrderLimit: limit);

            var ids = pages.SelectMany(x => x.Items).Select(x => x.Id).ToList();
            ids.Count.ShouldBe(12, $"limit {limit}");
            ids.ShouldBe(jobs.Select(x => x.Id), ignoreOrder: true, $"limit {limit}");
            again.SelectMany(x => x.Items).Select(x => x.Id).ShouldBe(ids, $"limit {limit}: the same order on every read");
        }
    }

    [TimedFact]
    public async Task GetJobsList_PastTheLimitWithOneCreateTime_ReadsTheTiedJobsInIndexOrder()
    {
        // Arrange: a batch's children share one create time. Past the limit the list is ordered by create time, then id,
        // which the listing index (Kind, CurrentState, CreateTime, Id) holds in that order: PostgreSQL walks it and stops
        // after the page, instead of reading the whole tie and sorting it.
        await SaveAsync([.. Enumerable.Range(0, 12).Select(_ => NewJob(State.Completed, Noon)), NewJob(State.Completed, Noon.AddMinutes(-1))]);

        // Act
        PagedList<JobModel>? page = null;
        var recorder = await ObserveAsync(async ctx => page = await Queries(ctx, finishedOrderLimit: 5).GetJobsList(new BaseListRequest { Page = 1, PageSize = 5 }, State.Completed));

        // Assert: the order is create time, then id as the database orders ids, both descending, on every database.
        await using var ctx = _fixture.CreateContext();
        var expected = await ctx.Set<Job>()
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Completed)
            .OrderByDescending(x => x.CreateTime)
            .ThenByDescending(x => x.Id)
            .Select(x => x.Id)
            .Skip(5)
            .Take(5)
            .ToListAsync(Ct);
        page.ShouldNotBeNull();
        page.Items.ConvertAll(x => x.Id).ShouldBe(expected);

        var read = recorder.Statements.Single(x => x.Sql.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase));
        var (plan, provider) = await PlanAsync(read, withoutSequentialScan: true);
        if (provider == PlanProvider.PostgreSql)
        {
            plan.ShouldContain(ListingIndexName(), Case.Sensitive, read.Sql);
            Regex.IsMatch(plan, @"""Node Type"":\s*""(Incremental )?Sort""", RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1)).ShouldBeFalse(plan);
        }
    }

    [TimedFact]
    public async Task GetJobDetailById_SpawnerWithATrace_ListsOnlyTheJobsItSpawned()
    {
        // Arrange: two spawned jobs in the spawner's trace, and a job of the same trace it did not spawn.
        var traceId = Guid.NewGuid();
        var spawner = NewJob(State.Processing, Noon, traceId: traceId);
        var first = NewJob(State.Enqueued, Noon.AddSeconds(1), traceId: traceId, spawnedBy: spawner.Id);
        var second = NewJob(State.Completed, Noon.AddSeconds(2), traceId: traceId, spawnedBy: spawner.Id);
        await SaveAsync(spawner, first, second, NewJob(State.Enqueued, Noon, traceId: traceId));

        // Act
        var detail = await Queries(_fixture.CreateContext()).GetJobDetailById(spawner.Id);

        // Assert
        detail.ShouldNotBeNull();
        detail.SpawnedJobCount.ShouldBe(2);
        detail.SpawnedJobs.ConvertAll(x => x.Id).ShouldBe([first.Id, second.Id]);
    }

    [TimedFact]
    public async Task GetJobDetailById_SpawnerWithoutATrace_ListsTheJobsSpawnedUnderItsId()
    {
        // A worker runs a job without a TraceId under its Id as the trace, and its spawned jobs carry that.
        var spawner = NewJob(State.Processing, Noon);
        var spawned = NewJob(State.Enqueued, Noon.AddSeconds(1), traceId: spawner.Id, spawnedBy: spawner.Id);
        await SaveAsync(spawner, spawned);

        var detail = await Queries(_fixture.CreateContext()).GetJobDetailById(spawner.Id);

        detail.ShouldNotBeNull();
        detail.SpawnedJobCount.ShouldBe(1);
        detail.SpawnedJobs.ConvertAll(x => x.Id).ShouldBe([spawned.Id]);
    }

    private static JobQueryService<TestContext> Queries(TestContext ctx, int finishedOrderLimit = JobQueryService<TestContext>.FinishedOrderLimit)
        => new(ctx, TimeProvider.System, finishedOrderLimit);

    private static DashboardStatsService<TestContext> Stats(TestContext ctx, TimeProvider timeProvider) => new(ctx, timeProvider);

    private static Job NewJob(State state, DateTime createTime, JobKind kind = JobKind.Job, string type = "Acme.Send", Guid? traceId = null, Guid? spawnedBy = null)
    {
        return new Job
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            Type = type,
            CurrentState = state,
            CreateTime = createTime,
            ScheduleTime = createTime,
            Queue = "default",
            TraceId = traceId,
            SpawnedByJobId = spawnedBy,
        };
    }

    private static JobLog WorkerLog(Guid jobId, Guid? workerId, DateTime at)
    {
        return new JobLog
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            EventType = nameof(State.Processing),
            Timestamp = at,
            Level = "Information",
            WorkerId = workerId,
        };
    }

    private string ListingIndexName()
    {
        using var ctx = _fixture.CreateContext();

        return ctx.Model.FindEntityType(typeof(Job))!
            .GetIndexes()
            .Single(x => x.Properties.Select(y => y.Name).SequenceEqual([nameof(Job.Kind), nameof(Job.CurrentState), nameof(Job.CreateTime), nameof(Job.Id)]))
            .GetDatabaseName()!;
    }

    private string WorkerLogIndexName()
    {
        using var ctx = _fixture.CreateContext();

        return ctx.Model.FindEntityType(typeof(JobLog))!
            .GetIndexes()
            .Single(x => x.Properties.Select(y => y.Name).SequenceEqual([nameof(JobLog.WorkerId), nameof(JobLog.Timestamp)]))
            .GetDatabaseName()!;
    }

    private static JobLog TerminalLog(Guid jobId, string eventType, DateTime at)
    {
        return new JobLog
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            EventType = eventType,
            Timestamp = at,
            Level = "Information",
        };
    }

    private async Task<List<PagedList<JobModel>>> ReadPagesAsync(State state, int pageSize, int pages, int finishedOrderLimit)
    {
        var read = new List<PagedList<JobModel>>();
        for (var page = 0; page < pages; page++)
        {
            read.Add(await Queries(_fixture.CreateContext(), finishedOrderLimit).GetJobsList(new BaseListRequest { Page = page, PageSize = pageSize }, state));
        }

        return read;
    }

    private static bool Matches(string sql, string pattern) => Regex.IsMatch(sql, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool MentionsJobLog(string sql) => Matches(sql, @"job_?log");

    private string Column(string property)
    {
        using var ctx = _fixture.CreateContext();

        return Regex.Escape(ctx.Model.FindEntityType(typeof(Job))!.FindProperty(property)!.GetColumnName());
    }

    private bool Mentions(string sql, string property) => Matches(sql, Column(property) + @"\b");

    private bool ComparesToLiteral(string sql, string property, int value)
        => Matches(sql, Column(property) + @"[""\]`]?\s*=\s*" + value + @"\b");

    private bool ComparesToParameter(string sql, string property)
        => Matches(sql, Column(property) + @"[""\]`]?\s*=\s*[@$:]");

    private async Task SaveAsync(params Job[] jobs)
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(jobs);
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task SaveLogsAsync(IEnumerable<JobLog> logs)
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Set<JobLog>().AddRange(logs);
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task<Guid> SeedWorkerAsync(State currentJobState)
    {
        var server = new Server { Id = Guid.NewGuid(), ServerName = "node-a", StartedTime = Noon, LastHeartbeatTime = Noon };
        var group = new WorkerGroup { Id = Guid.NewGuid(), ServerId = server.Id, Queues = "default", PollingIntervalMs = 1000 };
        var worker = new Warp.Core.Data.Entities.Worker { Id = Guid.NewGuid(), ServerId = server.Id, WorkerGroupId = group.Id, StartedTime = Noon, LastHeartbeatTime = Noon };
        var job = NewJob(currentJobState, Noon);
        job.CurrentWorkerId = worker.Id;

        await using var ctx = _fixture.CreateContext();
        ctx.Set<Server>().Add(server);
        ctx.Set<WorkerGroup>().Add(group);
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(worker);
        ctx.Set<Job>().Add(job);
        await ctx.SaveChangesAsync(Ct);

        return worker.Id;
    }

    // How many operators of the statement's plan read job_log.
    private async Task<int> JobLogAccessesInPlanAsync(Statement statement)
    {
        var (plan, provider) = await PlanAsync(statement);
        var table = Regex.Escape(JobLogTable());
        var pattern = provider switch
        {
            // One <Object Table="[JobLog]"> per operator that reads the table (an index seek or scan, a lookup).
            PlanProvider.SqlServer => @"<Object [^>]*Table=""\[" + table + @"\]""",
            PlanProvider.PostgreSql => @"""Relation Name"":\s*""" + table + @"""",

            // "SEARCH j0 USING INDEX IX_JobLog_JobId_EventType_Timestamp (...)": the table or one of its indexes.
            _ => @"^(SCAN|SEARCH) .*" + table,
        };

        return Regex.Count(plan, pattern, RegexOptions.Multiline, TimeSpan.FromSeconds(1));
    }

    // The statement's plan with its own parameters: SQL Server's actual plan (STATISTICS XML, so the statement runs),
    // PostgreSQL's EXPLAIN (FORMAT JSON), SQLite's EXPLAIN QUERY PLAN (one detail per line). On PostgreSQL a sequential
    // scan can be priced out (enable_seqscan off), so a test's few rows show whether an index CAN serve the read.
    private async Task<(string Plan, PlanProvider Provider)> PlanAsync(Statement statement, bool withoutSequentialScan = false)
    {
        await using var ctx = _fixture.CreateContext();
        var connection = ctx.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(Ct);
        }

        if (ctx.Database.IsSqlServer())
        {
            await ExecuteAsync(connection, "SET STATISTICS XML ON");

            // The rows come first, then the plan as a result set of its own.
            var xml = new System.Text.StringBuilder();
            await using (var command = CommandFor(connection, statement, statement.Sql))
            await using (var plans = await command.ExecuteReaderAsync(Ct))
            {
                do
                {
                    var isPlan = plans.FieldCount == 1 && plans.GetName(0).Contains("Showplan", StringComparison.Ordinal);
                    while (isPlan && await plans.ReadAsync(Ct))
                    {
                        xml.Append(plans.GetString(0));
                    }
                }
                while (await plans.NextResultAsync(Ct));
            }

            await ExecuteAsync(connection, "SET STATISTICS XML OFF");

            return (xml.ToString(), PlanProvider.SqlServer);
        }

        if (ctx.Database.IsNpgsql())
        {
            await ExecuteAsync(connection, withoutSequentialScan ? "SET enable_seqscan = off" : "RESET enable_seqscan");
            var json = (string)(await ExecuteScalarAsync(connection, statement, "EXPLAIN (FORMAT JSON) " + statement.Sql))!;
            await ExecuteAsync(connection, "RESET enable_seqscan");

            return (json, PlanProvider.PostgreSql);
        }

        await using var explain = CommandFor(connection, statement, "EXPLAIN QUERY PLAN " + statement.Sql);
        await using var reader = await explain.ExecuteReaderAsync(Ct);
        var details = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            details.Add(reader.GetString(reader.GetOrdinal("detail")));
        }

        return (string.Join('\n', details), PlanProvider.Sqlite);
    }

    private string JobLogTable()
    {
        using var ctx = _fixture.CreateContext();

        return ctx.Model.FindEntityType(typeof(JobLog))!.GetTableName()!;
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ExecuteScalarAsync(DbConnection connection, Statement statement, string sql)
    {
        await using var command = CommandFor(connection, statement, sql);

        return await command.ExecuteScalarAsync(Ct);
    }

    private static DbCommand CommandFor(DbConnection connection, Statement statement, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var captured in statement.Captured)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = captured.Name;
            parameter.Value = captured.Value ?? DBNull.Value;
            parameter.DbType = captured.DbType;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private async Task<CommandRecorder> ObserveAsync(Func<TestContext, Task> act)
    {
        var recorder = new CommandRecorder();
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(recorder).Options);

        await act(ctx);

        return recorder;
    }

    private enum PlanProvider
    {
        SqlServer = 1,
        PostgreSql = 2,
        Sqlite = 3,
    }

    private sealed record Statement(string Sql, List<object?> Parameters, List<CapturedParameter> Captured);

    private sealed record CapturedParameter(string Name, object? Value, System.Data.DbType DbType);

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        private readonly List<Statement> _statements = [];

        public List<Statement> Statements
        {
            get
            {
                lock (_statements)
                {
                    return [.. _statements];
                }
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);

            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            var parameters = command.Parameters
                .Cast<DbParameter>()
                .Select(x => x.Value)
                .ToList();

            var captured = command.Parameters
                .Cast<DbParameter>()
                .Select(x => new CapturedParameter(x.ParameterName, x.Value, x.DbType))
                .ToList();

            lock (_statements)
            {
                _statements.Add(new Statement(command.CommandText, parameters, captured));
            }
        }
    }
}
