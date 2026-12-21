using Cronos;
using Warp.Core.Data.Entities;

namespace Warp.Core.Helper;

// The one place a recurring definition's next occurrence is worked out, so registration and the
// scheduler agree on the time zone and on when a definition has ended.
internal static class RecurringSchedule
{
    public static TimeZoneInfo Zone(string? timeZoneId) =>
        timeZoneId is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);

    // The first occurrence strictly after fromUtc, or null once the definition has ended.
    public static DateTime? Next(CronExpression cron, DateTime fromUtc, TimeZoneInfo zone, RecurringJob definition) =>
        Bounded(cron.GetNextOccurrence(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), zone), definition);

    public static DateTime? Bounded(DateTime? occurrence, RecurringJob definition)
    {
        if (HasRunOut(definition))
        {
            return null;
        }

        return occurrence > definition.EndAt ? null : occurrence;
    }

    public static bool HasRunOut(RecurringJob definition) => definition.RunCount >= definition.MaxRuns;
}
