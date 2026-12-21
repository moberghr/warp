using System.Text.Json;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Handlers;
using Warp.Core.Helper;

namespace Warp.Core;

public interface IRecurringJobPublisher
{
    /// <summary>
    /// Registers or updates a recurring job definition, keyed on <paramref name="name"/> — the
    /// identity <see cref="Warp.Core.Services.IRecurringJobService"/> triggers/enables/deletes by.
    /// The name is trimmed and must be non-empty and at most 200 characters. Does not create job
    /// instances — that is handled by <c>RecurringJobScheduler</c>. Acquires a distributed lock on
    /// the job name and saves changes immediately (callers should NOT call SaveChanges after this
    /// method).
    /// <para>
    /// <paramref name="options"/> sets the time zone the cron is read in, what happens to occurrences
    /// missed while no scheduler ran, and when the definition ends; <c>null</c> keeps the defaults
    /// (UTC, <see cref="MissedRunPolicy.RunOnce"/>, no end). Re-registering with the same cron and time
    /// zone keeps a pending occurrence, so registering on every start does not drop missed runs, and
    /// keeps the run count, so a definition that reached <see cref="RecurringJobOptions.MaxRuns"/> stays ended.
    /// </para>
    /// </summary>
    Task AddOrUpdateRecurringJob<T>(T message, string name, string cron, RecurringJobOptions? options = null)
        where T : class, IJob;
}

file static class RecurringJobPublisherConstants
{
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);
}

internal sealed class RecurringJobPublisher<TContext> : IRecurringJobPublisher
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly IWarpLockProvider _lockProvider;

    public RecurringJobPublisher(TContext context, TimeProvider timeProvider, IWarpLockProvider lockProvider)
    {
        _context = context;
        _timeProvider = timeProvider;
        _lockProvider = lockProvider;
    }

    public async Task AddOrUpdateRecurringJob<T>(T message, string name, string cron, RecurringJobOptions? options = null)
        where T : class, IJob
    {
        var jobName = RecurringJobName.Normalize(name);
        var cronExpression = ParseCronExpression(cron);
        options ??= new RecurringJobOptions();
        var timeZoneId = ValidateOptions(options);

        var handle = await _lockProvider.TryAcquireAsync($"warp:recurring:{jobName}", RecurringJobPublisherConstants.LockTimeout, CancellationToken.None)
            ?? throw new TimeoutException($"Could not acquire lock for recurring job '{jobName}' within {RecurringJobPublisherConstants.LockTimeout.TotalSeconds}s.");

        await using (handle)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var jobMessage = JsonSerializer.Serialize(message);
            var jobType = message.GetType().AssemblyQualifiedName!;

            var recurringJob = await _context.Set<RecurringJob>()
                .Where(x => x.Name == jobName)
                .FirstOrDefaultAsync();

            // An unchanged schedule keeps its pending occurrence: an app that registers on every start
            // would otherwise move an occurrence missed during its downtime past now, and the scheduler
            // could never apply the missed-run policy to it.
            var pending = recurringJob is { NextExecution: not null }
                && string.Equals(recurringJob.Cron, cron, StringComparison.Ordinal)
                && string.Equals(recurringJob.TimeZoneId, timeZoneId, StringComparison.Ordinal)
                    ? recurringJob.NextExecution
                    : null;

            var isNew = recurringJob == null;
            recurringJob ??= new RecurringJob
            {
                Name = jobName,
                CreatedAt = now,
            };

            recurringJob.UpdatedAt = isNew ? null : now;
            recurringJob.Cron = cron;
            recurringJob.Message = jobMessage;
            recurringJob.Type = jobType;
            recurringJob.TimeZoneId = timeZoneId;
            recurringJob.MissedRuns = options.MissedRuns;
            recurringJob.EndAt = options.EndAt?.UtcDateTime;
            recurringJob.MaxRuns = options.MaxRuns;
            recurringJob.NextExecution = pending is null
                ? RecurringSchedule.Next(cronExpression, now, RecurringSchedule.Zone(timeZoneId), recurringJob)
                : RecurringSchedule.Bounded(pending, recurringJob);

            if (isNew)
            {
                await _context.Set<RecurringJob>().AddAsync(recurringJob);
            }

            await _context.SaveChangesAsync();
        }
    }

    // Returns the time zone id to store: null for UTC.
    private static string? ValidateOptions(RecurringJobOptions options)
    {
        if (!Enum.IsDefined(options.MissedRuns))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MissedRuns, "Unknown missed-run policy.");
        }

        if (options.MaxRuns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxRuns, "MaxRuns must be at least 1.");
        }

        if (options.TimeZone is null)
        {
            return null;
        }

        // The scheduler finds the zone again by its id, so a zone it cannot find is refused here.
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone.Id).Id;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException($"Time zone '{options.TimeZone.Id}' is not a system time zone.", nameof(options), ex);
        }
    }

    private static CronExpression ParseCronExpression(string cronExpression)
    {
        try
        {
            return WarpCron.Parse(cronExpression);
        }
        catch (Exception ex)
        {
            throw new ArgumentException(
                "CRON expression is invalid. Please see the inner exception for details.",
                nameof(cronExpression),
                ex);
        }
    }
}
