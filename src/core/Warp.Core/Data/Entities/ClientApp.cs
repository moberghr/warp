namespace Warp.Core.Data.Entities;

/// <summary>
/// A frontend application created in the dashboard (§8.27): the name its browser events are recorded under, with its
/// <see cref="ClientAppKey"/> rows. The counterpart of <c>o.AddIngestKey(application, key)</c>, which keeps working
/// beside it. Always in the schema (§2.11), mirrored by <c>WarpContext</c> (§2.14). Kept until an operator deletes it;
/// deleting it leaves the events already stored.
/// </summary>
public class ClientApp
{
    public int Id { get; set; }

    /// <summary>The application name stamped on every event sent with one of its keys. Never renamed: stored events carry it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Browser origins allowed to post with this application's keys, one per line, normalized by
    /// <c>ClientAppValidation</c>. Added to <c>WarpClientObservabilityOptions.AllowedOrigins</c>; null = none of its own.
    /// </summary>
    public string? AllowedOrigins { get; set; }

    /// <summary>The public URL of the ingest endpoint, shown in the setup snippet. Null = <c>WarpClientObservabilityOptions.PublicIngestUrl</c>.</summary>
    public string? IngestUrl { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>The dashboard user who created it, or <c>anonymous</c> on an open dashboard.</summary>
    public string CreatedBy { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; }
}
