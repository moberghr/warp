using Warp.Core.Bridging;

namespace Warp.Bridge.Sqs;

/// <summary>One SQS listener: the bridge listener settings plus SQS's long-poll wait.</summary>
public sealed class SqsListenerOptions : BridgeListenerOptions
{
    internal SqsListenerOptions(string queueUrl)
        : base(queueUrl)
    {
    }

    /// <summary>Long-poll wait, 0–20 seconds. Default 20.</summary>
    public int WaitTimeSeconds { get; set; } = 20;

    internal void ValidateSqs()
    {
        if (WaitTimeSeconds is < 0 or > 20)
        {
            throw new InvalidOperationException($"SQS listener for {Address}: WaitTimeSeconds must be 0–20.");
        }

        if (MaxMessages is < 1 or > 10)
        {
            throw new InvalidOperationException($"SQS listener for {Address}: MaxMessages must be 1–10.");
        }
    }
}
