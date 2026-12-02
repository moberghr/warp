using Warp.Core;
using Warp.Core.Helper;

namespace Warp.Bridge.Sqs;

/// <summary>What a mapper made of a message: a job to enqueue, or the reason it could not.</summary>
public sealed class SqsMapResult
{
    private SqsMapResult(SqsInboundMessage? message, string? typeName, Func<IPublisher, JobParameters, Task<Guid>>? enqueue, string? failure)
    {
        Message = message;
        TypeName = typeName;
        Enqueue = enqueue;
        Failure = failure;
    }

    /// <summary>The message the job came from, after any envelope was unwrapped.</summary>
    public SqsInboundMessage? Message { get; }

    /// <summary>The mapped type name (from the attribute, field or envelope).</summary>
    public string? TypeName { get; }

    /// <summary>Stages the job on the publisher.</summary>
    public Func<IPublisher, JobParameters, Task<Guid>>? Enqueue { get; }

    /// <summary>Why the message could not be mapped; never contains the body.</summary>
    public string? Failure { get; }

    /// <summary>True when the message mapped to a job.</summary>
    public bool IsMapped => Enqueue is not null;

    /// <summary>A mapped message.</summary>
    public static SqsMapResult Mapped(SqsInboundMessage message, string typeName, Func<IPublisher, JobParameters, Task<Guid>> enqueue)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(enqueue);

        return new SqsMapResult(message, typeName, enqueue, failure: null);
    }

    /// <summary>A message the mapper could not map; it is left in the queue for SQS's redrive.</summary>
    public static SqsMapResult Unmapped(string reason) => new(message: null, typeName: null, enqueue: null, reason);
}
