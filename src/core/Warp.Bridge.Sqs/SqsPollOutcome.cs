namespace Warp.Bridge.Sqs;

// What one receive did, for tests and logs. Received = Created + Duplicates + Unmapped + Failed.
internal sealed record SqsPollOutcome(int Received, int Created, int Duplicates, int Unmapped, int Failed, int DeleteFailures)
{
    public static SqsPollOutcome Empty { get; } = new(0, 0, 0, 0, 0, 0);
}
