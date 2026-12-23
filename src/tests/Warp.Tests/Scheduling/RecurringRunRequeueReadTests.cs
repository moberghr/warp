using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Scheduling;

// A requeue asks of every job whether it is a run of a recurring job (rule 8.9), through the job's Created log row, which
// names the definition also once the cleanup trimmed the run's history row. For a job that is no run that is the only
// read, and it must go through the job log's (JobId, EventType, Timestamp) index, never a scan of the log table, the
// largest table there is.
[GenerateDatabaseTests]
public abstract class RecurringRunRequeueReadTestsBase : IAsyncLifetime
{
    private const int Jobs = 2_000;

    private const int Requeued = 500;

    private static readonly DateTime Noon = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected RecurringRunRequeueReadTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact(30_000)]
    public async Task BulkRequeueJobs_JobsThatAreNoRuns_ReadOnlyTheirCreatedRowsThroughTheJobLogIndex()
    {
        var ids = await SeedFailedJobsAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(Noon));

        var recorder = await QueryPlans.ObserveAsync(_fixture, ctx => TestTasks.CreateJobCommandService(ctx, clock).BulkRequeueJobs([.. ids.Take(Requeued)]));

        var logReads = recorder.Statements
            .Where(x => x.Sql.Contains("recurring job ", StringComparison.Ordinal))
            .ToList();
        logReads.Count.ShouldBe(1, "one read of the Created rows for the chunk");
        recorder.Statements.ShouldNotContain(x => ReadsTheHistory(x.Sql), "no history read when no job is a run");
        var (plan, provider) = await QueryPlans.PlanAsync(_fixture, logReads[0], withoutSequentialScan: true);
        switch (provider)
        {
            case PlanProvider.PostgreSql:
                plan.ShouldNotContain("Seq Scan");
                plan.ShouldContain("job_log_job_id_event_type_timestamp", Case.Insensitive);
                break;
            case PlanProvider.SqlServer:
                plan.ShouldNotContain("PhysicalOp=\"Clustered Index Scan\"");
                plan.ShouldNotContain("PhysicalOp=\"Index Scan\"");
                plan.ShouldContain("PhysicalOp=\"Index Seek\"");
                break;
            default:
                plan.ShouldNotContain("SCAN job_log", Case.Insensitive);
                plan.ShouldContain("USING INDEX", Case.Insensitive);
                break;
        }
    }

    private static bool ReadsTheHistory(string sql) =>
        sql.Contains("recurring_job_log", StringComparison.OrdinalIgnoreCase) || sql.Contains("RecurringJobLog", StringComparison.Ordinal);

    // Failed jobs as a publisher leaves them: each with its Created row and a few more rows of its own.
    private async Task<List<Guid>> SeedFailedJobsAsync()
    {
        await using var ctx = _fixture.CreateContext();
        var jobs = Enumerable.Range(0, Jobs)
            .Select(_ =>
                new Job
                {
                    Id = Guid.NewGuid(),
                    Kind = JobKind.Job,
                    CurrentState = State.Failed,
                    Type = typeof(UnitRequest).AssemblyQualifiedName,
                    Message = "{}",
                    CreateTime = Noon.AddHours(-1),
                    ScheduleTime = Noon.AddHours(-1),
                    Queue = "default",
                })
            .ToList();
        ctx.Set<Job>().AddRange(jobs);
        ctx.Set<JobLog>().AddRange(jobs.SelectMany(x => new[]
        {
            Log(x.Id, JobLogEventTypes.Created, "Job created in queue \"default\""),
            Log(x.Id, JobLogEventTypes.Processing, $"Job {x.Id} started"),
            Log(x.Id, JobLogEventTypes.Failed, $"Job {x.Id} failed"),
        }));
        await ctx.SaveChangesAsync(Ct);

        return [.. jobs.Select(x => x.Id).Order()];
    }

    private static JobLog Log(Guid jobId, string eventType, string message) =>
        new()
        {
            JobId = jobId,
            EventType = eventType,
            Timestamp = Noon.AddHours(-1),
            Level = "Information",
            Message = message,
        };
}
