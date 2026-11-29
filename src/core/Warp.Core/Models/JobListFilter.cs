using Warp.Core.Enums;

namespace Warp.Core.Models;

/// <summary>
/// Narrows the job list to one topology edge (§8.35). <see cref="Type"/> is required; every other field is optional
/// and ANDed. The <c>SpawnedBy*</c> fields match the job that published this one (<c>SpawnedByJobId</c>), the
/// <c>Parent*</c> fields its parent (<c>ParentJobId</c>: the message it was routed from, its batch, or the job it
/// continues). <see cref="From"/>/<see cref="To"/> bound <c>CreateTime</c>.
/// </summary>
public sealed record JobListFilter
{
    public string Type { get; init; } = string.Empty;

    public State? State { get; init; }

    public string? Application { get; init; }

    public DateTime? From { get; init; }

    public DateTime? To { get; init; }

    public string? Handler { get; init; }

    public string? SpawnedByType { get; init; }

    public string? SpawnedByHandler { get; init; }

    public string? ParentType { get; init; }

    public string? ParentHandler { get; init; }
}
