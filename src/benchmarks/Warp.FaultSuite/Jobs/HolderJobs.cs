using Warp.Core.Concurrency;
using Warp.Core.Handlers;
using Warp.Core.NoRestart;
using Warp.Core.RateLimit;
using Warp.FaultSuite.Effects;

namespace Warp.FaultSuite.Jobs;

/// <summary>A pinned job that must never run twice: recovery must fail it rather than requeue it.</summary>
[NoRestart]
public sealed class PinnedNoRestartJob : IJob;

/// <summary>A pinned job under a mutex in its default (Skip) mode: a second holder is refused, not queued.</summary>
[Mutex(LimitKeys.Mutex)]
public sealed class MutexHeldJob : IJob;

/// <summary>A pinned job under a two-slot semaphore in its default (Wait) mode: a third holder is requeued.</summary>
[Semaphore(LimitKeys.Semaphore, LimitKeys.SemaphoreSlots)]
public sealed class SemaphoreHeldJob : IJob;

/// <summary>A pinned job under a rate limit of one start per window, in Wait mode: a second start in a window waits.</summary>
[RateLimit(LimitKeys.Rate, 1, LimitKeys.RateWindowSeconds, Mode = RateLimitMode.Wait)]
public sealed class RateHeldJob : IJob;

/// <summary>The limit keys of the holder scenarios; each attempt records its key as its attempt kind.</summary>
public static class LimitKeys
{
    public const string Mutex = "fault-suite-mutex";
    public const string Semaphore = "fault-suite-semaphore";
    public const int SemaphoreSlots = 2;
    public const string Rate = "fault-suite-rate";
    public const int RateWindowSeconds = 30;
}

public sealed class PinnedNoRestartJobHandler(IJobContext context, EffectStore effects, Gate gate) : IJobHandler<PinnedNoRestartJob>
{
    public Task HandleAsync(PinnedNoRestartJob message, CancellationToken cancellationToken) =>
        Holding.RunAsync(context, effects, gate, AttemptKinds.Pinned, cancellationToken);
}

public sealed class MutexHeldJobHandler(IJobContext context, EffectStore effects, Gate gate) : IJobHandler<MutexHeldJob>
{
    public Task HandleAsync(MutexHeldJob message, CancellationToken cancellationToken) =>
        Holding.RunAsync(context, effects, gate, LimitKeys.Mutex, cancellationToken);
}

public sealed class SemaphoreHeldJobHandler(IJobContext context, EffectStore effects, Gate gate) : IJobHandler<SemaphoreHeldJob>
{
    public Task HandleAsync(SemaphoreHeldJob message, CancellationToken cancellationToken) =>
        Holding.RunAsync(context, effects, gate, LimitKeys.Semaphore, cancellationToken);
}

public sealed class RateHeldJobHandler(IJobContext context, EffectStore effects, Gate gate) : IJobHandler<RateHeldJob>
{
    public Task HandleAsync(RateHeldJob message, CancellationToken cancellationToken) =>
        Holding.RunAsync(context, effects, gate, LimitKeys.Rate, cancellationToken);
}

internal static class Holding
{
    // Records the start, holds at the gate (inside the limit, which the pipeline took before the handler), records the finish.
    public static async Task RunAsync(IJobContext context, EffectStore effects, Gate gate, string kind, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, kind);
        try
        {
            await gate.WaitAsync(cancellationToken);
        }
        finally
        {
            // The attempt ends however the handler does: a run taken over is cancelled through its token.
            await effects.RecordFinishAsync(attemptId);
        }
    }
}
