namespace Warp.Core.Bridging;

// One listener registered in this process: what the Listeners page shows beside the state it reads.
// JobTypes: what its mapper produces, when the mapper says (Core's TypeAttribute mapper does; an envelope mapper
// from a broker package cannot yet, so its listener draws no receive edges on the topology).
internal sealed record BridgeListenerRegistration(string Name, string Kind, string Address, string? Queue, IReadOnlyList<Type> JobTypes);
