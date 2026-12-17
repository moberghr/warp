using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// One frontend application's health and problems (§8.27), registered by <c>AddWarp</c> so a dashboard-only process
/// resolves it. Its own interface rather than members on <see cref="IClientEventQueryService"/>: that one is registered
/// with <c>TryAdd</c>, so a host may implement it, and a new member would break that host.
/// </summary>
public interface IClientApplicationQueryService
{
    /// <summary>The application's overview, or null when no client event of it is stored.</summary>
    Task<ClientApplicationOverviewModel?> GetOverview(string application, CancellationToken ct = default);

    /// <summary>The latest stored browser errors that belong to an issue, newest first, at most 20.</summary>
    Task<IReadOnlyList<ClientIssueEventModel>> GetIssueEvents(string application, string fingerprint, CancellationToken ct = default);
}
