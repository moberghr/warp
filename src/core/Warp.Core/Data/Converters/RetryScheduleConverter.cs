using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Warp.Core.Data.Converters;

// Persists WebhookDelivery.RetrySchedule (IReadOnlyList<TimeSpan>) as a JSON seconds-array text column,
// e.g. [60,600,3600,21600] for [1m,10m,1h,6h]; "[]" for an empty schedule (single attempt). Seconds
// (not a format-sensitive TimeSpan string — spec trap register) so the column is human-readable and
// stable. The paired ValueComparer is mandatory for a mutable reference-typed property: without it EF
// compares the list by reference and misses in-place mutations / snapshots incorrectly.
//
// The lambdas call the public WarpStorageConversions only: an EF compiled model writes them out as code in the
// application's assembly (§5.12), and WarpModelGuard recognises a compiled copy by these expressions.
internal static class RetryScheduleConverter
{
    internal static readonly ValueConverter<IReadOnlyList<TimeSpan>, string> Converter = new(
        v => WarpStorageConversions.SerializeRetrySchedule(v),
        v => WarpStorageConversions.DeserializeRetrySchedule(v));

    internal static readonly ValueComparer<IReadOnlyList<TimeSpan>> Comparer = new(
        (a, b) => WarpStorageConversions.RetrySchedulesEqual(a, b),
        v => WarpStorageConversions.RetryScheduleHashCode(v),
        v => WarpStorageConversions.SnapshotRetrySchedule(v));
}
