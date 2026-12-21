namespace Warp.Core;

/// <summary>
/// How a recurring job's schedule is read and when it ends. Pass to
/// <see cref="IRecurringJobPublisher.AddOrUpdateRecurringJob{T}"/>; every member is optional, and a
/// definition registered without options keeps the defaults (UTC, <see cref="MissedRunPolicy.RunOnce"/>,
/// no end).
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

    /// <summary>What the scheduler does with occurrences that fell due while it was not running.</summary>
    public MissedRunPolicy MissedRuns { get; init; } = MissedRunPolicy.RunOnce;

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

/// <summary>
/// What the scheduler does with a recurring job's occurrences that fell due while no scheduler was
/// running (downtime), or while the previous run was still in progress.
/// </summary>
public enum MissedRunPolicy
{
    /// <summary>All the missed occurrences together make one run, as soon as the scheduler sees them. The default.</summary>
    RunOnce = 1,

    /// <summary>Every missed occurrence makes its own run (at most 100 per scheduler tick; the rest follow).</summary>
    RunAll = 2,

    /// <summary>
    /// Missed occurrences do not run; the definition waits for its next occurrence. An occurrence counts
    /// as missed when the scheduler finds it more than one minute late, or more than twice the scheduler
    /// interval late if that is longer.
    /// </summary>
    Skip = 3,
}
