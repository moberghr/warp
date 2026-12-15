using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Retry;
using Warp.Core.Timeout;

namespace Warp.Tests.Features.Retry;

/// <summary>
/// "Was this attempt cancelled?" is answered by the job's token, not by the type of the exception (#477).
/// Once the token is cancelled, whatever the handler throws is part of the cancellation and no retry is
/// spent; while it is not, an <see cref="OperationCanceledException"/> or a timeout is an ordinary failure
/// and is retried.
/// </summary>
[Trait("Category", "NoDb")]
public class RetryCancelledAttemptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [TimedFact]
    public async Task HandleAsync_JobCancelledAndHandlerWrapsTheCancellation_RethrowsWithoutSpendingARetry()
    {
        var ctx = NewContext();
        var behavior = BuildRetry(ctx, new FakeTimeProvider(Now));
        using var jobCts = new CancellationTokenSource();
        var thrown = new InvalidOperationException("wrapped", new TaskCanceledException());

        var caught = await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(
                new CancelledJob(),
                async (_, _) =>
                {
                    await jobCts.CancelAsync();
                    throw thrown;
                },
                jobCts.Token));

        caught.ShouldBeSameAs(thrown);
        ctx.Outcome.ShouldBeNull();
        RetriedTimes(ctx).ShouldBe(0);
    }

    [TimedFact]
    public async Task HandleAsync_JobCancelledAndHandlerThrowsOperationCanceled_RethrowsWithoutSpendingARetry()
    {
        var ctx = NewContext();
        var behavior = BuildRetry(ctx, new FakeTimeProvider(Now));
        using var jobCts = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(
            behavior.HandleAsync(
                new CancelledJob(),
                async (_, ct) =>
                {
                    await jobCts.CancelAsync();
                    ct.ThrowIfCancellationRequested();

                    return Unit.Value;
                },
                jobCts.Token));

        ctx.Outcome.ShouldBeNull();
        RetriedTimes(ctx).ShouldBe(0);
    }

    // Nobody cancelled the job: the handler gave up on its own (an inner timeout, a cancelled HTTP call).
    [TimedFact]
    public async Task HandleAsync_HandlerThrowsOperationCanceledButTheJobWasNotCancelled_IsRetried()
    {
        var ctx = NewContext();
        var behavior = BuildRetry(ctx, new FakeTimeProvider(Now));

        await Should.ThrowAsync<OperationCanceledException>(
            behavior.HandleAsync(
                new CancelledJob(),
                (_, _) => throw new OperationCanceledException("The handler gave up on its own"),
                CancellationToken.None));

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        RetriedTimes(ctx).ShouldBe(1);
    }

    // Rules 2.12 and 8.7: a Fail-mode timeout cancels a token of its own inside the retry behaviour, never
    // the job's, so the attempt is a failure that spends a retry and is not taken for a cancellation. Both
    // handler shapes: one that lets the OperationCanceledException out, one that wraps it.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_TheAttemptTimesOutInFailMode_IsRetriedNotTakenForACancellation(bool handlerWrapsTheCancellation)
    {
        var time = new FakeTimeProvider(Now);
        var ctx = NewContext();
        ctx.Metadata["TimeoutSeconds"] = 2L;
        ctx.Metadata["TimeoutMode"] = (int)TimeoutMode.Fail;
        var retry = BuildRetry(ctx, time);
        var timeout = new TimeoutPipelineBehavior<CancelledJob, Unit>(
            ctx,
            time,
            Options.Create(new TimeoutOptions()),
            NullLogger<TimeoutPipelineBehavior<CancelledJob, Unit>>.Instance);
        using var jobCts = new CancellationTokenSource();
        var handlerStarted = new TaskCompletionSource();

        var attempt = retry.HandleAsync(
            new CancelledJob(),
            (request, retryToken) => timeout.HandleAsync(
                request,
                async (_, handlerToken) =>
                {
                    handlerStarted.SetResult();

                    try
                    {
                        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, handlerToken);
                    }
                    catch (OperationCanceledException) when (handlerWrapsTheCancellation)
                    {
                        throw new InvalidOperationException("wrapped", new TaskCanceledException());
                    }

                    return Unit.Value;
                },
                retryToken),
            jobCts.Token);

        await handlerStarted.Task;
        time.Advance(TimeSpan.FromSeconds(3));

        await Should.ThrowAsync<TimeoutException>(attempt);
        jobCts.IsCancellationRequested.ShouldBeFalse();
        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        RetriedTimes(ctx).ShouldBe(1);
    }

    private static JobContext NewContext() => new() { JobId = Guid.NewGuid() };

    private static int RetriedTimes(JobContext ctx) => ctx.GetMetadata<IRetryMetadata>().RetriedTimes;

    private static RetryPipelineBehavior<CancelledJob, Unit> BuildRetry(JobContext ctx, FakeTimeProvider time)
    {
        var options = Options.Create(new RetryOptions
        {
            MaxRetries = 3,
            Delays = [30],
            JitterFactor = 0,
        });

        return new RetryPipelineBehavior<CancelledJob, Unit>(ctx, options, time);
    }

    private sealed class CancelledJob : IJob;
}
