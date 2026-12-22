using Microsoft.Extensions.Time.Testing;

namespace Warp.Tests.Helpers;

public static class RecurringTestTimes
{
    // A scheduler clock fixed five seconds past the current minute, for every-minute crons. The scheduler
    // reads only this clock, so its outcome no longer depends on how long the setup took: the seeded
    // occurrence (Due) is on the cron's grid, on time, and has no later occurrence before "now". Seeds
    // relative to the real clock (minutes back or ahead) keep their meaning against it.
    public static FakeTimeProvider Clock()
    {
        var now = DateTime.UtcNow;
        var minute = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);

        return new FakeTimeProvider(new DateTimeOffset(minute.AddSeconds(5)));
    }

    // The occurrence the clock is five seconds past.
    public static DateTime Due(FakeTimeProvider clock) => clock.GetUtcNow().UtcDateTime.AddSeconds(-5);
}
