namespace Warp.Core.Bridging;

// One listener registered in this process: what the Listeners page shows beside the state it reads.
// JobTypes: what its mapper produces (IBridgeMessageMapper.JobTypes), for the topology's receive edges.
internal sealed record BridgeListenerRegistration(string Name, string Kind, string Address, string? Queue, IReadOnlyList<Type> JobTypes);
