namespace Warp.Core.Bridging;

/// <summary>One message the broker could not remove.</summary>
public sealed record BridgeAcknowledgeFailure(string MessageId, string? Code, string? Reason);
