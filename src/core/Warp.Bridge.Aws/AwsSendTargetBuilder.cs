namespace Warp.Bridge.Aws;

/// <summary>Configures where one sent job type goes.</summary>
/// <typeparam name="T">The job type the bridge sends.</typeparam>
public sealed class AwsSendTargetBuilder<T>
    where T : class
{
    internal AwsSendTargetBuilder()
    {
    }

    internal AwsSendTarget Target { get; } = new();

    internal string? TypeAttributeName { get; private set; }

    internal bool CarryMetadata { get; private set; } = true;

    internal string? TypeAttributeValue { get; private set; }

    /// <summary>Sends to the SQS queue at <paramref name="queueUrl"/> (any account the client can reach): point to point, the sender names the receiver's queue.</summary>
    public AwsSendTargetBuilder<T> ToQueue(string queueUrl)
    {
        Target.ToQueue(queueUrl);

        return this;
    }

    /// <summary>
    /// Publishes to the SNS topic <paramref name="topicArn"/>, which fans out to its subscriptions: the sender names the
    /// event's topic, not its receivers. Standard topics only; a FIFO topic (<c>.fifo</c>) is refused.
    /// </summary>
    public AwsSendTargetBuilder<T> ToTopic(string topicArn)
    {
        Target.ToTopic(topicArn);

        return this;
    }

    /// <summary>Names the message attribute that carries the type, and its value. Defaults: <c>Type</c> and the type's simple name.</summary>
    public AwsSendTargetBuilder<T> TypeAttribute(string name, string? value = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        TypeAttributeName = name;
        TypeAttributeValue = value;

        return this;
    }

    /// <summary>
    /// Leaves the job's metadata out of the message. By default it travels in one <c>warp-metadata</c> attribute (JSON), for a
    /// receiving Warp to restore; leave it out when the target's readers are other systems that should not see it.
    /// </summary>
    public AwsSendTargetBuilder<T> WithoutMetadata()
    {
        CarryMetadata = false;

        return this;
    }
}
