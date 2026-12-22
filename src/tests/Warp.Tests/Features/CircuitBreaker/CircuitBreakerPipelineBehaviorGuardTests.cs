using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Features.CircuitBreaker;

/// <summary>
/// Guard coverage for the widened circuit breaker: in-memory sends and policy-exempt handlers must
/// pass through without touching the store (the DI shims keep in-memory pipelines from composing the
/// behaviour at all — these tests pin the runtime defense for direct construction). Also pins the
/// message path: a routed message child rescheduled by an open circuit keeps <c>HandlerType</c>
/// (§8.14 — <c>ClearHandlerType</c> defaults to false, an invariant a future edit must not break).
/// </summary>
[Trait("Category", "NoDb")]
public class CircuitBreakerPipelineBehaviorGuardTests
{
    [TimedFact]
    public async Task InMemoryRequest_PassesThroughWithoutTouchingStore()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid() };
        var store = new Mock<ICircuitBreakerStore>(MockBehavior.Strict);
        var behavior = Build<GetGreetingRequest, string>(ctx, store.Object);

        var result = await behavior.HandleAsync(
            new GetGreetingRequest { Name = "x" },
            (req, ct) => Task.FromResult("ok"),
            CancellationToken.None);

        result.ShouldBe("ok");
        store.VerifyNoOtherCalls();
    }

    [TimedFact]
    public async Task PolicyExemptHandler_PassesThroughWithoutTouchingStore()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(ExemptHandler) };
        var store = new Mock<ICircuitBreakerStore>(MockBehavior.Strict);
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        var result = await behavior.HandleAsync(
            new ExemptShapedMessage(),
            (req, ct) => Task.FromResult(Unit.Value),
            CancellationToken.None);

        result.ShouldBe(Unit.Value);
        store.VerifyNoOtherCalls();
    }

    [TimedFact]
    public async Task MessageChild_OpenCircuit_ReschedulesAndKeepsHandlerType()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CircuitBreakerState
            {
                GroupKey = nameof(ExemptShapedMessage),
                State = CircuitState.Open,
                OpenUntil = DateTime.UtcNow.AddMinutes(5),
                FailureCount = 3,
            });
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        var handlerRan = false;
        var result = await behavior.HandleAsync(
            new ExemptShapedMessage(),
            (req, ct) =>
            {
                handlerRan = true;
                return Task.FromResult(Unit.Value);
            },
            CancellationToken.None);

        result.ShouldBe(default(Unit));
        handlerRan.ShouldBeFalse();
        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.CircuitBreaker);

        // §8.14: the reschedule must NOT clear HandlerType — for a routed message child it IS the
        // routing decision, and re-discovery would fail (messages have no IJobHandler registration).
        ctx.Outcome.ClearHandlerType.ShouldBeFalse();
    }

    [TimedFact]
    public async Task MessageChild_NoGroupDeclared_CircuitIsPerHandlerNotPerMessage()
    {
        // A message fans out to N handlers; keying the default circuit on the MESSAGE type would let a
        // flaky SendEmail handler open the circuit for UpdateInventory too. Each handler is its own
        // dependency boundary, so the default group for a routed child is the handler type.
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>(MockBehavior.Strict);
        store
            .Setup(x => x.GetAsync(nameof(PlainHandler), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CircuitBreakerState?)null);
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        var result = await behavior.HandleAsync(
            new ExemptShapedMessage(),
            (req, ct) => Task.FromResult(Unit.Value),
            CancellationToken.None);

        result.ShouldBe(Unit.Value);
        store.Verify(x => x.GetAsync(nameof(PlainHandler), It.IsAny<CancellationToken>()), Times.Once);
    }

    // #477: an attempt whose job was cancelled says nothing about the downstream's health, whatever the
    // handler threw on its way out, so it is not a failure of the circuit; and the handler's exception goes
    // on unchanged (the store's write was given the cancelled token and could throw in its place).
    [TimedFact]
    public async Task CancelledAttempt_HandlerWrapsTheCancellation_IsNotRecordedAsAFailure()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>(MockBehavior.Strict);
        store
            .Setup(x => x.GetAsync(nameof(PlainHandler), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CircuitBreakerState?)null);
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);
        using var jobCts = new CancellationTokenSource();
        var thrown = new InvalidOperationException("wrapped", new TaskCanceledException());

        var caught = await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(
                new ExemptShapedMessage(),
                async (_, _) =>
                {
                    await jobCts.CancelAsync();
                    throw thrown;
                },
                jobCts.Token));

        caught.ShouldBeSameAs(thrown);
        store.Verify(x => x.GetAsync(nameof(PlainHandler), It.IsAny<CancellationToken>()), Times.Once);
        store.VerifyNoOtherCalls();
    }

    [TimedFact]
    public async Task FailedAttempt_TheJobWasNotCancelled_IsRecordedAsAFailure()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(nameof(PlainHandler), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CircuitBreakerState?)null);
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(
                new ExemptShapedMessage(),
                (_, _) => throw new InvalidOperationException("wrapped", new TaskCanceledException()),
                CancellationToken.None));

        store.Verify(
            x => x.RecordFailureAsync(nameof(PlainHandler), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TimedFact]
    public async Task ProbeCancelled_ReleaseFails_KeepsTheCancellation()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CircuitBreakerState { State = CircuitState.Open, OpenUntil = DateTime.UtcNow.AddMinutes(-5), FailureCount = 3 });
        store
            .Setup(x => x.TryBeginProbeAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        store
            .Setup(x => x.ReleaseProbeAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), CancellationToken.None))
            .ThrowsAsync(new InvalidOperationException("database gone"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // The worker tells a cancelled job from a failed one by this exception type.
        await Should.ThrowAsync<OperationCanceledException>(() => Build<ExemptShapedMessage, Unit>(ctx, store.Object).HandleAsync(
            new ExemptShapedMessage(),
            (req, ct) => throw new OperationCanceledException(ct),
            cts.Token));

        store.Verify(x => x.ReleaseProbeAsync(nameof(PlainHandler), It.IsAny<DateTime>(), It.IsAny<DateTime>(), CancellationToken.None), Times.Once);
    }

    [TimedFact]
    public async Task StoreWithoutTheLeaseMembers_StillProbesThroughTheOriginalMember()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new PreLeaseStore();

        await Build<ExemptShapedMessage, Unit>(ctx, store).HandleAsync(
            new ExemptShapedMessage(),
            (req, ct) => Task.FromResult(Unit.Value),
            CancellationToken.None);

        store.Calls.ShouldBe(["probe", "reset"]);
    }

    // A cancelled probe is released for the next job, never counted, whatever the handler threw once its
    // token was cancelled (#477); the handler's exception goes on unchanged.
    [TimedFact]
    public async Task ProbeCancelled_HandlerWrapsTheCancellation_ReleasesTheProbeWithoutRecordingAFailure()
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CircuitBreakerState { State = CircuitState.Open, OpenUntil = DateTime.UtcNow.AddMinutes(-5), FailureCount = 3 });
        store
            .Setup(x => x.TryBeginProbeAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var jobCts = new CancellationTokenSource();
        var thrown = new InvalidOperationException("wrapped", new TaskCanceledException());

        var caught = await Should.ThrowAsync<InvalidOperationException>(
            Build<ExemptShapedMessage, Unit>(ctx, store.Object).HandleAsync(
                new ExemptShapedMessage(),
                async (_, _) =>
                {
                    await jobCts.CancelAsync();
                    throw thrown;
                },
                jobCts.Token));

        caught.ShouldBeSameAs(thrown);
        store.Verify(x => x.ReleaseProbeAsync(nameof(PlainHandler), It.IsAny<DateTime>(), It.IsAny<DateTime>(), CancellationToken.None), Times.Once);
        store.Verify(
            x => x.RecordFailureAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // What the breaker writes after the handler is bookkeeping: when it fails (here as it does for a handler that
    // outlived its host, whose services are disposed, #446), the job still records what the handler did.
    [TimedTheory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task HandleAsync_BreakerWriteAfterTheHandlerFails_KeepsTheHandlersOwnResult(bool probe, bool handlerThrows)
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(probe
                ? new CircuitBreakerState { State = CircuitState.Open, OpenUntil = DateTime.UtcNow.AddMinutes(-5), FailureCount = 3 }
                : new CircuitBreakerState { State = CircuitState.Closed, FailureCount = 2 });
        store
            .Setup(x => x.TryBeginProbeAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        store
            .Setup(x => x.RecordFailureAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ObjectDisposedException("IServiceProvider"));
        store
            .Setup(x => x.ResetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ObjectDisposedException("IServiceProvider"));
        var thrown = new InvalidOperationException("the handler's own");
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        var handling = behavior.HandleAsync(
            new ExemptShapedMessage(),
            (_, _) => handlerThrows ? throw thrown : Task.FromResult(Unit.Value),
            CancellationToken.None);

        if (handlerThrows)
        {
            (await Should.ThrowAsync<InvalidOperationException>(handling)).ShouldBeSameAs(thrown);
            store.Verify(x => x.RecordFailureAsync(nameof(PlainHandler), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            (await handling).ShouldBe(Unit.Value);
            store.Verify(x => x.ResetAsync(nameof(PlainHandler), It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    // An inner behaviour throws before the handler is entered (a store read once the host's services are disposed,
    // #446): nothing was asked of the dependency, so the breaker counts no failure and gives a held probe back.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_InnerBehaviourThrowsBeforeTheHandler_CountsNothingAndReleasesTheProbe(bool probe)
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(probe
                ? new CircuitBreakerState { State = CircuitState.Open, OpenUntil = DateTime.UtcNow.AddMinutes(-5), FailureCount = 3 }
                : new CircuitBreakerState { State = CircuitState.Closed, FailureCount = 0 });
        store
            .Setup(x => x.TryBeginProbeAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var thrown = new ObjectDisposedException("IServiceProvider");
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        JobExecutionContext.Current = new JobExecutionInfo { JobId = ctx.JobId, DispatchStarted = true, ReportsHandlerEntry = true };
        try
        {
            var handling = behavior.HandleAsync(new ExemptShapedMessage(), (_, _) => throw thrown, CancellationToken.None);

            (await Should.ThrowAsync<ObjectDisposedException>(handling)).ShouldBeSameAs(thrown);
        }
        finally
        {
            JobExecutionContext.Current = null;
        }

        store.Verify(x => x.RecordFailureAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(x => x.ReleaseProbeAsync(nameof(PlainHandler), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), probe ? Times.Once : Times.Never);
    }

    // A half-open probe whose attempt an inner behaviour ended Failed before the handler was entered (a recovered job's
    // wait for its key ran out, #585) is no answer about the dependency: the probe is released, as for a throw there.
    // The same returned outcome with the handler entered is the dependency's answer and still counts.
    [TimedTheory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task HandleAsync_ProbeEndedFailedByAnInnerBehaviour_ReleasedOnlyWhenTheHandlerWasNeverEntered(bool handlerEntered, bool counted)
    {
        var ctx = new JobContext { JobId = Guid.NewGuid(), HandlerType = typeof(PlainHandler) };
        var store = new Mock<ICircuitBreakerStore>();
        store
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CircuitBreakerState { State = CircuitState.Open, OpenUntil = DateTime.UtcNow.AddMinutes(-5), FailureCount = 3 });
        store
            .Setup(x => x.TryBeginProbeAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var behavior = Build<ExemptShapedMessage, Unit>(ctx, store.Object);

        JobExecutionContext.Current = new JobExecutionInfo { JobId = ctx.JobId, DispatchStarted = true, ReportsHandlerEntry = true, HandlerEntered = handlerEntered };
        try
        {
            await behavior.HandleAsync(
                new ExemptShapedMessage(),
                (_, _) =>
                {
                    ctx.Outcome = new JobOutcome { State = State.Failed, Reason = OutcomeReason.RecoveryLimitReached };

                    return Task.FromResult(Unit.Value);
                },
                CancellationToken.None);
        }
        finally
        {
            JobExecutionContext.Current = null;
        }

        store.Verify(x => x.RecordFailureAsync(nameof(PlainHandler), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), counted ? Times.Once : Times.Never);
        store.Verify(x => x.ReleaseProbeAsync(nameof(PlainHandler), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), counted ? Times.Never : Times.Once);
    }

    private static CircuitBreakerPipelineBehavior<TRequest, TResponse> Build<TRequest, TResponse>(JobContext ctx, ICircuitBreakerStore store)
        where TRequest : IRequest<TResponse>
    {
        return new CircuitBreakerPipelineBehavior<TRequest, TResponse>(
            ctx,
            Options.Create(new CircuitBreakerOptions()),
            TimeProvider.System,
            store);
    }

    private sealed class ExemptHandler : IPolicyExemptHandler;

    private sealed class ExemptShapedMessage : IMessage;

    private sealed class PlainHandler;

    // An application's own store written before the lease members existed: it must keep compiling and working.
    private sealed class PreLeaseStore : ICircuitBreakerStore
    {
        public List<string> Calls { get; } = [];

        public Task<CircuitBreakerState?> GetAsync(string groupKey, CancellationToken cancellationToken) =>
            Task.FromResult<CircuitBreakerState?>(new() { State = CircuitState.Open, OpenUntil = DateTime.UtcNow.AddMinutes(-5), FailureCount = 3 });

        public Task ResetAsync(string groupKey, CancellationToken cancellationToken)
        {
            Calls.Add("reset");

            return Task.CompletedTask;
        }

        public Task RecordFailureAsync(string groupKey, int threshold, TimeSpan duration, DateTime now, CancellationToken cancellationToken)
        {
            Calls.Add("failure");

            return Task.CompletedTask;
        }

        public Task<bool> TryBeginProbeAsync(string groupKey, DateTime now, CancellationToken cancellationToken)
        {
            Calls.Add("probe");

            return Task.FromResult(true);
        }
    }
}
