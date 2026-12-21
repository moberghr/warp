using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Warp.Core.Data.Queries;
using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Tests.Features.Cancellation;

// The two public interfaces that gained a member for Cancel (#477) gave it a default implementation, so an
// implementation written before the member existed still compiles. These pin what such an implementation does.
[Trait("Category", "NoDb")]
public class CancelJobDefaultMemberTests
{
    [TimedFact]
    public void CancelJob_ImplementationWithoutOverride_ThrowsNotSupported()
    {
        var service = new Mock<IJobCommandService> { CallBase = true };

        Should.Throw<NotSupportedException>(() => service.Object.CancelJob(Guid.NewGuid()));
    }

    // A provider written before the member existed reports the ids only, so every request reads as a delete:
    // a cancel still stops the handler, and the job ends Deleted instead of Failed.
    [TimedFact]
    public async Task RenewRunningJobsWithModeAsync_ProviderWithoutOverride_ReportsEveryCancellationAsGraceful()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        IReadOnlyList<JobRunOwner> runs = [new(jobId, Guid.NewGuid(), null, null)];
        var queries = new Mock<IWarpSqlQueries<TestContext>> { CallBase = true };
        queries
            .Setup(x => x.RenewRunningJobsAsync(It.IsAny<DbContext>(), runs, now, ct))
            .ReturnsAsync([jobId]);

        var cancelled = await queries.Object.RenewRunningJobsWithModeAsync(null!, runs, now, ct);

        cancelled.ShouldBe([new RunningJobCancellation(jobId, CancellationMode.Graceful)]);
    }

    // #576: a provider without the reporting member cannot tell which rows it left alone, so it reports none and
    // the monitor stops no handler for a takeover; the cancellations still come through.
    [TimedFact]
    public async Task RenewRunningJobsAndReportAsync_ProviderWithoutOverride_ReportsTheCancellationsAndNothingAsNotRenewed()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var jobId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        IReadOnlyList<JobRunOwner> runs = [new(jobId, Guid.NewGuid(), null, null), new(Guid.NewGuid(), Guid.NewGuid(), null, null)];
        var queries = new Mock<IWarpSqlQueries<TestContext>> { CallBase = true };
        queries
            .Setup(x => x.RenewRunningJobsWithModeAsync(It.IsAny<DbContext>(), runs, now, ct))
            .ReturnsAsync([new RunningJobCancellation(jobId, CancellationMode.GracefulFail)]);

        var renewal = await queries.Object.RenewRunningJobsAndReportAsync(null!, runs, now, ct);

        renewal.Cancellations.ShouldBe([new RunningJobCancellation(jobId, CancellationMode.GracefulFail)]);
        renewal.NotRenewed.ShouldBeNull();
    }
}
