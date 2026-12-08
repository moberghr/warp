namespace Warp.Core.Bridging;

// One bridge send, as the Queues page counts and lists it. The list fields (job, broker message id, wire name) are
// identity only, never payload (§1.2).
internal sealed record BridgeSendSample(string Kind, string Address, bool Succeeded, double DurationMs, DateTime At)
{
    public Guid JobId { get; init; }

    public string? MessageId { get; init; }

    public string? TypeName { get; init; }
}
