namespace Warp.Core.Bridging;

// One bridge send, as the Queues page counts it.
internal sealed record BridgeSendSample(string Kind, string Address, bool Succeeded, double DurationMs, DateTime At);
