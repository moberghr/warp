namespace Warp.Core.Services;

/// <summary>
/// One finalized job's per-type / per-handler execution statistics (§8.19), before they are spelled out as
/// <see cref="JobStatsKeys"/> counter keys. A job carries this instead of the ~12-20 keys: every key embeds
/// the assembly-qualified type and handler names, and building and hashing them per job was most of what
/// finalization cost on a worker profile. <see cref="JobStatTally"/> sums samples and expands each distinct
/// one once; the keys and the summed values are exactly those of <see cref="JobStatsKeys.Build"/> per job.
/// </summary>
/// <param name="Type">The job's type.</param>
/// <param name="HandlerType">The handler that ran it, when known.</param>
/// <param name="OutcomeToken"><see cref="JobStatsKeys.SucceededToken"/> or <see cref="JobStatsKeys.FailedToken"/>.</param>
/// <param name="DurationMs">The handler's duration, rounded as the keys record it; null when unknown.</param>
/// <param name="Application">The executing application, when configured.</param>
/// <param name="TierSuffix">The fine-tier suffix of the finalization time (<c>MetricTiers.Suffix</c>).</param>
internal readonly record struct JobStatSample(
    string? Type,
    string? HandlerType,
    string OutcomeToken,
    int? DurationMs,
    string? Application,
    string TierSuffix)
{
    // Same group: one expansion with the summed count and duration produces what each sample would have.
    // Cheapest fields first; the long type names are compared last, and usually by reference or length.
    public bool SameGroupAs(in JobStatSample other) =>
        DurationMs.HasValue == other.DurationMs.HasValue
        && (!DurationMs.HasValue || JobStatsKeys.BucketFor(DurationMs.Value) == JobStatsKeys.BucketFor(other.DurationMs!.Value))
        && string.Equals(OutcomeToken, other.OutcomeToken, StringComparison.Ordinal)
        && string.Equals(TierSuffix, other.TierSuffix, StringComparison.Ordinal)
        && string.Equals(Application, other.Application, StringComparison.Ordinal)
        && string.Equals(Type, other.Type, StringComparison.Ordinal)
        && string.Equals(HandlerType, other.HandlerType, StringComparison.Ordinal);
}
