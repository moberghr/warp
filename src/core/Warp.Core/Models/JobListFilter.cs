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
    /// <summary>
    /// The stored assembly-qualified type name, matched exactly (see <see cref="AnyVersion"/>), or the type's full
    /// name without any assembly part (<c>Shop.Jobs.SendEmail</c>, as an issue's culprit has it), which matches
    /// every stored name that continues with a comma right after it: that type in any assembly and version, and,
    /// for a generic type, whose culprit ends inside its first type argument, every type sharing that prefix.
    /// </summary>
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

    /// <summary>The parent's kind (a message for a routed job, a batch for a batch child).</summary>
    public JobKind? ParentKind { get; init; }

    /// <summary>The parent has no Type: a batch published without a name.</summary>
    public bool ParentUnnamed { get; init; }

    /// <summary>
    /// Match the type and handler names in any assembly version: the topology names a type without the
    /// <c>Version</c>, <c>Culture</c> and <c>PublicKeyToken</c> parts the job rows carry, so one node covers every deploy.
    /// Applies only to assembly-qualified names given without a version; any other name is matched exactly
    /// (a <see cref="Type"/> without an assembly part is matched as described there, with or without this).
    /// </summary>
    public bool AnyVersion { get; init; }
}
