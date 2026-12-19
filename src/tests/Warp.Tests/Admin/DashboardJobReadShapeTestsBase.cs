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
// literal, the finished lists order only a bounded window by finish time, the spawned-jobs read is narrowed to the
// spawner's trace, the worker's current job is read by kind and state, and the status counts are one grouped count.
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
    public async Task GetJobsList_FinishedStatePage_OrdersAWindowOfPageEndPlusTheMargin()
    {
        var recorder = await ObserveAsync(ctx => Queries(ctx).GetJobsList(new BaseListRequest { Page = 2, PageSize = 20 }, State.Completed));

        // The count reads no job_log; the page orders only the newest skip + take + margin jobs by finish time.
        var page = recorder.Statements.Single(x => MentionsJobLog(x.Sql));
        page.Parameters.ShouldContain(60 + JobQueryService<TestContext>.FinishedOrderMargin);
        recorder.Statements.Count.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetFailedJobsByType_Page_OrdersAWindowOfPageEndPlusTheMargin()
    {
        var recorder = await ObserveAsync(ctx => Queries(ctx).GetFailedJobsByType(new BaseListRequest { Page = 0, PageSize = 20 }, "Acme.Send"));

        var page = recorder.Statements.Single(x => MentionsJobLog(x.Sql));
        page.Parameters.ShouldContain(20 + JobQueryService<TestContext>.FinishedOrderMargin);
        recorder.Statements.Count.ShouldBe(2);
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
        // and create order differ (by far less than the margin), no two at the same time, plus jobs of other states.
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

    [TimedFact(30_000)]
    public async Task GetJobsList_JobsOvertakenByTheMarginAndByMore_OnlyTheFirstSortsByItsFinishTime()
    {
        // Arrange: margin + 21 completed jobs, finishing in create order, except the two oldest, which finish last.
        // The page's window is the newest margin + 20. The second oldest is overtaken by margin + 19 jobs and is the
        // window's oldest; the oldest is overtaken by margin + 20 and is outside it (the documented limit).
        var count = JobQueryService<TestContext>.FinishedOrderMargin + 21;
        var jobs = Enumerable.Range(0, count)
            .Select(i => NewJob(State.Completed, Noon.AddSeconds(i)))
            .ToList();
        var oldest = jobs[0];
        var secondOldest = jobs[1];
        await SaveAsync([.. jobs]);
        await SaveLogsAsync(jobs.Select(x =>
            TerminalLog(
                x.Id,
                nameof(State.Completed),
                FinishTime(x))));

        DateTime FinishTime(Job job)
        {
            if (ReferenceEquals(job, oldest))
            {
                return Noon.AddDays(2);
            }

            return ReferenceEquals(job, secondOldest) ? Noon.AddDays(1) : job.CreateTime.AddSeconds(1);
        }

        // Act
        var page = await Queries(_fixture.CreateContext()).GetJobsList(new BaseListRequest { Page = 0, PageSize = 20 }, State.Completed);

        // Assert
        page.TotalCount.ShouldBe(count);
        page.Items[0].Id.ShouldBe(secondOldest.Id);
        page.Items.ShouldNotContain(x => x.Id == oldest.Id);
        page.Items.Skip(1).Select(x => x.Id).ShouldBe([.. jobs.TakeLast(19).Reverse().Select(x => x.Id)]);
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

    private static JobQueryService<TestContext> Queries(TestContext ctx) => new(ctx, TimeProvider.System);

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

    private async Task<CommandRecorder> ObserveAsync(Func<TestContext, Task> act)
    {
        var recorder = new CommandRecorder();
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var ctx = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(recorder).Options);

        await act(ctx);

        return recorder;
    }

    private sealed record Statement(string Sql, List<object?> Parameters);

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

            lock (_statements)
            {
                _statements.Add(new Statement(command.CommandText, parameters));
            }
        }
    }
}
