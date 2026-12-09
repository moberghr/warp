using System.ComponentModel;
using System.Text.Json;

namespace Warp.Core.Data.Converters;

/// <summary>
/// The conversions behind the value converters and comparers on Warp's own columns. Public only so that an EF Core
/// compiled model (<c>dotnet ef dbcontext optimize</c>) generated for a context that contains Warp's entities compiles
/// in the application's assembly: EF writes each converter out as code, and that code calls these methods. Not meant
/// to be called directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WarpStorageConversions
{
    /// <summary>Returns <paramref name="value"/> as UTC: unchanged when its kind is UTC, converted otherwise.</summary>
    /// <param name="value">The value being written.</param>
    /// <returns>The value as UTC.</returns>
    public static DateTime ToUtc(DateTime value)
    {
        return value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
    }

    /// <summary>Writes a webhook retry schedule as a JSON array of seconds, e.g. <c>[60,600,3600]</c>.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <returns>The JSON text stored in the column.</returns>
    public static string SerializeRetrySchedule(IReadOnlyList<TimeSpan> schedule)
    {
        // System.Text.Json writes an integral double (21600.0) as "21600", giving a clean integer array.
        return JsonSerializer.Serialize(schedule.Select(x => x.TotalSeconds));
    }

    /// <summary>Reads a webhook retry schedule written by <see cref="SerializeRetrySchedule"/>.</summary>
    /// <param name="value">The JSON text stored in the column.</param>
    /// <returns>The schedule.</returns>
    /// <exception cref="InvalidOperationException">The column is empty, whitespace or the JSON literal <c>null</c>.</exception>
    public static IReadOnlyList<TimeSpan> DeserializeRetrySchedule(string value)
    {
        // The dispatcher always writes at least "[]" (empty schedule = single attempt). A whitespace/empty
        // or JSON-null column is therefore corrupt, not "no retries" — silently materializing it as an empty
        // schedule would disable retries on a delivery that asked for them. Fail loud instead.
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                "WebhookDelivery.RetrySchedule column is empty/whitespace. The dispatcher always writes at "
                + "least \"[]\"; a blank value indicates a corrupt row.");
        }

        var seconds = JsonSerializer.Deserialize<double[]>(value)
            ?? throw new InvalidOperationException(
                "WebhookDelivery.RetrySchedule column deserialized to null (JSON literal 'null'). The "
                + "dispatcher always writes at least \"[]\"; a null value indicates a corrupt row.");

        return [.. seconds.Select(TimeSpan.FromSeconds)];
    }

    /// <summary>Compares two retry schedules by their entries.</summary>
    /// <param name="a">One schedule.</param>
    /// <param name="b">The other schedule.</param>
    /// <returns>Whether both hold the same entries in the same order.</returns>
    public static bool RetrySchedulesEqual(IReadOnlyList<TimeSpan>? a, IReadOnlyList<TimeSpan>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return a.SequenceEqual(b);
    }

    /// <summary>Hashes a retry schedule by its entries.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <returns>The hash code.</returns>
    public static int RetryScheduleHashCode(IReadOnlyList<TimeSpan> schedule)
    {
        var hash = default(HashCode);
        foreach (var span in schedule)
        {
            hash.Add(span);
        }

        return hash.ToHashCode();
    }

    /// <summary>Copies a retry schedule, so a change to the original is seen by change tracking.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <returns>A copy.</returns>
    public static IReadOnlyList<TimeSpan> SnapshotRetrySchedule(IReadOnlyList<TimeSpan> schedule)
    {
        return [.. schedule];
    }
}
