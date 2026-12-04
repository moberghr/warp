namespace Warp.Bridge.Sqs;

/// <summary>Configures where the job types matching one marker go. Returned by <see cref="SqsBridgeBuilder.SendAll{TMarker}"/>.</summary>
/// <typeparam name="TMarker">The host's marker interface or base class.</typeparam>
public sealed class SqsSendAllTargetBuilder<TMarker>
    where TMarker : class
{
    internal SqsSendAllTargetBuilder()
    {
    }

    internal string? QueueUrl { get; private set; }

    internal string? TypeAttributeName { get; private set; }

    /// <summary>Sends to the SQS queue at <paramref name="queueUrl"/>.</summary>
    public SqsSendAllTargetBuilder<TMarker> ToQueue(string queueUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);

        QueueUrl = queueUrl;

        return this;
    }

    /// <summary>Names the message attribute that carries each type's name (default <c>Type</c>); the value is each type's default wire name.</summary>
    public SqsSendAllTargetBuilder<TMarker> TypeAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        TypeAttributeName = name;

        return this;
    }
}
