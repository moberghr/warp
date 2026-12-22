using Warp.Core.Handlers;
using Warp.FaultSuite.Effects;

namespace Warp.FaultSuite.Jobs;

/// <summary>A message with two handlers: routing gives it two child jobs, one per handler.</summary>
public sealed class FanOutMessage : IMessage;

/// <summary>An item of a batch.</summary>
public sealed class BatchItemJob : IJob;

/// <summary>The item of a batch's continuation: it may run only once its batch has completed.</summary>
public sealed class FollowUpJob : IJob;

public static class ChildAttemptKinds
{
    public const string Child = "child";
}

public sealed class FanOutFirstHandler(IJobContext context, EffectStore effects) : IMessageHandler<FanOutMessage>
{
    public Task HandleAsync(FanOutMessage message, CancellationToken cancellationToken) =>
        ChildRun.RecordAsync(context, effects);
}

public sealed class FanOutSecondHandler(IJobContext context, EffectStore effects) : IMessageHandler<FanOutMessage>
{
    public Task HandleAsync(FanOutMessage message, CancellationToken cancellationToken) =>
        ChildRun.RecordAsync(context, effects);
}

public sealed class BatchItemJobHandler(IJobContext context, EffectStore effects) : IJobHandler<BatchItemJob>
{
    public Task HandleAsync(BatchItemJob message, CancellationToken cancellationToken) =>
        ChildRun.RecordAsync(context, effects);
}

public sealed class FollowUpJobHandler(IJobContext context, EffectStore effects) : IJobHandler<FollowUpJob>
{
    public Task HandleAsync(FollowUpJob message, CancellationToken cancellationToken) =>
        ChildRun.RecordAsync(context, effects);
}

internal static class ChildRun
{
    public static async Task RecordAsync(IJobContext context, EffectStore effects)
    {
        var attemptId = Guid.NewGuid();
        await effects.RecordStartAsync(context.JobId, attemptId, ChildAttemptKinds.Child);
        await effects.RecordFinishAsync(attemptId);
    }
}
