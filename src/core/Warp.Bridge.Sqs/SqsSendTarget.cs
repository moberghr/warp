namespace Warp.Bridge.Sqs;

internal sealed class SqsSendTarget<T>
    where T : class
{
    public string? QueueUrl { get; set; }

    public string TypeAttributeName { get; set; } = SqsAttributeNames.DefaultType;

    public string TypeAttributeValue { get; set; } = typeof(T).Name;
}
