using Warp.Core.Helper;

namespace Warp.Core.Bridging;

/// <summary>What a mapper made of a message: a job to enqueue, or the reason it could not.</summary>
public sealed class BridgeMapResult
{
    private BridgeMapResult(BridgeInboundMessage? message, string? typeName, Func<IPublisher, JobParameters, Task<Guid>>? enqueue, string? failure)
    {
        Message = message;
        TypeName = typeName;
        Enqueue = enqueue;
        Failure = failure;
    }

    /// <summary>The message the job came from, after any envelope was unwrapped.</summary>
    public BridgeInboundMessage? Message { get; }

    /// <summary>The mapped type name.</summary>
    public string? TypeName { get; }

    /// <summary>Stages the job on the publisher.</summary>
    public Func<IPublisher, JobParameters, Task<Guid>>? Enqueue { get; }

    /// <summary>Why the message could not be mapped; never contains the body.</summary>
    public string? Failure { get; }

    /// <summary>True when the message mapped to a job.</summary>
    public bool IsMapped => Enqueue is not null;

    /// <summary>A mapped message.</summary>
    public static BridgeMapResult Mapped(BridgeInboundMessage message, string typeName, Func<IPublisher, JobParameters, Task<Guid>> enqueue)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(enqueue);

        return new BridgeMapResult(message, typeName, enqueue, failure: null);
    }

    /// <summary>A message the mapper could not map; it is left at the broker (its redrive takes over).</summary>
    public static BridgeMapResult Unmapped(string reason) => new(message: null, typeName: null, enqueue: null, reason);
}
