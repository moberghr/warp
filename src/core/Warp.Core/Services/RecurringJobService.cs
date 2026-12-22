using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Helper;
using Warp.Core.Models;
using Warp.Core.Notifications;

namespace Warp.Core.Services;

/// <summary>
/// Reads and operates on recurring job definitions. Every single-definition method keys on the
/// <c>name</c> the definition was registered under (<see cref="IRecurringJobPublisher.AddOrUpdateRecurringJob{T}(T, string, string, RecurringJobOptions)"/>)
/// — the identity a caller already holds, unique-indexed, and stable across a delete-and-re-register
/// (the surrogate <c>Id</c> is not). Names are trimmed before lookup, so they match however the
/// caller spaced them. A name no definition matches throws <see cref="ArgumentException"/> from the
/// command methods and reads as "not found" (null / empty page) from the queries.
/// </summary>
public interface IRecurringJobService
{
    Task<PagedList<RecurringJobModel>> GetRecurringJobs(BaseListRequest request);

    Task<RecurringJobDetailModel?> GetRecurringJob(string name);

    Task<PagedList<RecurringJobHistoryModel>> GetRecurringJobHistory(string name, BaseListRequest request);

    /// <summary>
    /// Runs the recurring job now, outside its schedule. Refused with
    /// <see cref="RecurringJobRunInProgressException"/> while a run of it is still alive (enqueued,
    /// scheduled or processing): one run of a recurring job is alive at a time.
    /// </summary>
    Task TriggerRecurringJob(string name);

    Task DeleteRecurringJob(string name);

    Task EnableRecurringJob(string name);

    Task DisableRecurringJob(string name);
}

