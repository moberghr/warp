using System.ComponentModel.DataAnnotations;
using Warp.Core.Interfaces;

namespace Warp.Core.Data.Entities;

public class RecurringJob : IConcurrencyToken
{
    public int Id { get; set; }

    public string? Name { get; set; }

    public string? Type { get; set; }

    public string? Message { get; set; }

    public string? Cron { get; set; }

    public string Queue { get; set; } = WarpQueues.Default;

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public DateTime? NextExecution { get; set; }

    public DateTime? LastExecution { get; set; }

    public DateTime? DisabledAt { get; set; }

    // The system time zone id the cron expression is read in; null reads it in UTC.
    public string? TimeZoneId { get; set; }

    // Null on rows registered before the policy existed: read as RunOnce, what they always did.
    public MissedRunPolicy? MissedRuns { get; set; }

    // No occurrence after this instant (UTC) fires.
    public DateTime? EndAt { get; set; }

    public int? MaxRuns { get; set; }

    // Scheduled runs made so far (manual triggers and skips excluded). Kept across re-registration,
    // so an app that registers on every start does not restart a definition that already ended.
    public int RunCount { get; set; }

    [ConcurrencyCheck]
    public Guid Version { get; set; }
}
