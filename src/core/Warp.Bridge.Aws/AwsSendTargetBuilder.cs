namespace Warp.Bridge.Aws;

/// <summary>Configures where one sent job type goes.</summary>
/// <typeparam name="T">The job type the bridge sends.</typeparam>
public sealed class AwsSendTargetBuilder<T>
    where T : class
{
    internal AwsSendTargetBuilder()
    {
    }

    internal string? QueueUrl { get; private set; }

    internal string? TypeAttributeName { get; private set; }

    internal string? TypeAttributeValue { get; private set; }

    /// <summary>Sends to the SQS queue at <paramref name="queueUrl"/> (any account the client can reach).</summary>
    public AwsSendTargetBuilder<T> ToQueue(string queueUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);

        QueueUrl = queueUrl;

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
}
