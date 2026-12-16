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
    /// </summary>
    Task AddOrUpdateRecurringJob<T>(T message, string name, string cron)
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

    public async Task AddOrUpdateRecurringJob<T>(T message, string name, string cron)
        where T : class, IJob
    {
        var jobName = RecurringJobName.Normalize(name);
        var cronExpression = ParseCronExpression(cron);

        var handle = await _lockProvider.TryAcquireAsync($"warp:recurring:{jobName}", RecurringJobPublisherConstants.LockTimeout, CancellationToken.None)
            ?? throw new TimeoutException($"Could not acquire lock for recurring job '{jobName}' within {RecurringJobPublisherConstants.LockTimeout.TotalSeconds}s.");

        await using (handle)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var nextExecution = cronExpression.GetNextOccurrence(now);
            var jobMessage = JsonSerializer.Serialize(message);
            var jobType = message.GetType().AssemblyQualifiedName!;

            var recurringJob = await _context.Set<RecurringJob>()
                .Where(x => x.Name == jobName)
                .FirstOrDefaultAsync();

            if (recurringJob != null)
            {
                recurringJob.Cron = cron;
                recurringJob.Message = jobMessage;
                recurringJob.Type = jobType;
                recurringJob.UpdatedAt = now;
                recurringJob.NextExecution = nextExecution;
            }
            else
            {
                recurringJob = new RecurringJob
                {
                    Name = jobName,
                    Message = jobMessage,
                    Type = jobType,
                    Cron = cron,
                    CreatedAt = now,
                    NextExecution = nextExecution,
                };

                await _context.Set<RecurringJob>().AddAsync(recurringJob);
            }

            await _context.SaveChangesAsync();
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
