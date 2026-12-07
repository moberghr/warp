namespace Warp.Bridge.Aws;

// Per-queue long-poll wait, set by AddSqsListener; the broker is one per process.
internal sealed class SqsReceiveSettings
{
    private readonly Dictionary<string, int> _waitTimeSeconds = new(StringComparer.Ordinal);

    public void Set(string queueUrl, int waitTimeSeconds) => _waitTimeSeconds[queueUrl] = waitTimeSeconds;

    public int WaitTimeSeconds(string queueUrl) => _waitTimeSeconds.GetValueOrDefault(queueUrl, 20);
}
