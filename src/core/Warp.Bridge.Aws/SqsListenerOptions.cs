using Warp.Core.Bridging;

namespace Warp.Bridge.Aws;

/// <summary>One SQS listener: the bridge listener settings plus SQS's long-poll wait.</summary>
public sealed class SqsListenerOptions : BridgeListenerOptions
{
    internal SqsListenerOptions(string queueUrl)
        : base(queueUrl)
    {
    }

    /// <summary>
    /// Long-poll wait, 1–20 seconds. Default 20. 0 (a short poll) is refused: the listener receives again as soon as
    /// a receive returns, so a short poll on an empty queue would be a tight loop of billed requests.
    /// </summary>
    public int WaitTimeSeconds { get; set; } = 20;

    internal void ValidateSqs()
    {
        if (WaitTimeSeconds is < 1 or > 20)
        {
            throw new InvalidOperationException($"SQS listener for {Address}: WaitTimeSeconds must be 1–20 (a long poll; 0 would receive in a tight loop on an empty queue).");
        }

        if (MaxMessages is < 1 or > 10)
        {
            throw new InvalidOperationException($"SQS listener for {Address}: MaxMessages must be 1–10.");
        }
    }
}
