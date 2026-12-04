namespace Warp.Core.Bridging;

// What one receive did, for tests and logs. Received = Created + Duplicates + Unmapped + Failed.
internal sealed record BridgePollOutcome(int Received, int Created, int Duplicates, int Unmapped, int Failed, int AcknowledgeFailures)
{
    public static BridgePollOutcome Empty { get; } = new(0, 0, 0, 0, 0, 0);
}
