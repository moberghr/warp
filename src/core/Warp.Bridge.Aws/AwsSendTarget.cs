namespace Warp.Bridge.Aws;

// Where a Send / SendAll goes: an SQS queue or an SNS topic, set once.
internal sealed class AwsSendTarget
{
    public string? Kind { get; private set; }

    public string? Address { get; private set; }

    public void ToQueue(string queueUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);

        if (SnsBridgeBroker.IsTopicArn(queueUrl))
        {
            throw new ArgumentException($"{queueUrl} is an SNS topic ARN: send to it with ToTopic(arn).", nameof(queueUrl));
        }

        if (queueUrl.TrimEnd('/').EndsWith(".fifo", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"{queueUrl} is a FIFO queue, which the bridge does not support (it sets no message group or de-duplication id). Use a standard queue.",
                nameof(queueUrl));
        }

        Set(SqsBridgeBroker.Kind, queueUrl);
    }

    public void ToTopic(string topicArn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicArn);

        if (!SnsBridgeBroker.IsTopicArn(topicArn))
        {
            throw new ArgumentException($"{topicArn} is not an SNS topic ARN (arn:aws:sns:region:account:name).", nameof(topicArn));
        }

        if (topicArn.EndsWith(".fifo", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"{topicArn} is a FIFO topic, which the bridge does not support (it sets no message group or de-duplication id). Use a standard topic.",
                nameof(topicArn));
        }

        Set(SnsBridgeBroker.Kind, topicArn);
    }

    public (string Kind, string Address) Require(string send) =>
        Kind is { } kind && Address is { } address
            ? (kind, address)
            : throw new InvalidOperationException($"{send} needs a target: call ToQueue(url) or ToTopic(arn).");

    private void Set(string kind, string address)
    {
        if (Address is not null)
        {
            throw new InvalidOperationException($"A send has one target; it already goes to {Address}.");
        }

        Kind = kind;
        Address = address;
    }
}
