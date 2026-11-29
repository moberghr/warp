using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// Reads the system topology over a time window (§8.35): the aggregate of the per-trace view, from the rows Warp
/// already persists. Registered by <c>AddWarp</c>, so a dashboard- or publisher-only process resolves it.
/// </summary>
public interface ITopologyQueryService
{
    /// <summary>The graph for the requested window, clamped to job retention and cached for 30 s.</summary>
    /// <exception cref="TopologyQueryValidationException">The window is invalid or entirely outside job retention.</exception>
    Task<TopologyModel> GetTopology(TopologyQuery query, CancellationToken ct);
}

/// <summary>
/// A topology request: either a <see cref="Range"/> preset (<c>15m</c>, <c>1h</c>, <c>6h</c>, <c>24h</c>) ending now,
/// or an explicit <see cref="From"/>/<see cref="To"/>. Neither ⇒ the last hour.
/// </summary>
public sealed record TopologyQuery
{
    public string? Range { get; init; }

    public DateTime? From { get; init; }

    public DateTime? To { get; init; }

    /// <summary>Cut the graph to this application's lane plus every node one edge away from it.</summary>
    public string? Application { get; init; }

    /// <summary><c>previous</c>: also read the window of equal length just before, if it is inside job retention.</summary>
    public string? Compare { get; init; }
}
