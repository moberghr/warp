namespace Warp.Core.Bridging;

// One listener registered in this process: what the Listeners page shows beside the state it reads.
internal sealed record BridgeListenerRegistration(string Name, string Kind, string Address, string? Queue);
