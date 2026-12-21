using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Helper;
using Warp.Core.Notifications;
using Warp.Core.Services;

namespace Warp.Worker.Services;

/// <summary>
/// Polls recurring jobs and creates the next occurrence when due. Decouples scheduling
/// from execution — recurring jobs fire regardless of whether the previous execution
/// succeeded or failed, but never while a run of the definition is still alive (enqueued,
/// scheduled or processing).
/// <para>
/// A firing lands directly in <see cref="State.Enqueued"/>, so it must announce itself like every
/// other enqueue site (Publisher, MessageRouter, ScheduledJobActivation, the worker outbox): without
/// the <c>JobEnqueued</c> wake, an idle worker only finds the row on its next backoff poll — up to
/// <c>MaxPollingInterval</c> later, which <c>UseDatabasePush()</c> raises to 5 minutes precisely
/// because push is assumed to do the waking. The notifications are captured pre-save and dispatched
/// from <see cref="OnCommittedAsync"/> (§8.25): <see cref="ExecuteAsync"/> runs inside the server-task
/// host's lock transaction, so a dispatch there would wake workers onto rows that are not committed yet.
/// </para>
/// </summary>
internal sealed class RecurringJobScheduler<TContext> : IServerTask
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly TimeProvider _time;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly WarpServerConfiguration _configuration;
    private readonly ILogger<RecurringJobScheduler<TContext>> _logger;
    private List<Notification> _pendingNotifications = [];
    private List<(string? Name, int Count)> _pendingMissed = [];

    public RecurringJobScheduler(
        IWarpServerContext serverContext,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider time,
        IWarpNotificationTransport notificationTransport,
        ServerTaskSignals<TContext> signals,
        IOptions<WarpServerConfiguration> configuration,
        ILogger<RecurringJobScheduler<TContext>> logger)
    {
        _context = serverContext.Context;
        _time = time;
        _notificationTransport = notificationTransport;
        _signals = signals;
        _configuration = configuration.Value;
        _logger = logger;
    }

    public string Name => "RecurringJobScheduler";

    public string? LockKey => "warp:recurring-scheduler";

    public TimeSpan? DefaultInterval => _configuration.RecurringJobSchedulerInterval;

    public bool RerunImmediately => false;

    public async Task<string?> ExecuteAsync(CancellationToken ct)
    {
        var result = await ScheduleRecurringJobsAsync(ct);

        // Both numbers, always, once anything happened: a skip is not a scheduled job, and reporting
        // it as one made a purely disabled definition read as "Scheduled 1 recurring jobs" in the
        // server-task history — the same false signal the dashboard's Last Execution column had.
        if (result.Scheduled == 0 && result.Skipped == 0 && result.Missed == 0)
        {
            return null;
        }

        var message = $"Scheduled {result.Scheduled} recurring jobs, skipped {result.Skipped} disabled";

        return result.Missed == 0 ? message : $"{message}, skipped missed runs of {result.Missed}";
    }

    // Post-commit (§8.25): the firings buffered by ScheduleRecurringJobsAsync are durable by the time the
    // host calls this, so the wake can't race ahead of the rows it announces. CancellationToken.None because
    // a shutdown mid-iteration still leaves the jobs committed — another server's dispatcher should hear
    // about them rather than wait out its own backoff.
    public async Task OnCommittedAsync(CancellationToken ct)
    {
        // Logged after the commit, so a pass that rolled back (another server's save won) reports nothing.
        foreach (var (name, count) in _pendingMissed)
        {
            LogMissed(name, count);
        }

        _pendingMissed = [];

        if (_pendingNotifications.Count == 0)
        {
            return;
        }

        var notifications = _pendingNotifications;
        _pendingNotifications = [];

        await NotificationDispatch.DispatchAsync(notifications, _signals, _notificationTransport, CancellationToken.None);
    }

    internal async Task<(int Scheduled, int Skipped, int Missed)> ScheduleRecurringJobsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var scheduled = 0;
        var skipped = 0;
        var missed = 0;
        _pendingMissed = [];

        var recurringJobs = await _context.Set<RecurringJob>()
            .Where(x => x.NextExecution != null && x.NextExecution <= now)
            .ToListAsync(ct);

        var visits = recurringJobs
            .Select(x => (Definition: x, Zone: FindZone(x)))
            .Where(x => x.Zone is not null)
            .Select(x => VisitOf(x.Definition, x.Zone!, now))
            .ToList();

        // One run alive at a time, asked once for the whole pass (two reads, whatever the number of due
        // definitions), and only for the definitions that have an occurrence to fire.
        var withARunAlive = await RecurringJobRuns.WithARunAliveAsync(
            _context,
            [.. visits.Where(x => x.Due.OnTime is not null).Select(x => x.Definition.Id)],
            ct);

        foreach (var (recurringJob, zone, cron, due) in visits)
        {
            if (recurringJob.DisabledAt != null)
            {
                _context.Set<RecurringJobLog>().Add(new RecurringJobLog
                {
                    RecurringJobId = recurringJob.Id,
                    Skipped = true,
                    CreatedAt = now,
                });

                // LastExecution is deliberately NOT advanced here: it names the last occurrence that
                // actually ran, and a skip ran nothing. Advancing it made a disabled definition read as
                // if it were still firing on the dashboard (the reported bug) while AttachLastRun
                // (which filters !Skipped) correctly showed no last run beside it.
                //
                // NextExecution IS advanced, so the skip cadence stays cron-paced. Freezing it would
                // leave the row permanently due and write one skip log per scheduler tick instead of
                // one per occurrence. The dashboard hides it while disabled rather than relying on
                // this column standing still.
                recurringJob.NextExecution = RecurringSchedule.Next(cron, now, zone, recurringJob);
                skipped++;

                continue;
            }

            var missedRuns = due.Missed;

            // A live run holds back only the job. The occurrence stays pending while it is on time and is
            // skipped once past the window; missed occurrences and the end are recorded meanwhile. A fired
            // run changes the definition, so its Version is claimed in this save: a trigger or another
            // pass that read the same definition fails its own save.
            var held = due.OnTime is not null && withARunAlive.Contains(recurringJob.Id);

            if (due.OnTime is { } occurrence && !held)
            {
                Fire(recurringJob, occurrence, now);
                scheduled++;

                // The next occurrence is worked out from now, so on-time occurrences after the one fired
                // are passed over: missed, never run one behind another.
                missedRuns += CountOccurrences(cron, zone, recurringJob, occurrence, now);
            }

            if (missedRuns > 0)
            {
                // One row for the occurrences dropped this tick, not one per occurrence: a long downtime
                // on a frequent cron would otherwise write thousands.
                _context.Set<RecurringJobLog>().Add(new RecurringJobLog
                {
                    RecurringJobId = recurringJob.Id,
                    Skipped = true,
                    CreatedAt = now,
                });
                _pendingMissed.Add((recurringJob.Name, missedRuns));
                missed++;
            }

            recurringJob.NextExecution = held ? due.OnTime : RecurringSchedule.Next(cron, now, zone, recurringJob);
        }

        // A skip still mutates rows (the Skipped log plus the advanced NextExecution), and so does a
        // definition that ended, so any visit opens the save.
        if (recurringJobs.Count > 0)
        {
            // Capture before the save — CapturePending reads Added Job entries off the change tracker, and
            // SaveChanges flips them to Unchanged. Same helper the other enqueue sites use, so queue
            // normalisation (null/empty → "default") and per-queue deduplication are identical here.
            _pendingNotifications = NotificationDispatch.CapturePending(_context);

            await _context.SaveChangesAsync(ct);
        }

        return (scheduled, skipped, missed);
    }

    private Visit VisitOf(RecurringJob definition, TimeZoneInfo zone, DateTime now)
    {
        var cron = WarpCron.Parse(definition.Cron!);
        var due = definition.DisabledAt == null ? DueOccurrence(definition, cron, zone, now, OnTimeWindow()) : (null, 0);

        return new Visit(definition, zone, cron, due);
    }

    // The occurrence to fire this tick, if one is on time, and how many due occurrences were missed.
    // NextExecution is the first due occurrence. A missed one never runs: one run of a definition is
    // alive at a time, and a catch-up run would stand beside or right behind the one on time.
    private static (DateTime? OnTime, int Missed) DueOccurrence(RecurringJob recurringJob, CronExpression cron, TimeZoneInfo zone, DateTime now, TimeSpan onTimeWindow)
    {
        var first = RecurringSchedule.Bounded(recurringJob.NextExecution, recurringJob);

        if (first is null)
        {
            return (null, 0);
        }

        var onTimeFrom = now - onTimeWindow;

        if (first >= onTimeFrom)
        {
            return (first, 0);
        }

        // The first due occurrence was missed; a later one may still be on time.
        var onTime = RecurringSchedule.Bounded(cron.GetNextOccurrence(onTimeFrom, zone, inclusive: true), recurringJob);
        var missedUntil = onTime is { } next && next <= now ? next : now;
        var missed = cron.GetOccurrences(first.Value, missedUntil, zone, fromInclusive: true, toInclusive: false)
            .TakeWhile(x => recurringJob.EndAt is null || x <= recurringJob.EndAt)
            .Take(RecurringJobSchedulerConstants.MaxCountedMissedRuns)
            .Count();

        return (onTime <= now ? onTime : null, missed);
    }

    // Occurrences after the one fired, up to and including now: RecurringSchedule.Next steps over them.
    // None once that run was the last of MaxRuns: the definition has ended, nothing after it was missed.
    private static int CountOccurrences(CronExpression cron, TimeZoneInfo zone, RecurringJob recurringJob, DateTime fired, DateTime now) =>
        RecurringSchedule.HasRunOut(recurringJob) ? 0 : cron.GetOccurrences(fired, now, zone, fromInclusive: false, toInclusive: true)
            .TakeWhile(x => recurringJob.EndAt is null || x <= recurringJob.EndAt)
            .Take(RecurringJobSchedulerConstants.MaxCountedMissedRuns)
            .Count();

    // How late an occurrence can be found and still run: two scheduler intervals, and never under a
    // minute. Not a grace for downtime, the margin that keeps a run alive while a server IS up: a pass
    // that starts just before an occurrence finds it one interval later, and a pass delayed by its own
    // work or by the lease moving to another server (15 to 30 s by default) plus the next tick adds more.
    private TimeSpan OnTimeWindow()
    {
        var twoIntervals = (_configuration.RecurringJobSchedulerInterval ?? RecurringJobSchedulerConstants.DefaultInterval) * 2;

        return twoIntervals > RecurringJobSchedulerConstants.MinOnTimeWindow ? twoIntervals : RecurringJobSchedulerConstants.MinOnTimeWindow;
    }

    // Name and count only: a definition's payload may hold user data (rule 1.2).
    private void LogMissed(string? name, int missed)
    {
        if (missed >= RecurringJobSchedulerConstants.MaxCountedMissedRuns)
        {
            _logger.LogWarning("Recurring job {RecurringJobName} skipped {MissedRuns} or more runs whose time had passed: no scheduler ran then, or the previous run was still alive.", name, missed);

            return;
        }

        _logger.LogWarning("Recurring job {RecurringJobName} skipped {MissedRuns} runs whose time had passed: no scheduler ran then, or the previous run was still alive.", name, missed);
    }

    // Null when the stored zone is not on this server (a definition registered on another OS, say):
    // the definition is left due, so it fires on a server that has the zone, and the error says why.
    private TimeZoneInfo? FindZone(RecurringJob recurringJob)
    {
        try
        {
            return RecurringSchedule.Zone(recurringJob.TimeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Recurring job {RecurringJobId} is not scheduled: time zone {TimeZoneId} is not found on this server.", recurringJob.Id, recurringJob.TimeZoneId);

            return null;
        }
    }

    private void Fire(RecurringJob recurringJob, DateTime occurrence, DateTime now)
    {
        var newJob = JobHelper.CreateJob(
            message: recurringJob.Message!,
            type: recurringJob.Type!,
            scheduleTime: now,
            queue: recurringJob.Queue,
            parentId: null,
            state: State.Enqueued,
            now: now);

        // This path bypasses Publisher, so root the trace here: each firing is its own
        // unit of work and gets a fresh trace (mirrors Publisher's root fallback).
        newJob.TraceId = newJob.Id;

        // Application (§ multi-app observability) is intentionally left null: a recurring definition
        // carries no owning application, so a firing has no publishing app to inherit. Recurring-job
        // firings are therefore unattributed until this is revisited.
        _context.Set<Job>().Add(newJob);
        _context.Set<JobLog>().Add(new JobLog
        {
            JobId = newJob.Id,
            EventType = JobLogEventTypes.Created,
            Timestamp = now,
            Level = "Information",
            Message = $"Job {newJob.Id} created for recurring job {recurringJob.Id}",
        });
        _context.Set<RecurringJobLog>().Add(new RecurringJobLog
        {
            RecurringJobId = recurringJob.Id,
            JobId = newJob.Id,
            CreatedAt = now,
        });

        recurringJob.LastExecution = occurrence;
        recurringJob.RunCount++;
    }

    // A due definition as this pass sees it: its zone, its cron and, when it is enabled, the occurrence to
    // fire and how many were missed. Worked out before the one alive check of the pass.
    private readonly record struct Visit(RecurringJob Definition, TimeZoneInfo Zone, CronExpression Cron, (DateTime? OnTime, int Missed) Due);
}

file static class RecurringJobSchedulerConstants
{
    // The missed runs counted for the Warning: counting a per-second cron after a long downtime would
    // walk every occurrence.
    public const int MaxCountedMissedRuns = 10_000;

    // The scheduler's default interval, for the on-time window of a server whose scheduler is switched off.
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan MinOnTimeWindow = TimeSpan.FromMinutes(1);
}
