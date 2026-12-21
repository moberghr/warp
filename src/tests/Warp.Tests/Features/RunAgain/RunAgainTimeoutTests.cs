using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.RunAgain;
using Warp.Core.Timeout;

namespace Warp.Tests.Features.RunAgain;

// A polling handler never looks at its token, so a Total deadline must stop it running again on its own: the
// timeout takes the run-again back once the deadline has passed, whichever way the two behaviours are registered.
[Trait("Category", "NoDb")]
public class RunAgainTimeoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_BeforeTheTotalDeadline_StillRunsAgain(bool runAgainInside)
    {
        var (ctx, time) = Arrange(Now.UtcDateTime.AddMinutes(5), TimeoutMode.Delete);

        await RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.Zero);

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RunAgain);
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.RunAgainCount().ShouldBe(1);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_PastTheTotalDeadlineInDeleteMode_EndsDeletedAsTimedOut(bool runAgainInside)
    {
        var (ctx, time) = Arrange(Now.UtcDateTime.AddSeconds(-1), TimeoutMode.Delete);

        await RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.Zero);

        ctx.Outcome!.State.ShouldBe(State.Deleted);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.Timeout);
        ctx.RunAgainCount().ShouldBe(0);
        ctx.RunAgainDelay.ShouldBeNull();
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_PastTheTotalDeadlineInFailMode_ThrowsTheTimeoutForRetry(bool runAgainInside)
    {
        var (ctx, time) = Arrange(Now.UtcDateTime.AddSeconds(-1), TimeoutMode.Fail);

        await Should.ThrowAsync<TimeoutException>(RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.Zero));

        ctx.Outcome.ShouldBeNull();
        ctx.RunAgainCount().ShouldBe(0);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_TheDeadlinePassesWhileTheHandlerRuns_EndsAsTimedOut(bool runAgainInside)
    {
        var (ctx, time) = Arrange(Now.UtcDateTime.AddSeconds(10), TimeoutMode.Delete);

        await RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.FromSeconds(20));

        ctx.Outcome!.State.ShouldBe(State.Deleted);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.Timeout);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_AtTheLimitPastATotalDeleteDeadline_EndsDeletedNotAsALimitFailure(bool runAgainInside)
    {
        var (ctx, time) = Arrange(Now.UtcDateTime.AddSeconds(-1), TimeoutMode.Delete);
        ctx.GetMetadata<IRunAgainMetadata>().RunAgainCount = 20;

        await RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.Zero);

        ctx.Outcome!.State.ShouldBe(State.Deleted);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.Timeout);
        ctx.RunAgainCount().ShouldBe(20);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_AtTheLimitPastATotalFailDeadline_ThrowsTheTimeout(bool runAgainInside)
    {
        var (ctx, time) = Arrange(Now.UtcDateTime.AddSeconds(-1), TimeoutMode.Fail);
        ctx.GetMetadata<IRunAgainMetadata>().RunAgainCount = 20;

        await Should.ThrowAsync<TimeoutException>(RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.Zero));

        ctx.Outcome.ShouldBeNull();
        ctx.RunAgainCount().ShouldBe(20);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_PerAttemptBudgetSpentButIgnored_StillRunsAgain(bool runAgainInside)
    {
        // PerAttempt is unchanged: each run has its own budget, and a run that returned is not stopped by it.
        var time = new FakeTimeProvider(Now);
        var ctx = new JobContext { JobId = Guid.NewGuid() };
        var meta = ctx.GetMetadata<ITimeoutMetadata>();
        meta.TimeoutSeconds = 5;
        meta.TimeoutScope = TimeoutScope.PerAttempt;
        meta.TimeoutMode = TimeoutMode.Delete;

        await RunAsync(ctx, time, runAgainInside, ignoreTheTokenFor: TimeSpan.FromSeconds(20));

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RunAgain);
    }

    private static (JobContext Context, FakeTimeProvider Time) Arrange(DateTime deadlineUtc, TimeoutMode mode)
    {
        var ctx = new JobContext { JobId = Guid.NewGuid() };
        var meta = ctx.GetMetadata<ITimeoutMetadata>();
        meta.TimeoutSeconds = 30;
        meta.TimeoutScope = TimeoutScope.Total;
        meta.TimeoutMode = mode;
        meta.TimeoutDeadlineUtc = deadlineUtc;

        return (ctx, new FakeTimeProvider(Now));
    }

    // The handler ignores its token: it lets the clock run for the given time, asks to run again and returns.
    private static Task<Unit> RunAsync(JobContext ctx, FakeTimeProvider time, bool runAgainInside, TimeSpan ignoreTheTokenFor)
    {
        var timeout = new TimeoutPipelineBehavior<TimedPollJob, Unit>(ctx, time, Options.Create(new TimeoutOptions()), NullLogger<TimeoutPipelineBehavior<TimedPollJob, Unit>>.Instance);
        var runAgain = new RunAgainPipelineBehavior<TimedPollJob, Unit>(ctx, new RunAgainSettings(20), time, NullLogger.Instance);

        RequestHandlerDelegate<TimedPollJob, Unit> handler = (_, _) =>
        {
            time.Advance(ignoreTheTokenFor);
            ctx.RunAgainIn(TimeSpan.FromMinutes(1));

            return Task.FromResult(Unit.Value);
        };

        return runAgainInside
            ? timeout.HandleAsync(new TimedPollJob(), (r, ct) => runAgain.HandleAsync(r, handler, ct), CancellationToken.None)
            : runAgain.HandleAsync(new TimedPollJob(), (r, ct) => timeout.HandleAsync(r, handler, ct), CancellationToken.None);
    }

    public sealed class TimedPollJob : IJob;
}
