using Warp.Core.ClientObservability;

namespace Warp.Core.Models;

/// <summary>What the dashboard needs to set up a browser frontend and to notice one that is refused (§8.27).</summary>
public sealed record ClientFrontendSetupModel
{
    /// <summary>Where the answering process maps the ingest endpoint; null when it does not.</summary>
    public string? IngestPath { get; init; }

    /// <summary>Refused requests of the last 24 hours, most frequent first, at most 50 rows.</summary>
    public IReadOnlyList<ClientIngestRejectionModel> Rejections { get; init; } = [];
}

public sealed class ClientIngestRejectionModel
{
    public ClientIngestRejection Reason { get; init; }

    /// <summary>
    /// The origin the requests claimed, <see cref="ClientIngestRejections.NoOrigin"/>, or
    /// <see cref="ClientIngestRejections.OtherOrigin"/> for those beyond the cap.
    /// </summary>
    public string Origin { get; init; } = string.Empty;

    public long Count { get; init; }

    /// <summary>The start of the last hour with a refused request.</summary>
    public DateTime LastHour { get; init; }

    /// <summary>The answering process allows the origin now, so the count only says what happened before.</summary>
    public bool IsAllowedNow { get; init; }
}
