namespace Warp.Core;

/// <summary>
/// How a recurring job's schedule is read and when it ends. Pass to
/// <see cref="IRecurringJobPublisher.AddOrUpdateRecurringJob{T}(T, string, string, RecurringJobOptions)"/>; every member is optional, and a
/// definition registered without options keeps the defaults (UTC, no end).
/// <para>
/// There is no option for missed runs: an occurrence the scheduler finds more than twice
/// <c>RecurringJobSchedulerInterval</c> late, and never less than one minute, does not run (no server
/// was scheduling at its time, or the previous run was still alive). The definition runs at its next
/// occurrence.
/// </para>
/// </summary>
public sealed class RecurringJobOptions
{
    /// <summary>
    /// The time zone the cron expression is read in. <c>null</c> (the default) reads it in UTC.
    /// Must be a system time zone (found by <see cref="TimeZoneInfo.FindSystemTimeZoneById"/>), since
    /// the scheduler looks it up by its id. A time in the hour skipped when the clocks go forward runs
    /// at the first moment after the gap; a time in the hour repeated when they go back runs once.
    /// </summary>
    public TimeZoneInfo? TimeZone { get; init; }

    /// <summary>
    /// No occurrence after this instant fires; an occurrence exactly at it still does. Once the next
    /// occurrence lies past it, the definition stops by itself.
    /// </summary>
    public DateTimeOffset? EndAt { get; init; }

    /// <summary>
    /// How many scheduled runs the definition makes before it stops by itself. Manual triggers and
    /// skipped occurrences do not count. Must be at least 1.
    /// </summary>
    public int? MaxRuns { get; init; }
}
