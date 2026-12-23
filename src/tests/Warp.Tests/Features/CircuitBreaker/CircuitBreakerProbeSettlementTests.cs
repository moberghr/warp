using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.RunAgain;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Features.CircuitBreaker;

/// <summary>
/// A half-open circuit must never block its group for good (#488): every way a recovery probe can end has to
/// move the row out of <see cref="CircuitState.HalfOpen"/>, and a probe that never ends is bounded by its
/// lease. Runs the behaviour over the real store with a fake clock; "the probe crashed" is a probe whose
/// handler is pinned and never heard from while the clock passes the lease.
/// </summary>
[GenerateDatabaseTests]
public abstract class CircuitBreakerProbeSettlementTestsBase : IAsyncLifetime
{
    private const string GroupKey = nameof(UnitRequest);

    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(2);

    private readonly IDatabaseFixture _fixture;
    private readonly FakeTimeProvider _time;

    protected CircuitBreakerProbeSettlementTestsBase(IDatabaseFixture fixture)
    {
        _fixture = fixture;

        // An odd tick: the release matches on the stored deadline, which must survive each provider's precision.
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddTicks(1_234_567));
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task HandleAsync_ProbeNeverReportsBack_NextJobProbesOnceTheLeaseLapses()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var pinned = new TaskCompletionSource<Unit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lostProbe = RunAsync(new JobContext { JobId = Guid.NewGuid() }, (_, _) =>
        {
            entered.SetResult();

            return pinned.Task;
        });
        await entered.Task;

        // Within the lease the slot is taken.
        _time.Advance(Duration - TimeSpan.FromSeconds(1));
        (await RunAndReportWhetherHandlerRanAsync()).ShouldBeFalse();

        _time.Advance(TimeSpan.FromSeconds(2));
        (await RunAndReportWhetherHandlerRanAsync()).ShouldBeTrue();

