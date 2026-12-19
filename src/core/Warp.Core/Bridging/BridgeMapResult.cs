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

    /// <summary>The mapped type name; on an unmapped message, the unknown type name when the mapper read one.</summary>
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
    /// <param name="reason">Why, without the body (§1.2); becomes the issue's title.</param>
    /// <param name="typeName">The type name the message carried when the mapper does not know it. The issue is per queue whatever it is.</param>
    public static BridgeMapResult Unmapped(string reason, string? typeName = null) => new(message: null, typeName, enqueue: null, reason);
}
