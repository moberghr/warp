using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Concurrency;
using Warp.Core.Data;
using Warp.Core.Data.Queries;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Provider.Sqlite;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Features.Concurrency;

/// <summary>
/// #585: a Skip-mode refusal of an attempt that crash recovery requeued is rescheduled, not deleted, until the wait
/// the recovery stamp allows is over; an unstamped refusal, and one after the stamp was cleared, deletes as before.
/// </summary>
[Trait("Category", "NoDb")]
public class RecoveredSkipRefusalTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

    [TimedFact]
    public async Task HandleAsync_RecoveredAttemptKeyHeld_RescheduledThirtySecondsOut()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "recovered", 1);
        var ctx = StampedContext("recovered", waitUntil: Now.AddMinutes(15));

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.AddSeconds(30));
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.Concurrency);
        ctx.Outcome.ClearHandlerType.ShouldBeTrue();
        ctx.Outcome.LogMessage.ShouldBe("Rescheduled — 'recovered' full (1 slots) after crash recovery; an earlier run may still hold it");
        RecoveryStamp.IsStamped(ctx.Metadata, out _).ShouldBeTrue("the stamp stays until an attempt acquires the key");
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredRoutedMessageChildKeyHeld_KeepsItsHandlerType()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "routed", 1);
        var ctx = StampedContext("routed", waitUntil: Now.AddMinutes(15));

        await RunAsync<FanInMessage>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.ClearHandlerType.ShouldBeFalse();
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredAttemptFiveSecondsBeforeItsWaitEnds_NextAttemptAtTheEndOfTheWait()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "closing", 1);
        var ctx = StampedContext("closing", waitUntil: Now.AddSeconds(5));

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.AddSeconds(5));
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredAttemptPastItsWait_FailsWithTheRecoveryLimitReason()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "expired", 1);
        var ctx = StampedContext("expired", waitUntil: Now);

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Failed);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.RecoveryLimitReached);
        ctx.Outcome.LogMessage.ShouldBe("Failed — 'expired' still full (1 slots) at the end of the wait after crash recovery; an earlier run's session may still hold it");
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredWithNoRecoveryLimit_RescheduledWhateverTheTime()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "unbounded", 1);
        var ctx = StampedContext("unbounded", waitUntil: null);

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredSemaphoreInSkipModeAllSlotsHeld_Rescheduled()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var first = await HoldAsync(semaphore, "sem", 2);
        await using var second = await HoldAsync(semaphore, "sem", 2);
        var ctx = StampedContext("sem", waitUntil: Now.AddMinutes(15), limit: 2);

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.LogMessage.ShouldBe("Rescheduled — 'sem' full (2 slots) after crash recovery; an earlier run may still hold it");
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredAttemptInWaitMode_RequeuedAsWaitModeAlwaysIs()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "wait", 1);
        var ctx = StampedContext("wait", waitUntil: Now.AddMinutes(15), mode: ConcurrencyMode.Wait);

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Enqueued);
        ctx.Outcome.ScheduleTime.ShouldBe(Now);
    }

    [TimedFact]
    public async Task HandleAsync_NotRecoveredKeyHeld_Deleted()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "plain", 1);
        var ctx = new JobContext { JobId = Guid.NewGuid() };
        ctx.Metadata["ConcurrencyKey"] = "plain";

        await RunAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Deleted);
    }

    [TimedFact]
    public async Task HandleAsync_RecoveredAttemptAcquiresTheKey_ClearsTheStampSoALaterRefusalDeletes()
    {
        var semaphore = new FakeSemaphoreProvider();
        var ctx = StampedContext("acquired", waitUntil: Now.AddMinutes(15));

        var handlerRan = await RunAsync<UnitRequest>(ctx, semaphore);

        handlerRan.ShouldBeTrue();
        ctx.Outcome.ShouldBeNull();
        ctx.Metadata.ShouldNotContainKey(RecoveryStamp.RecoveredAtKey);
        ctx.Metadata.ShouldNotContainKey(RecoveryStamp.WaitUntilKey);

        // The next attempt of the same job reads the metadata the first one wrote back.
        await using var held = await HoldAsync(semaphore, "acquired", 1);
        var next = new JobContext { JobId = ctx.JobId, Metadata = MetadataSerializer.Deserialize(MetadataSerializer.Serialize(ctx.Metadata)) };

        await RunAsync<UnitRequest>(next, semaphore);

        next.Outcome.ShouldNotBeNull();
        next.Outcome.State.ShouldBe(State.Deleted);
    }

    // The behaviours AddConcurrency registers (the job and the message shim) compare and reschedule on the database
    // clock, which crash recovery wrote the end of the wait on, not on the process's own clock.
    [TimedFact]
    public async Task HandleAsync_RegisteredJobShimRecoveredAttemptKeyHeld_ReschedulesOnTheDatabaseClock()
    {
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "job-shim", 1);
        var ctx = StampedContext("job-shim", waitUntil: Now.AddHours(2));

        await RunThroughRegisteredShimAsync<UnitRequest>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.AddHours(1).AddSeconds(30));
    }

    [TimedFact]
    public async Task HandleAsync_RegisteredMessageShimRecoveredAttemptPastItsWaitOnTheDatabaseClock_Fails()
    {
        // The wait ends 30 minutes after the process's own now, which is already past on the database's clock.
        var semaphore = new FakeSemaphoreProvider();
        await using var held = await HoldAsync(semaphore, "message-shim", 1);
        var ctx = StampedContext("message-shim", waitUntil: Now.AddMinutes(30));

        await RunThroughRegisteredShimAsync<FanInMessage>(ctx, semaphore);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Failed);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.RecoveryLimitReached);
    }

    [TimedFact]
    public void Stamp_WrittenAndReadBack_KeepsTheDeadline()
    {
        var json = RecoveryStamp.Stamp("{\"ConcurrencyKey\":\"k\"}", Now, Now.AddMinutes(15));

        var metadata = MetadataSerializer.Deserialize(json);

        RecoveryStamp.IsStamped(metadata, out var waitUntil).ShouldBeTrue();
        waitUntil.ShouldBe(Now.AddMinutes(15));
        metadata["ConcurrencyKey"].ShouldBe("k");
    }

    [TimedFact]
    public void Stamp_NoRecoveryLimit_HasNoDeadline()
    {
        var json = RecoveryStamp.Stamp(RecoveryStamp.Stamp(null, Now, Now.AddMinutes(15)), Now, null);

        RecoveryStamp.IsStamped(MetadataSerializer.Deserialize(json), out var waitUntil).ShouldBeTrue();
        waitUntil.ShouldBeNull();
    }

    [TimedFact]
    public void WaitUntil_FromTheRecoveryLimit_IsTheTimeTheLimitGivesLostRuns()
    {
        RecoveryStamp.WaitUntil(Now, TimeSpan.FromMinutes(5), 3).ShouldBe(Now.AddMinutes(15));
        RecoveryStamp.WaitUntil(Now, TimeSpan.FromMinutes(5), null).ShouldBeNull();
        RecoveryStamp.WaitUntil(Now, TimeSpan.MaxValue, 3).ShouldBe(DateTime.MaxValue);
    }

    [TimedFact]
    public void ClearedOrNull_NoStamp_LeavesTheMetadataAlone()
    {
        var cleared = RecoveryStamp.ClearedOrNull("{\"ConcurrencyKey\":\"k\"}", out var changed);

        changed.ShouldBeFalse();
        cleared.ShouldBeNull();
    }

    private static JobContext StampedContext(string key, DateTime? waitUntil, int? limit = null, ConcurrencyMode? mode = null)
    {
        var ctx = new JobContext
        {
            JobId = Guid.NewGuid(),
            Metadata = MetadataSerializer.Deserialize(RecoveryStamp.Stamp(null, Now.AddMinutes(-1), waitUntil)),
        };
        ctx.Metadata["ConcurrencyKey"] = key;
        if (limit != null)
        {
            ctx.Metadata["ConcurrencyLimit"] = limit.Value;
        }

        if (mode != null)
        {
            ctx.Metadata["ConcurrencyMode"] = mode.Value;
        }

        return ctx;
    }

    // Stands in for the earlier run's session: the slot is held outside the behaviour, so the refusal is the database's.
    private static async Task<IAsyncDisposable> HoldAsync(FakeSemaphoreProvider semaphore, string key, int limit)
    {
        var handle = await semaphore.TryAcquireAsync(ConcurrencyLockName.For(key, limit), limit, TimeSpan.Zero, CancellationToken.None);
        handle.ShouldNotBeNull();

        return handle;
    }

    // Resolves the concurrency behaviour AddConcurrency registers for TRequest, with a database clock an hour ahead of
    // the process's own clock, and runs it with a handler that must not be reached.
    private static async Task RunThroughRegisteredShimAsync<TRequest>(JobContext ctx, FakeSemaphoreProvider semaphore)
        where TRequest : IRequest<Unit>, new()
    {
        var local = new FakeTimeProvider(new DateTimeOffset(Now));
        var clock = new DatabaseClock(local);
        clock.Record(local.GetUtcNow(), local.GetUtcNow(), Now.AddHours(1));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(local);
        services.AddSingleton(clock);
        services.AddSqliteMemoryDbContext<TestContext>();
        services.AddSingleton(Mock.Of<IWarpSqlQueries<TestContext>>());
        services.AddSingleton(Mock.Of<IWarpLockProvider>());
        services.AddSingleton<IWarpSemaphoreProvider>(semaphore);
        services.AddSingleton(Mock.Of<IDatabaseExceptionClassifier>());
        services.AddWarp<TestContext>(x =>
        {
            x.UseSqlite();
            x.AddConcurrency();
        });
        services.AddScoped<IJobContext>(_ => ctx);
        services.AddScoped(_ => new ConcurrencyLimitResolver((_, _) => Task.FromResult<int?>(null)));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var behavior = scope.ServiceProvider.GetServices<IPipelineBehavior<TRequest, Unit>>()
            .OfType<ConcurrencyPipelineBehavior<TRequest, Unit>>()
            .ShouldHaveSingleItem();

        await behavior.HandleAsync(new TRequest(), (_, _) => throw new InvalidOperationException("the key is held"), CancellationToken.None);
    }

    private static async Task<bool> RunAsync<TRequest>(JobContext ctx, FakeSemaphoreProvider semaphore)
        where TRequest : IRequest<Unit>, new()
    {
        var behavior = new ConcurrencyPipelineBehavior<TRequest, Unit>(
            ctx,
            semaphore,
            new ConcurrencyLimitResolver((_, _) => Task.FromResult<int?>(null)),
            new FakeTimeProvider(new DateTimeOffset(Now)));

        var handlerRan = false;
        await behavior.HandleAsync(
            new TRequest(),
            (_, _) =>
            {
                handlerRan = true;

                return Task.FromResult(Unit.Value);
            },
            CancellationToken.None);

        return handlerRan;
    }
}
