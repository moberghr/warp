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
    /// method). The definition reads its cron in UTC and does not end; see the overload with
    /// <see cref="RecurringJobOptions"/> to change either.
    /// </summary>
    Task AddOrUpdateRecurringJob<T>(T message, string name, string cron)
        where T : class, IJob;

    /// <summary>
    /// Registers or updates a recurring job definition, as the overload without options does.
    /// <para>
    /// <paramref name="options"/> sets the time zone the cron is read in and when the definition ends;
    /// <c>null</c> keeps the defaults (UTC, no end). Re-registering with the same cron and time zone
    /// keeps a pending occurrence, so registering on every start does not move an occurrence that is
    /// due but not yet scheduled past now, and keeps the run count, so a definition that reached <see cref="RecurringJobOptions.MaxRuns"/> stays ended.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Has a default implementation so that an implementation written before this member existed keeps
    /// compiling: with <c>null</c> options it calls the overload without options, and with options it
    /// throws <see cref="NotSupportedException"/>.
    /// </remarks>
    Task AddOrUpdateRecurringJob<T>(T message, string name, string cron, RecurringJobOptions? options)
        where T : class, IJob =>
        options is null
            ? AddOrUpdateRecurringJob(message, name, cron)
            : throw new NotSupportedException("This IRecurringJobPublisher does not support RecurringJobOptions.");
}

file static class RecurringJobPublisherConstants
{
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);

    // A scheduler pass or a trigger that commits between registration's read and its save claims the
    // definition's Version first; registration reads again. Each attempt needs another such commit in
    // that moment, so three is plenty.
    public const int SaveAttempts = 3;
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

    public Task AddOrUpdateRecurringJob<T>(T message, string name, string cron)
        where T : class, IJob =>
        AddOrUpdateRecurringJob(message, name, cron, options: null);

    public async Task AddOrUpdateRecurringJob<T>(T message, string name, string cron, RecurringJobOptions? options)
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
            var registration = new Registration(jobName, cron, cronExpression, timeZoneId, options, JsonSerializer.Serialize(message), message.GetType().AssemblyQualifiedName!);

            // The last attempt's conflict is not caught, so the loop never ends without a save or a throw.
            for (var attempt = 1; attempt <= RecurringJobPublisherConstants.SaveAttempts; attempt++)
            {
                try
                {
                    await SaveAsync(registration);

                    return;
                }
                catch (DbUpdateConcurrencyException ex) when (attempt < RecurringJobPublisherConstants.SaveAttempts && IsThisDefinitionOnly(ex, jobName))
                {
                    // Only the definition is let go and read again: the context may be the application's,
                    // and its other pending changes are saved with the next attempt as they would have been.
                    // A conflict on anything else is the application's to handle, so it is never retried.
                    foreach (var entry in ex.Entries)
                    {
                        entry.State = EntityState.Detached;
                    }
                }
            }
        }
    }

    private async Task SaveAsync(Registration registration)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var recurringJob = await _context.Set<RecurringJob>()
            .Where(x => x.Name == registration.Name)
            .FirstOrDefaultAsync();

        // An unchanged schedule keeps its pending occurrence: an app that restarts just after a due
        // time registers before the scheduler's first pass, and recomputing from now would move that
        // occurrence past now even when the pass still finds it on time. One found too late is
        // skipped by the scheduler, with its history row.
        var pending = recurringJob is { NextExecution: not null }
            && string.Equals(recurringJob.Cron, registration.Cron, StringComparison.Ordinal)
            && string.Equals(recurringJob.TimeZoneId, registration.TimeZoneId, StringComparison.Ordinal)
                ? recurringJob.NextExecution
                : null;

        var isNew = recurringJob == null;
        recurringJob ??= new RecurringJob
        {
            Name = registration.Name,
            CreatedAt = now,
        };

        recurringJob.UpdatedAt = isNew ? null : now;
        recurringJob.Cron = registration.Cron;
        recurringJob.Message = registration.Message;
        recurringJob.Type = registration.Type;
        recurringJob.TimeZoneId = registration.TimeZoneId;
        recurringJob.EndAt = registration.Options.EndAt?.UtcDateTime;
        recurringJob.MaxRuns = registration.Options.MaxRuns;
        recurringJob.NextExecution = pending is null
            ? RecurringSchedule.Next(registration.CronExpression, now, RecurringSchedule.Zone(registration.TimeZoneId), recurringJob)
            : RecurringSchedule.Bounded(pending, recurringJob);

        if (isNew)
        {
            await _context.Set<RecurringJob>().AddAsync(recurringJob);
        }

        await _context.SaveChangesAsync();
    }

    private static bool IsThisDefinitionOnly(DbUpdateConcurrencyException ex, string jobName) =>
        ex.Entries.Count > 0
        && ex.Entries.All(x => x.Entity is RecurringJob definition && string.Equals(definition.Name, jobName, StringComparison.Ordinal));

    // Returns the time zone id to store: null for UTC.
    private static string? ValidateOptions(RecurringJobOptions options)
    {
        if (options.MaxRuns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxRuns, "MaxRuns must be at least 1.");
        }

        if (options.TimeZone is null)
        {
            return null;
        }

        // The scheduler finds the zone again by its id, so a zone it cannot find is refused here, and so is
        // a custom zone that reuses a system id with other rules: only the id is stored, so its own rules
        // would be replaced by the system zone's without a word. A zone with UTC's rules is stored as the
        // default is (null): an explicit UTC must not read as a zone change on re-registration, which would
        // drop a pending occurrence.
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone.Id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException($"Time zone '{options.TimeZone.Id}' is not a system time zone.", nameof(options), ex);
        }

        if (!zone.HasSameRules(options.TimeZone))
        {
            throw new ArgumentException($"Time zone '{options.TimeZone.Id}' has other rules than the system time zone with that id.", nameof(options));
        }

        return zone.HasSameRules(TimeZoneInfo.Utc) ? null : zone.Id;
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

    private sealed record Registration(string Name, string Cron, CronExpression CronExpression, string? TimeZoneId, RecurringJobOptions Options, string Message, string Type);
}
