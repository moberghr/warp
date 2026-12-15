namespace Warp.Core.Enums;

/// <summary>
/// What started a recurring job's firing: its cron schedule (<c>RecurringJobScheduler</c>, a skipped
/// occurrence included) or an explicit <c>IRecurringJobService.TriggerRecurringJob</c> call (the
/// dashboard's Trigger button, the API, application code). Stored on <c>RecurringJobLog.TriggeredBy</c>.
/// Values from 1 (§8.11).
/// </summary>
public enum RecurringJobTrigger
{
    /// <summary>The scheduler fired the definition because its cron occurrence was due.</summary>
    Schedule = 1,

    /// <summary>Someone called <c>TriggerRecurringJob</c>; the cron schedule played no part.</summary>
    Manual = 2,
}
