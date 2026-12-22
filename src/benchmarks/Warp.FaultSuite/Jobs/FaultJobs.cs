using Warp.Core.Handlers;
using Warp.FaultSuite.Effects;

namespace Warp.FaultSuite.Jobs;

/// <summary>A job whose handler records its start and then waits at the gate.</summary>
public sealed class PinnedJob : IJob;

/// <summary>A job whose handler records its start and finish and does nothing else: the load.</summary>
public sealed class ShortJob : IJob;

/// <summary>A job whose handler takes a tenth of a second: load that is still running when a process stops.</summary>
public sealed class WorkJob : IJob;

/// <summary>A job whose handler takes a second: long enough that where it waits to start can be seen.</summary>
public sealed class SlowJob : IJob;

public static class AttemptKinds
{
    public const string Pinned = "pinned";
    public const string Load = "load";
    public const string Probe = "probe";
}

public sealed class PinnedJobHandler(IJobContext context, EffectStore effects, Gate gate) : IJobHandler<PinnedJob>
{
    public async Task HandleAsync(PinnedJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, AttemptKinds.Pinned);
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

public sealed class ShortJobHandler(IJobContext context, EffectStore effects) : IJobHandler<ShortJob>
{
    public async Task HandleAsync(ShortJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, AttemptKinds.Load);
        await effects.RecordFinishAsync(attemptId);
    }
}

public sealed class WorkJobHandler(IJobContext context, EffectStore effects) : IJobHandler<WorkJob>
{
    private static readonly TimeSpan Work = TimeSpan.FromMilliseconds(100);

    public async Task HandleAsync(WorkJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, AttemptKinds.Load);

        // The handler's work, as the gate wait is a pinned job's.
        try
        {
            await Task.Delay(Work, cancellationToken);
        }
        finally
        {
            await effects.RecordFinishAsync(attemptId);
        }
    }
}

public sealed class SlowJobHandler(IJobContext context, EffectStore effects) : IJobHandler<SlowJob>
{
    private static readonly TimeSpan Work = TimeSpan.FromSeconds(1);

    public async Task HandleAsync(SlowJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, AttemptKinds.Load);
        try
        {
            await Task.Delay(Work, cancellationToken);
        }
        finally
        {
            await effects.RecordFinishAsync(attemptId);
        }
    }
}
