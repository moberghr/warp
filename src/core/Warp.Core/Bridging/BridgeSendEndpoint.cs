namespace Warp.Core.Bridging;

// One sent type as the topology draws it: the job type and the endpoint it goes to.
internal sealed record BridgeSendEndpoint(Type JobType, string Kind, string Address, string Name);
