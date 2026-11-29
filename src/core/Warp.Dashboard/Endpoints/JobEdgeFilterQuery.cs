namespace Warp.Dashboard.Endpoints;

/// <summary>The optional topology-edge filters (§8.35) of <c>GET jobs/by-type</c>, bound from the query string.</summary>
internal sealed class JobEdgeFilterQuery
{
    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    public string? Handler { get; set; }

    public string? SpawnedByType { get; set; }

    public string? SpawnedByHandler { get; set; }

    public string? ParentType { get; set; }

    public string? ParentHandler { get; set; }

    public bool HasAny() => From is not null
        || To is not null
        || !string.IsNullOrEmpty(Handler)
        || !string.IsNullOrEmpty(SpawnedByType)
        || !string.IsNullOrEmpty(SpawnedByHandler)
        || !string.IsNullOrEmpty(ParentType)
        || !string.IsNullOrEmpty(ParentHandler);
}