internal sealed class RecurringJobService<TContext> : IRecurringJobService
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly ServerTaskSignals<TContext> _signals;

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal RecurringJobService(DbContext context, TimeProvider timeProvider, IWarpNotificationTransport notificationTransport, ServerTaskSignals<TContext> signals)
    {
        _context = context;
        _timeProvider = timeProvider;
        _notificationTransport = notificationTransport;
        _signals = signals;
    }

    public async Task<PagedList<RecurringJobModel>> GetRecurringJobs(BaseListRequest request)
    {
        // Ended definitions (no next run) last on every provider: the providers disagree on where a
        // null sorts.
        var page = await _context.Set<RecurringJob>()
            .OrderBy(x => x.NextExecution == null)
            .ThenBy(x => x.NextExecution)
            .ThenBy(x => x.Name)
            .Select(x => new RecurringJobModel
            {
                Id = x.Id,
                Name = x.Name!,
                Cron = x.Cron!,
                Type = x.Type!,
                NextExecution = x.NextExecution,
                LastExecution = x.LastExecution,
                CreatedAt = x.CreatedAt,
                DisabledAt = x.DisabledAt,
                TimeZone = x.TimeZoneId,
                EndAt = x.EndAt,
                MaxRuns = x.MaxRuns,
                RunCount = x.RunCount,
            })
            .ToPagedListAsync(request);

        await AttachLastRun(page.Items);

        return page;
    }

    public async Task<RecurringJobDetailModel?> GetRecurringJob(string name)
    {
        var jobName = RecurringJobName.Normalize(name);

        var detail = await _context.Set<RecurringJob>()
            .Where(x => x.Name == jobName)
            .Select(x => new RecurringJobDetailModel
            {
                Id = x.Id,
                Name = x.Name!,
                Cron = x.Cron!,
                Type = x.Type!,
                Message = x.Message,
                NextExecution = x.NextExecution,
                LastExecution = x.LastExecution,
                CreatedAt = x.CreatedAt,
                UpdatedAt = x.UpdatedAt,
                DisabledAt = x.DisabledAt,
                TimeZone = x.TimeZoneId,
                EndAt = x.EndAt,
                MaxRuns = x.MaxRuns,
                RunCount = x.RunCount,
            })
            .FirstOrDefaultAsync();

        if (detail is null)
        {
            return null;
        }

        // The same last run the list reports, so the two pages cannot disagree about it.
        await AttachLastRun([detail]);

        return detail;
    }

    public async Task<PagedList<RecurringJobHistoryModel>> GetRecurringJobHistory(string name, BaseListRequest request)
    {
        var jobName = RecurringJobName.Normalize(name);

        // Two-step over the name (§5.2): RecurringJobLog carries no navigation back to its
        // definition, so resolve the surrogate key the log rows are indexed on first.
        var id = await _context.Set<RecurringJob>()
            .Where(x => x.Name == jobName)
            .Select(x => (int?)x.Id)
            .FirstOrDefaultAsync();

        if (id is null)
        {
            return new PagedList<RecurringJobHistoryModel>(0, [], 0);
        }

        return await _context.Set<RecurringJobLog>()
            .Where(l => l.RecurringJobId == id)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => new RecurringJobHistoryModel
            {
                JobId = l.JobId,
                CreatedAt = l.CreatedAt,
                JobExists = l.Job != null,
                Type = l.Job != null ? l.Job.Type : null,
                CurrentState = l.Job != null ? l.Job.CurrentState : l.FinalState,
                Skipped = l.Skipped,
            })
            .ToPagedListAsync(request);
    }

    public async Task TriggerRecurringJob(string name) =>
        await ClaimingSaveAsync(name, StageTriggerAsync, save: () => EnqueueNotifyingSave.SaveChangesAsync(_context, _signals, _notificationTransport, CancellationToken.None));

    public async Task DeleteRecurringJob(string name) =>
        await ClaimingSaveAsync(name, recurringJob => _context.Set<RecurringJob>().Remove(recurringJob));

    public async Task EnableRecurringJob(string name) =>
        await ClaimingSaveAsync(name, recurringJob => recurringJob.DisabledAt = null);

    public async Task DisableRecurringJob(string name) =>
        await ClaimingSaveAsync(name, recurringJob => recurringJob.DisabledAt = _timeProvider.GetUtcNow().UtcDateTime);

    private async Task StageTriggerAsync(RecurringJob recurringJob)
    {
        if (await RecurringJobRuns.AnyAliveAsync(_context, recurringJob.Id, CancellationToken.None))
        {
            throw new RecurringJobRunInProgressException();
        }

        StageRun(recurringJob);

        // Claims the definition: the save matches the Version read before the check, so a trigger or a
        // scheduler pass that read the same definition and saved first makes this save fail, and the
        // next attempt sees its run alive.
        recurringJob.Version = Guid.NewGuid();
    }

    private Task ClaimingSaveAsync(string name, Action<RecurringJob> stage) =>
        ClaimingSaveAsync(
            name,
            recurringJob =>
            {
                stage(recurringJob);

                return Task.CompletedTask;
            },
            save: () => _context.SaveChangesAsync());

    // Every command saves the definition it read, and the save carries the Version read with it: a
    // scheduler pass, a trigger, a requeue of a run or a registration that changed the definition
    // meanwhile makes the save fail. The command then reads the definition again on an empty change
    // tracker and applies itself once more, so its intent wins over the other writer's (a disable that
    // overlaps a firing ends disabled). The last attempt's conflict is not caught, so the loop never
    // ends without a save or a throw.
    private async Task ClaimingSaveAsync(string name, Func<RecurringJob, Task> stage, Func<Task> save)
    {
        for (var attempt = 1; attempt <= RecurringJobServiceConstants.SaveAttempts; attempt++)
        {
            var recurringJob = await LoadByName(name);
            await stage(recurringJob);

            try
            {
                await save();

                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < RecurringJobServiceConstants.SaveAttempts)
            {
                _context.ChangeTracker.Clear();
            }
        }
    }

    private void StageRun(RecurringJob recurringJob)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var job = new Job
        {
            Type = recurringJob.Type,
            Message = recurringJob.Message,
            CreateTime = now,
            ScheduleTime = now,
            CurrentState = State.Enqueued,
            Queue = recurringJob.Queue,
        };

        _context.Set<Job>().Add(job);
        _context.Set<JobLog>().Add(new JobLog
        {
            JobId = job.Id,
            EventType = JobLogEventTypes.Created,
            Timestamp = now,
            Level = "Information",
            Message = $"Job {job.Id} was created by a manual trigger of recurring job {recurringJob.Id}",
        });

        // RecurringJob.LastExecution is deliberately left alone: it is the scheduler's record of the
        // cron occurrence it last fired. The read side takes "last run" from this log row.
        _context.Set<RecurringJobLog>().Add(new RecurringJobLog
        {
            RecurringJobId = recurringJob.Id,
            JobId = job.Id,
            CreatedAt = now,
        });
    }

    // Tracked load for the four command methods — they all mutate or remove the row, so this is the
    // one place that loads a full entity rather than a projection (§5.3).
    private async Task<RecurringJob> LoadByName(string name)
    {
        var jobName = RecurringJobName.Normalize(name);

        return await _context.Set<RecurringJob>()
            .Where(x => x.Name == jobName)
            .FirstOrDefaultAsync()
            ?? throw new ArgumentException($"Recurring job '{jobName}' not found.", nameof(name));
    }

    // Two-step fetch over the page's definitions (§5.2 — no Set<> subquery inside a projection):
    // newest non-skipped log id per definition, then those rows joined to their job via the nav property.
    // Every last-run field comes from that ONE row — the time too, not RecurringJob.LastExecution,
    // which only the scheduler advances and so knows nothing about a manual trigger.
    private async Task AttachLastRun(List<RecurringJobModel> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        var ids = items.ConvertAll(x => x.Id);

        var latestLogIds = await _context.Set<RecurringJobLog>()
            .Where(x => ids.Contains(x.RecurringJobId))
            .Where(x => !x.Skipped)
            .GroupBy(x => x.RecurringJobId)
            .Select(x => x.Max(y => y.Id))
            .ToListAsync();

        var runs = await _context.Set<RecurringJobLog>()
            .Where(x => latestLogIds.Contains(x.Id))
            .Select(x =>
                new
                {
                    x.RecurringJobId,
                    x.JobId,
                    x.CreatedAt,

                    // Live state while the Job row is there, otherwise the outcome stamped onto the
                    // audit row when it was swept — so a low-frequency definition keeps its result.
                    State = x.Job != null ? x.Job.CurrentState : x.FinalState,
                    CleanedUp = x.Job == null,
                })
            .ToListAsync();

        var byDefinition = runs.ToDictionary(x => x.RecurringJobId);

        foreach (var item in items)
        {
            if (!byDefinition.TryGetValue(item.Id, out var run))
            {
                continue;
            }

            item.HasLastRun = true;
            item.LastRunAt = run.CreatedAt;
            item.LastJobId = run.JobId;
            item.LastState = run.State;
            item.LastRunCleanedUp = run.CleanedUp;
        }
    }
}

file static class RecurringJobServiceConstants
{
    // A command that lost its claim on the definition to another writer reads again; one that keeps
    // losing gives up and surfaces the conflict.
    public const int SaveAttempts = 3;
}
