using Warp.Core.Enums;

namespace Warp.Dashboard.Endpoints;

// The optional topology-edge filters (§8.35) of `GET jobs/by-type`, bound from the query string.
internal sealed class JobEdgeFilterQuery
{
    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    public string? Handler { get; set; }

    public string? SpawnedByType { get; set; }

    public string? SpawnedByHandler { get; set; }

    public string? ParentType { get; set; }

    public string? ParentHandler { get; set; }

    public JobKind? ParentKind { get; set; }

    public bool? ParentUnnamed { get; set; }

    public bool? AnyVersion { get; set; }

    public bool HasAny() => From is not null
        || To is not null
        || !string.IsNullOrEmpty(Handler)
        || !string.IsNullOrEmpty(SpawnedByType)
        || !string.IsNullOrEmpty(SpawnedByHandler)
        || !string.IsNullOrEmpty(ParentType)
        || !string.IsNullOrEmpty(ParentHandler)
        || ParentKind is not null
        || ParentUnnamed == true
        || AnyVersion == true;
}
