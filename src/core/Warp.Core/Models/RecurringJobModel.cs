using Warp.Core.Enums;

namespace Warp.Core.Models;

public class RecurringJobModel
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Cron { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public DateTime? NextExecution { get; set; }

    // The scheduler's own bookkeeping: the cron occurrence it last fired. A manual trigger never moves
    // it, so it is NOT "when this last ran" — that is LastRunAt below, which the dashboard shows.
    public DateTime? LastExecution { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? DisabledAt { get; set; }

    // The time zone id the cron is read in; null is UTC.
    public string? TimeZone { get; set; }

    public MissedRunPolicy MissedRuns { get; set; } = MissedRunPolicy.RunOnce;

    public DateTime? EndAt { get; set; }

    public int? MaxRuns { get; set; }

    // Scheduled runs so far; manual triggers and skips are not counted.
    public int RunCount { get; set; }

    // Last run = the newest non-skipped firing, scheduled or triggered manually. Every LastRun* field
    // and LastJobId / LastState describe that one RecurringJobLog row, so the time, the outcome and
    // the link can never be about different runs. HasLastRun distinguishes "never actually fired" from
    // "fired, but the job row has since been cleaned up" — the latter leaves LastJobId null, because
    // deleting a Job sets RecurringJobLog.JobId to null (DeleteBehavior.SetNull).
    public bool HasLastRun { get; set; }

    // When the last run was started (RecurringJobLog.CreatedAt). Null without a last run.
    public DateTime? LastRunAt { get; set; }

    public Guid? LastJobId { get; set; }

    // The outcome, live from the Job row while it exists and otherwise from the outcome
    // ExpirationCleanup stamped onto the audit row before deleting it (RecurringJobLog.FinalState).
    // Null only when the run predates that stamping or was swept by a pre-upgrade deployment.
    public State? LastState { get; set; }

    // True when LastState comes from the stamp rather than a live Job row: the outcome is known but
    // there is no job detail page to open. Lets the dashboard say "Completed (cleaned up)" instead of
    // dropping the result entirely, and keeps it from linking into a 404.
    public bool LastRunCleanedUp { get; set; }
}

public sealed class RecurringJobDetailModel : RecurringJobModel
{
    public string? Message { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
