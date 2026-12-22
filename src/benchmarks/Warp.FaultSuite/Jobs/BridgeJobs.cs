using Warp.Core.Handlers;
using Warp.FaultSuite.Effects;

namespace Warp.FaultSuite.Jobs;

/// <summary>A job the bridge creates from an SQS message; its handler records its start and finish.</summary>
public sealed class BridgeOrderJob : IJob
{
    /// <summary>The message type the bridge's type mapper maps to this job.</summary>
    public const string TypeName = "FaultOrder";

    public string? Order { get; set; }
}

public static class BridgeAttemptKinds
{
    public const string Bridged = "bridged";
}

public sealed class BridgeOrderJobHandler(IJobContext context, EffectStore effects) : IJobHandler<BridgeOrderJob>
{
    public async Task HandleAsync(BridgeOrderJob message, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, BridgeAttemptKinds.Bridged);
        await effects.RecordFinishAsync(attemptId);
    }
}
