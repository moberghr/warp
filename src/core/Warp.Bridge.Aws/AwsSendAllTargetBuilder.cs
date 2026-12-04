namespace Warp.Bridge.Aws;

/// <summary>Configures where the job types matching one marker go. Returned by <see cref="AwsBridgeBuilder.SendAll{TMarker}"/>.</summary>
/// <typeparam name="TMarker">The host's marker interface or base class.</typeparam>
public sealed class AwsSendAllTargetBuilder<TMarker>
    where TMarker : class
{
    internal AwsSendAllTargetBuilder()
    {
    }

    internal AwsSendTarget Target { get; } = new();

    internal string? TypeAttributeName { get; private set; }

    /// <summary>Sends to the SQS queue at <paramref name="queueUrl"/> (any account the client can reach): point to point, the sender names the receiver's queue.</summary>
    public AwsSendAllTargetBuilder<TMarker> ToQueue(string queueUrl)
    {
        Target.ToQueue(queueUrl);

        return this;
    }

    /// <summary>
    /// Publishes to the SNS topic <paramref name="topicArn"/>, which fans out to its subscriptions: the sender names the
    /// event's topic, not its receivers. Standard topics only; a FIFO topic (<c>.fifo</c>) is refused.
    /// </summary>
    public AwsSendAllTargetBuilder<TMarker> ToTopic(string topicArn)
    {
        Target.ToTopic(topicArn);

        return this;
    }

    /// <summary>Names the message attribute that carries each type's name (default <c>Type</c>); the value is each type's default wire name.</summary>
    public AwsSendAllTargetBuilder<TMarker> TypeAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        TypeAttributeName = name;

        return this;
    }
}
