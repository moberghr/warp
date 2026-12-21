using Warp.Core.Handlers;
using Warp.FaultSuite.Effects;

namespace Warp.FaultSuite.Jobs;

/// <summary>A job whose handler records its start and then waits at the gate.</summary>
public sealed class PinnedJob : IJob;

/// <summary>A job whose handler records its start and finish and does nothing else: the load.</summary>
public sealed class ShortJob : IJob;

public static class AttemptKinds
{
    public const string Pinned = "pinned";
    public const string Load = "load";
}

public sealed class PinnedJobHandler(IJobContext context, EffectStore effects, Gate gate) : IJobHandler<PinnedJob>
{
    public async Task HandleAsync(PinnedJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, AttemptKinds.Pinned);
        await gate.WaitAsync(cancellationToken);
        await effects.RecordFinishAsync(attemptId);
    }
}

public sealed class ShortJobHandler(IJobContext context, EffectStore effects) : IJobHandler<ShortJob>
{
    public async Task HandleAsync(ShortJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, AttemptKinds.Load);
        await effects.RecordFinishAsync(attemptId);
    }
}
