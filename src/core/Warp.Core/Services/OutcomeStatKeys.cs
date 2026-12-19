using System.Globalization;
using Warp.Core.Enums;

namespace Warp.Core.Services;

/// <summary>
/// The <c>stats:</c> counter keys (rule 8.33), one home for every writer (both workers, crash recovery, the job
/// commands, sagas) and reader (the dashboard totals and history). Each key has a lifetime row and an hourly sibling
/// <c>{key}:{yyyy-MM-dd-HH}</c>, written together.
/// </summary>
/// <remarks>
/// Plain strings and a switch, no collection: the workers call these once per finalization and must not allocate more
/// than the concatenations they replaced.
/// </remarks>
internal static class OutcomeStatKeys
{
    public const string Succeeded = "stats:succeeded";

    public const string Failed = "stats:failed";

    public const string Deleted = "stats:deleted";

    public const string Requeued = "stats:requeued";

    public const string RetriedJobs = "stats:retried-jobs";

    public const string SagaStarted = "stats:saga_started";

    public const string SagaCompleted = "stats:saga_completed";

    public const string SagaForceCompleted = "stats:saga_force_completed";

    // The readers' prefixes for the hourly (and rolled-up) buckets of the two totals the history chart plots.
    public const string SucceededBuckets = Succeeded + ":";

    public const string FailedBuckets = Failed + ":";

    // The state segment of a per-reason key, stats:{state}-{reason}.
    public const string FailedToken = "failed";

    public const string DeletedToken = "deleted";

    public const string RequeuedToken = "requeued";

    public static string HourSuffix(DateTime now) => now.ToString(MetricTiers.HourlyFormat, CultureInfo.InvariantCulture);

    public static string Hourly(string key, string hourSuffix) => $"{key}:{hourSuffix}";

    // The state a per-reason key is filed under; null for a state that carries no reason breakdown (Completed).
    public static string? StateToken(State state) =>
        state switch
        {
            State.Failed => FailedToken,
            State.Deleted => DeletedToken,
            State.Enqueued or State.Scheduled => RequeuedToken,
            _ => null,
        };

    public static string Reason(string stateToken, OutcomeReason reason) => $"stats:{stateToken}-{OutcomeReasonTokens.For(reason)}";
}
