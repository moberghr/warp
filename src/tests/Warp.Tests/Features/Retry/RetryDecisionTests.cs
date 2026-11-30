using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Retry;

namespace Warp.Tests.Features.Retry;

/// <summary>
/// The exception-aware retry decision (<see cref="RetryOptions.Decide"/>), driven through the behaviour
/// directly: outcome shape, budget accounting and the guarantees around a misbehaving callback.
/// </summary>
[Trait("Category", "NoDb")]
public class RetryDecisionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [TimedFact]
    public async Task HandleAsync_NoDecideCallback_RetriesOnNormalSchedule()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: null, delays: [30]);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.UtcDateTime.AddSeconds(30));
        RetriedTimes(ctx).ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionRetry_SameAsNoCallback()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => RetryDecision.Retry, delays: [30]);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.UtcDateTime.AddSeconds(30));
        ctx.Outcome.ClearHandlerType.ShouldBeTrue();
        RetriedTimes(ctx).ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionFail_FailsNowAsNonRetryableWithoutSpendingARetry()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => RetryDecision.Fail, maxRetries: 5);

        await ThrowThrough(behavior, new DecisionJob(), new FormatException("invalid"));

        ctx.Outcome!.State.ShouldBe(State.Failed);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.NonRetryable);
        ctx.Outcome.ScheduleTime.ShouldBeNull();
        RetriedTimes(ctx).ShouldBe(0);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionFail_RethrowsTheHandlerException()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => RetryDecision.Fail);
        var thrown = new FormatException("invalid");

        var caught = await Should.ThrowAsync<FormatException>(
            behavior.HandleAsync(new DecisionJob(), (_, _) => throw thrown, CancellationToken.None));

        caught.ShouldBeSameAs(thrown);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionFail_KeepsAHandlerSetOutcome()
    {
        // Terminal either way, so the code closer to the work keeps its decision (same rule as exhaustion).
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => RetryDecision.Fail);
        var handlerOutcome = new JobOutcome { State = State.Deleted };

        await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(
                new DecisionJob(),
                (_, _) =>
                {
                    ctx.Outcome = handlerOutcome;
                    throw new InvalidOperationException("boom");
                },
                CancellationToken.None));

        ctx.Outcome.ShouldBeSameAs(handlerOutcome);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionRetryAfter_ReschedulesAtExactDelayIgnoringJitter()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(
            ctx,
            decide: _ => RetryDecision.RetryAfter(TimeSpan.FromMinutes(2)),
            delays: [15],
            jitterFactor: 1.0);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("429"));

        ctx.Outcome!.State.ShouldBe(State.Scheduled);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.Retry);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.UtcDateTime.AddMinutes(2));
        RetriedTimes(ctx).ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionRetryAfterZero_EnqueuesImmediately()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => RetryDecision.RetryAfter(TimeSpan.Zero), delays: [300]);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        ctx.Outcome!.State.ShouldBe(State.Enqueued);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.UtcDateTime);
    }

    [TimedFact]
    public async Task HandleAsync_DecisionRetryAfterHuge_CapsScheduleTimeInsteadOfThrowing()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => RetryDecision.RetryAfter(TimeSpan.MaxValue));

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        ctx.Outcome!.ScheduleTime.ShouldBe(DateTime.MaxValue);
        ctx.Outcome.State.ShouldBe(State.Scheduled);
    }

    [TimedFact]
    public async Task HandleAsync_MessageWithRetryAfter_KeepsHandlerType()
    {
        // §8.14: a routed message child keeps HandlerType on every requeue, including a decided one.
        var ctx = NewContext();
        var behavior = Build<DecisionMessage>(ctx, decide: _ => RetryDecision.RetryAfter(TimeSpan.FromSeconds(5)));

        await ThrowThrough(behavior, new DecisionMessage(), new InvalidOperationException("boom"));

        ctx.Outcome!.ClearHandlerType.ShouldBeFalse();
    }

    [TimedFact]
    public async Task HandleAsync_Decide_ReceivesAttemptBudgetTypesAndException()
    {
        var ctx = NewContext();
        ctx.HandlerType = typeof(DecisionJobHandler);
        ctx.GetMetadata<IRetryMetadata>().RetriedTimes = 2;
        RetryDecisionContext? seen = null;
        var behavior = Build<DecisionJob>(
            ctx,
            decide: x =>
            {
                seen = x;

                return RetryDecision.Retry;
            },
            maxRetries: 4);
        var thrown = new InvalidOperationException("boom");

        await ThrowThrough(behavior, new DecisionJob(), thrown);

        seen.ShouldNotBeNull();
        seen.Exception.ShouldBeSameAs(thrown);
        seen.Attempt.ShouldBe(3);
        seen.MaxRetries.ShouldBe(4);
        seen.RequestType.ShouldBe(typeof(DecisionJob));
        seen.HandlerType.ShouldBe(typeof(DecisionJobHandler));
        seen.JobId.ShouldBe(ctx.JobId);
    }

    [TimedFact]
    public async Task HandleAsync_BudgetSpent_DoesNotCallDecideAndStampsExhausted()
    {
        var ctx = NewContext();
        ctx.GetMetadata<IRetryMetadata>().RetriedTimes = 2;
        var calls = 0;
        var behavior = Build<DecisionJob>(
            ctx,
            decide: _ =>
            {
                calls++;

                return RetryDecision.Fail;
            },
            maxRetries: 2);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        calls.ShouldBe(0);
        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RetryExhausted);
    }

    [TimedFact]
    public async Task HandleAsync_ZeroBudget_DoesNotCallDecideAndLeavesNoOutcome()
    {
        var ctx = NewContext();
        var calls = 0;
        var behavior = Build<DecisionJob>(
            ctx,
            decide: _ =>
            {
                calls++;

                return RetryDecision.Fail;
            },
            maxRetries: 0);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        calls.ShouldBe(0);
        ctx.Outcome.ShouldBeNull();
    }

    [TimedFact]
    public async Task HandleAsync_CancelledAttempt_DoesNotCallDecide()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var ctx = NewContext();
        var calls = 0;
        var behavior = Build<DecisionJob>(
            ctx,
            decide: _ =>
            {
                calls++;

                return RetryDecision.Fail;
            });

        await Should.ThrowAsync<OperationCanceledException>(
            behavior.HandleAsync(new DecisionJob(), (_, ct) => throw new OperationCanceledException(ct), cts.Token));

        calls.ShouldBe(0);
        ctx.Outcome.ShouldBeNull();
    }

    [TimedFact]
    public async Task HandleAsync_InMemorySend_DoesNotCallDecide()
    {
        var ctx = new JobContext();
        var calls = 0;
        var behavior = Build<DecisionJob>(
            ctx,
            decide: _ =>
            {
                calls++;

                return RetryDecision.Fail;
            });

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        calls.ShouldBe(0);
        ctx.Outcome.ShouldBeNull();
    }

    [TimedFact]
    public async Task HandleAsync_DecideThrows_RetriesNormallyAndLogsWarning()
    {
        var ctx = NewContext();
        var logger = new CapturingLogger<RetryPipelineBehavior<DecisionJob, Unit>>();
        var behavior = Build<DecisionJob>(
            ctx,
            decide: _ => throw new NotSupportedException("bad callback"),
            delays: [30],
            logger: logger);
        var thrown = new InvalidOperationException("boom");

        var caught = await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(new DecisionJob(), (_, _) => throw thrown, CancellationToken.None));

        caught.ShouldBeSameAs(thrown);
        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.UtcDateTime.AddSeconds(30));
        RetriedTimes(ctx).ShouldBe(1);
        logger.Warnings.ShouldBe(1);
        logger.LastException.ShouldBeOfType<NotSupportedException>();
    }

    [TimedFact]
    public async Task HandleAsync_DecideReturnsNull_RetriesNormally()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: _ => null!);

        await ThrowThrough(behavior, new DecisionJob(), new InvalidOperationException("boom"));

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
        RetriedTimes(ctx).ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_TimeoutExceptionWithDefaultDecision_IsRetried()
    {
        // Timeout's Fail mode throws TimeoutException through Retry (§2.12); it stays retryable by default.
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: x => x.Exception is FormatException ? RetryDecision.Fail : RetryDecision.Retry);

        await ThrowThrough(behavior, new DecisionJob(), new TimeoutException("timed out"));

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.Retry);
    }

    [TimedFact]
    public async Task HandleAsync_TimeoutExceptionDecidedFail_FailsNonRetryable()
    {
        var ctx = NewContext();
        var behavior = Build<DecisionJob>(ctx, decide: x => x.Exception is TimeoutException ? RetryDecision.Fail : RetryDecision.Retry);

        await ThrowThrough(behavior, new DecisionJob(), new TimeoutException("timed out"));

        ctx.Outcome!.State.ShouldBe(State.Failed);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.NonRetryable);
    }

    [TimedFact]
    public void RetryAfter_NegativeDelay_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => RetryDecision.RetryAfter(TimeSpan.FromSeconds(-1)));
    }

    [TimedFact]
    public void Decisions_ExposeKindAndDelay()
    {
        RetryDecision.Retry.Kind.ShouldBe(RetryDecisionKind.Retry);
        RetryDecision.Retry.Delay.ShouldBeNull();
        RetryDecision.Fail.Kind.ShouldBe(RetryDecisionKind.Fail);
        RetryDecision.Fail.Delay.ShouldBeNull();

        var after = RetryDecision.RetryAfter(TimeSpan.FromSeconds(7));
        after.Kind.ShouldBe(RetryDecisionKind.RetryAfter);
        after.Delay.ShouldBe(TimeSpan.FromSeconds(7));
    }

    private static JobContext NewContext() => new() { JobId = Guid.NewGuid() };

    private static int RetriedTimes(JobContext ctx) => ctx.GetMetadata<IRetryMetadata>().RetriedTimes;

    private static async Task ThrowThrough<TRequest>(RetryPipelineBehavior<TRequest, Unit> behavior, TRequest request, Exception exception)
        where TRequest : IRequest<Unit>
    {
        var caught = await Should.ThrowAsync<Exception>(
            behavior.HandleAsync(request, (_, _) => throw exception, CancellationToken.None));

        caught.ShouldBeSameAs(exception);
    }

    private static RetryPipelineBehavior<TRequest, Unit> Build<TRequest>(
        JobContext ctx,
        Func<RetryDecisionContext, RetryDecision>? decide,
        int maxRetries = 3,
        int[]? delays = null,
        double jitterFactor = 0,
        ILogger<RetryPipelineBehavior<TRequest, Unit>>? logger = null)
        where TRequest : IRequest<Unit>
    {
        var options = Options.Create(new RetryOptions
        {
            MaxRetries = maxRetries,
            Delays = delays ?? [],
            JitterFactor = jitterFactor,
            Decide = decide,
        });
        var time = new FakeTimeProvider(Now);

        return logger is null
            ? new RetryPipelineBehavior<TRequest, Unit>(ctx, options, time)
            : new RetryPipelineBehavior<TRequest, Unit>(ctx, options, time, logger);
    }

    private sealed class DecisionJob : IJob;

    private sealed class DecisionMessage : IMessage;

    private sealed class DecisionJobHandler;

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public int Warnings { get; private set; }

        public Exception? LastException { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings++;
                LastException = exception;
            }
        }
    }
}
