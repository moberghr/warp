using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.RateLimit;
using Warp.Tests.Fixtures;

namespace Warp.Tests.TestData.Handlers;

// Endings other than Completed whose finalizing write is retried (TransientFinalizingWriteTests): each puts its own
// schedule time and policy stamp on the job.

// Fails for good: no retry.
public class FailsWithoutRetryRequest : IJob;

[Retry(0)]
public class FailsWithoutRetryCommand : IJobHandler<FailsWithoutRetryRequest>
{
    public Task HandleAsync(FailsWithoutRetryRequest message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Always fails");
}

// Fails and is rescheduled by Retry 100 s out (no jitter in the test server's options).
public class RetriedLaterRequest : IJob;

[Retry(3, Delays = [100, 200, 300])]
public class RetriedLaterCommand : IJobHandler<RetriedLaterRequest>
{
    public Task HandleAsync(RetriedLaterRequest message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Fails, retried later");
}

// One start an hour, paced: the second job is refused and rescheduled about an hour out, never seconds away as a
// fixed window's next start can be.
[RateLimit("finalizing-retry-wait", count: 1, perSeconds: 3600, Mode = RateLimitMode.Wait, Style = RateLimitStyle.TokenBucket)]
public class HourlyWaitRequest : IJob;

public class HourlyWaitCommand : IJobHandler<HourlyWaitRequest>
{
    public Task HandleAsync(HourlyWaitRequest message, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

// Reschedules itself an hour out, and its job is marked for deletion while it runs (written by the handler, after the
// claim): its Scheduled ending is refused and the delete turns it into Deleted (rule 8.5).
public class DeletedWhileItRunsRequest : IJob;

public class DeletedWhileItRunsCommand(IJobContext jobContext, TestContext context) : IJobHandler<DeletedWhileItRunsRequest>
{
    public async Task HandleAsync(DeletedWhileItRunsRequest message, CancellationToken cancellationToken)
    {
        var jobId = jobContext.JobId;
        await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.CancellationMode, CancellationMode.Graceful), cancellationToken);

        jobContext.Outcome = new JobOutcome
        {
            State = State.Scheduled,
            ScheduleTime = DateTime.UtcNow.AddHours(1),
            LogMessage = "Rescheduled by the test",
        };
    }
}