        (await ReadAsync()).State.ShouldBe(CircuitState.Closed);
        pinned.SetResult(Unit.Value);
        await lostProbe;
    }

    // What a row left behind by an earlier version looks like: half-open, OpenUntil still the lapsed open window.
    [TimedFact]
    public async Task HandleAsync_HalfOpenRowWithoutLease_ProbesAndCloses()
    {
        await SeedAsync(CircuitState.HalfOpen, Now.AddHours(-3));

        (await RunAndReportWhetherHandlerRanAsync()).ShouldBeTrue();

        (await ReadAsync()).State.ShouldBe(CircuitState.Closed);
    }

    [TimedFact]
    public async Task HandleAsync_ProbeCancelled_ReleasesTheSlotAndKeepsTheCancellation()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        using var cts = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => RunAsync(
            new JobContext { JobId = Guid.NewGuid() },
            async (_, ct) =>
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();

                return Unit.Value;
            },
            cts.Token));

        await AssertReleasedAsync();
    }

    // Whatever a probe throws once its job was cancelled is part of the cancellation (#477): the token decides,
    // not the exception's type, so the probe is released for the next job rather than counted as a failure.
    [TimedFact]
    public async Task HandleAsync_ProbeThrowsWhileTokenIsCancelled_ReleasesTheSlotAndKeepsTheException()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        using var cts = new CancellationTokenSource();

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(
            new JobContext { JobId = Guid.NewGuid() },
            async (_, _) =>
            {
                await cts.CancelAsync();

                throw new InvalidOperationException("downstream down");
            },
            cts.Token));

        await AssertReleasedAsync();
    }

    [TimedFact]
    public async Task HandleAsync_ProbeSucceedsWhileTokenIsCancelled_Closes()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        using var cts = new CancellationTokenSource();

        await RunAsync(
            new JobContext { JobId = Guid.NewGuid() },
            async (_, _) =>
            {
                await cts.CancelAsync();

                return Unit.Value;
            },
            cts.Token);

        (await ReadAsync()).State.ShouldBe(CircuitState.Closed);
    }

    // Deleted: timeout (Delete mode), concurrency Skip, rate-limit Skip. Enqueued: concurrency Wait.
    // Scheduled: rate-limit Wait. All of them return without throwing.
    [TimedTheory]
    [InlineData(State.Deleted)]
    [InlineData(State.Enqueued)]
    [InlineData(State.Scheduled)]
    public async Task HandleAsync_InnerBehaviorEndsTheProbe_ReleasesTheSlot(State outcome)
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var context = new JobContext { JobId = Guid.NewGuid() };

        await RunAsync(context, (_, _) =>
        {
            context.Outcome = new JobOutcome { State = outcome };

            return Task.FromResult(Unit.Value);
        });

        context.Outcome!.State.ShouldBe(outcome);
        await AssertReleasedAsync();
    }

    // Retry's shape: a reschedule outcome AND the exception. The dependency failed, whatever happens to the job.
    [TimedTheory]
    [InlineData(State.Enqueued)]
    [InlineData(State.Scheduled)]
    public async Task HandleAsync_ProbeThrowsAndIsRescheduled_Reopens(State outcome)
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var context = new JobContext { JobId = Guid.NewGuid() };

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(context, (_, _) =>
        {
            context.Outcome = new JobOutcome { State = outcome, Reason = OutcomeReason.Retry };

            throw new InvalidOperationException("downstream down");
        }));

        await AssertReopenedAsync();
    }

    [TimedFact]
    public async Task HandleAsync_ProbeThrowsWithADeletedOutcome_ReleasesTheSlot()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var context = new JobContext { JobId = Guid.NewGuid() };

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(context, (_, _) =>
        {
            context.Outcome = new JobOutcome { State = State.Deleted };

            throw new InvalidOperationException("not wanted any more");
        }));

        await AssertReleasedAsync();
    }

    [TimedFact]
    public async Task HandleAsync_ProbeReturnsAFailedOutcome_Reopens()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var context = new JobContext { JobId = Guid.NewGuid() };

        await RunAsync(context, (_, _) =>
        {
            context.Outcome = new JobOutcome { State = State.Failed };

            return Task.FromResult(Unit.Value);
        });

        await AssertReopenedAsync();
    }

    // A cancelled (or taken-over) probe whose handler ignores its token and returns Failed says nothing about the
    // dependency: released, as a throw under a cancelled token is.
    [TimedFact]
    public async Task HandleAsync_ProbeReturnsAFailedOutcomeWhileTokenIsCancelled_ReleasesTheSlot()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        using var cts = new CancellationTokenSource();
        var context = new JobContext { JobId = Guid.NewGuid() };

        await RunAsync(
            context,
            async (_, _) =>
            {
                await cts.CancelAsync();
                context.Outcome = new JobOutcome { State = State.Failed };

                return Unit.Value;
            },
            cts.Token);

        await AssertReleasedAsync();
    }

    // A run that asks to run again is no answer about the dependency (rule 8.8): neither a failure nor a success,
    // at its limit (Failed/RunAgainLimitReached) or below it, in either registration order. With the breaker inner,
    // the request is still pending when it settles; with it outer, run-again has already turned it into an outcome.
    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task HandleAsync_ProbeAsksToRunAgain_ReleasesTheSlot(bool breakerOuter, bool atTheLimit)
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var context = RunAgainContext(atTheLimit);

        await RunWithRunAgainAsync(context, breakerOuter);

        context.Outcome!.Reason.ShouldBe(atTheLimit ? OutcomeReason.RunAgainLimitReached : OutcomeReason.RunAgain);
        await AssertReleasedAsync();
    }

    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task HandleAsync_ClosedCircuitJobAsksToRunAgain_KeepsTheCount(bool breakerOuter, bool atTheLimit)
    {
        await SeedAsync(CircuitState.Closed, Now.AddMinutes(-5));
        var context = RunAgainContext(atTheLimit);

        await RunWithRunAgainAsync(context, breakerOuter);

        context.Outcome!.Reason.ShouldBe(atTheLimit ? OutcomeReason.RunAgainLimitReached : OutcomeReason.RunAgain);
        var state = await ReadAsync();
        state.State.ShouldBe(CircuitState.Closed);
        state.FailureCount.ShouldBe(3);
    }

    // A circuit opened by hand has no counted failures; the reset used to be skipped for it.
    [TimedFact]
    public async Task HandleAsync_ProbeSucceedsWithNoCountedFailures_Closes()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1), failureCount: 0);

        (await RunAndReportWhetherHandlerRanAsync()).ShouldBeTrue();

        (await ReadAsync()).State.ShouldBe(CircuitState.Closed);
    }

    // A probe that outlived its lease must not give away the slot of the probe that replaced it.
    [TimedFact]
    public async Task HandleAsync_OverdueProbeIsCancelledAfterATakeover_LeavesTheNewProbeItsSlot()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overdue = RunAsync(
            new JobContext { JobId = Guid.NewGuid() },
            async (_, ct) =>
            {
                entered.SetResult();

                return await new TaskCompletionSource<Unit>().Task.WaitAsync(ct);
            },
            cts.Token);
        await entered.Task;
        _time.Advance(Duration);
        var lease = Now + Duration;
        (await CreateStore().TryBeginProbeAsync(GroupKey, Now, lease, CancellationToken.None)).ShouldBeTrue();

        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => overdue);

        var state = await ReadAsync();
        state.State.ShouldBe(CircuitState.HalfOpen);
        state.OpenUntil!.Value.ShouldBe(lease, TimeSpan.FromMilliseconds(1));
    }

    [TimedFact]
    public async Task TryBeginProbeAsync_TwoConcurrentTakeoversOfALapsedLease_OnlyOneWins()
    {
        await SeedAsync(CircuitState.HalfOpen, Now.AddSeconds(-1));
        using var barrier = new Barrier(2);

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            var store = CreateStore();
            barrier.SignalAndWait();

            return store.TryBeginProbeAsync(GroupKey, Now, Now + Duration, CancellationToken.None);
        })));

        results.Count(x => x).ShouldBe(1);
    }

    // The open window starts when the failure is recorded. Counted from the attempt's start it would already be
    // over here, and the circuit would open without ever holding a job back.
    [TimedTheory]
    [InlineData(CircuitState.Closed)]
    [InlineData(CircuitState.Open)]
    public async Task HandleAsync_HandlerTakesLongerThanDurationToFail_OpensForTheFullDuration(CircuitState before)
    {
        // One failure short of the default threshold, or a probe.
        await SeedAsync(before, Now.AddSeconds(-1), failureCount: 2);

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(new JobContext { JobId = Guid.NewGuid() }, (_, _) =>
        {
            _time.Advance(Duration * 2);

            throw new InvalidOperationException("downstream timed out");
        }));

        var state = await ReadAsync();
        state.State.ShouldBe(CircuitState.Open);
        state.OpenUntil!.Value.ShouldBe(Now + Duration, TimeSpan.FromMilliseconds(1));
        state.LastFailureAt.ShouldBe(Now, TimeSpan.FromMilliseconds(1));
    }

    [TimedFact]
    public async Task HandleAsync_SlowProbeIsReleased_OpenUntilIsTheReleaseTime()
    {
        await SeedAsync(CircuitState.Open, Now.AddSeconds(-1));
        var context = new JobContext { JobId = Guid.NewGuid() };

        await RunAsync(context, (_, _) =>
        {
            _time.Advance(Duration / 2);
            context.Outcome = new JobOutcome { State = State.Deleted };

            return Task.FromResult(Unit.Value);
        });

        var state = await ReadAsync();
        state.State.ShouldBe(CircuitState.Open);
        state.OpenUntil!.Value.ShouldBe(Now, TimeSpan.FromMilliseconds(1));
    }

    private async Task<bool> RunAndReportWhetherHandlerRanAsync()
    {
        var ran = false;
        await RunAsync(new JobContext { JobId = Guid.NewGuid() }, (_, _) =>
        {
            ran = true;

            return Task.FromResult(Unit.Value);
        });

        return ran;
    }

    private Task<Unit> RunAsync(JobContext context, RequestHandlerDelegate<UnitRequest, Unit> next, CancellationToken cancellationToken = default)
    {
        var behavior = new CircuitBreakerPipelineBehavior<UnitRequest, Unit>(
            context,
            Options.Create(new CircuitBreakerOptions { Duration = Duration }),
            _time,
            CreateStore());

        return behavior.HandleAsync(new UnitRequest(), next, cancellationToken);
    }

    // The run-again limit is one run (the default below); at it, the job has already run again once.
    private static JobContext RunAgainContext(bool atTheLimit)
    {
        var context = new JobContext { JobId = Guid.NewGuid() };
        context.Metadata["RunAgainCount"] = atTheLimit ? 1L : 0L;

        return context;
    }

    // The real run-again behaviour beside the breaker, in either registration order, around a handler that asks to
    // run again.
    private Task<Unit> RunWithRunAgainAsync(JobContext context, bool breakerOuter)
    {
        var runAgain = new RunAgainPipelineBehavior<UnitRequest, Unit>(context, new RunAgainSettings(1), _time, NullLogger.Instance);
        RequestHandlerDelegate<UnitRequest, Unit> handler = (_, _) =>
        {
            context.RunAgainIn(TimeSpan.FromMinutes(1));

            return Task.FromResult(Unit.Value);
        };

        return breakerOuter
            ? RunAsync(context, (request, ct) => runAgain.HandleAsync(request, handler, ct))
            : runAgain.HandleAsync(new UnitRequest(), (_, ct) => RunAsync(context, handler, ct), CancellationToken.None);
    }

    private CircuitBreakerStore CreateStore()
    {
        var services = new ServiceCollection();
        services.AddScoped<TestContext>(_ => _fixture.CreateContext());
        services.AddTestServerContext<TestContext>();
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new CircuitBreakerStore(new DeferredWarpContext(scopeFactory), TestTasks.ClassifierFor(_fixture.CreateContext()));
    }

    private async Task SeedAsync(CircuitState state, DateTime openUntil, int failureCount = 3)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<CircuitBreakerState>().Add(new CircuitBreakerState
        {
            GroupKey = GroupKey,
            FailureCount = failureCount,
            LastFailureAt = Now.AddMinutes(-5),
            OpenUntil = openUntil,
            State = state,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private Task<CircuitBreakerState> ReadAsync() =>
        _fixture.CreateContext()
            .Set<CircuitBreakerState>()
            .AsNoTracking()
            .Where(x => x.GroupKey == GroupKey)
            .FirstAsync(Xunit.TestContext.Current.CancellationToken);

    // Open with nothing left to wait for, and no failure counted: the next job probes.
    private async Task AssertReleasedAsync()
    {
        var state = await ReadAsync();
        state.State.ShouldBe(CircuitState.Open);
        state.OpenUntil!.Value.ShouldBeLessThanOrEqualTo(Now);
        state.FailureCount.ShouldBe(3);
    }

    private async Task AssertReopenedAsync()
    {
        var state = await ReadAsync();
        state.State.ShouldBe(CircuitState.Open);
        state.OpenUntil!.Value.ShouldBe(Now + Duration, TimeSpan.FromMilliseconds(1));
        state.FailureCount.ShouldBe(4);
    }
}
