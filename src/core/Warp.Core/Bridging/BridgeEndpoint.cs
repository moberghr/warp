namespace Warp.Core.Bridging;

/// <summary>A broker endpoint as Warp records and shows it.</summary>
/// <param name="Kind">The broker kind, e.g. <c>sqs</c>; also the key its <see cref="IBridgeBroker"/> is registered under.</param>
/// <param name="Address">The broker's own address (queue URL, topic ARN).</param>
/// <param name="Name">A short display name (the queue name).</param>
public sealed record BridgeEndpoint(string Kind, string Address, string Name);
