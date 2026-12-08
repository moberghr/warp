namespace Warp.Core.Bridging;

/// <summary>What the broker returned for a send.</summary>
/// <param name="MessageId">The broker's id for the sent message, when it returns one.</param>
public sealed record BridgeSendResult(string? MessageId);
