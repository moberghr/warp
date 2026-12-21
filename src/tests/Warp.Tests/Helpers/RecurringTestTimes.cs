namespace Warp.Tests.Helpers;

public static class RecurringTestTimes
{
    // The newest occurrence of an every-minute cron: due, on time, and with no later occurrence up to now,
    // so a pass on the real clock fires it and passes nothing over. A due time off the cron's grid (now
    // minus a few seconds) let a minute boundary fall between it and now, and the scheduler counts the
    // occurrence it steps over there as missed.
    public static DateTime CurrentMinute()
    {
        var now = DateTime.UtcNow;

        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);
    }
}
