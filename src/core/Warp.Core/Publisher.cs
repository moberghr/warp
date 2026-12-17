using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.Notifications;

namespace Warp.Core;

/// <summary>
/// Persists jobs and messages to the Warp store via the calling scope's <c>DbContext</c>.
/// The publish methods only <em>stage</em> rows on the change tracker — nothing is committed (and
/// no worker can pick the work up) until <see cref="SaveChangesAsync"/> runs, which is what makes
/// the outbox pattern work: enqueue alongside your own entities and a single
/// <c>SaveChanges</c> either commits everything or nothing. All methods return the new job's id.
/// Resolved as a scoped service; inject <c>IPublisher</c>.
/// </summary>
public interface IPublisher
{
    /// <summary>Stages an <see cref="IMessage"/> on the default queue. The message fans out to all
    /// registered <c>IMessageHandler&lt;T&gt;</c> as independent child jobs once routed.</summary>
    /// <returns>The id of the created message job.</returns>
    Task<Guid> Publish<T>(T message)
        where T : class, IMessage;

    /// <summary>Stages an <see cref="IMessage"/> on the given queue (null = default queue).</summary>
    /// <returns>The id of the created message job.</returns>
    Task<Guid> Publish<T>(T message, string? queue)
        where T : class, IMessage;

    /// <summary>Stages an <see cref="IJob"/> for immediate execution on the default queue.</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Enqueue<T>(T job)
        where T : class, IJob;

    /// <summary>Stages an <see cref="IJob"/> for immediate execution on the given queue (null = default).</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Enqueue<T>(T job, string? queue)
        where T : class, IJob;

    /// <summary>Stages an <see cref="IJob"/> as a continuation of <paramref name="parentJobId"/> —
    /// it runs after the parent reaches a terminal state (subject to the parent's continuation options).</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Enqueue<T>(T job, Guid parentJobId)
        where T : class, IJob;

    /// <summary>Stages an <see cref="IJob"/> as a continuation of <paramref name="parentJobId"/> on the given queue.</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Enqueue<T>(T job, Guid parentJobId, string? queue)
        where T : class, IJob;

    /// <summary>Stages an <see cref="IJob"/> using a fully-specified <see cref="JobParameters"/>
    /// (schedule time, queue, parent id, ad-hoc metadata).</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Enqueue<T>(T job, JobParameters jobParameters)
        where T : class, IJob;

    /// <summary>Stages an <see cref="IJob"/> to become eligible for execution at
    /// <paramref name="scheduleTime"/> (UTC). It sits in <c>State.Scheduled</c> until then; a
    /// past time runs immediately.</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Schedule<T>(T job, DateTime scheduleTime)
        where T : class, IJob;

    /// <summary>Schedules an <see cref="IJob"/> for <paramref name="scheduleTime"/> (UTC) on the given queue.</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Schedule<T>(T job, DateTime scheduleTime, string? queue)
        where T : class, IJob;

    /// <summary>Schedules an <see cref="IJob"/> for <paramref name="scheduleTime"/> (UTC) as a continuation of <paramref name="parentJobId"/>.</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Schedule<T>(T job, DateTime scheduleTime, Guid parentJobId)
        where T : class, IJob;

    /// <summary>Schedules an <see cref="IJob"/> for <paramref name="scheduleTime"/> (UTC) as a continuation of <paramref name="parentJobId"/> on the given queue.</summary>
    /// <returns>The id of the created job.</returns>
    Task<Guid> Schedule<T>(T job, DateTime scheduleTime, Guid parentJobId, string? queue)
        where T : class, IJob;

    /// <summary>Commits all staged jobs/messages (and any other tracked changes on the scope's
    /// <c>DbContext</c>) in one transaction, then dispatches push notifications for what was saved.
    /// Nothing published becomes visible to workers until this completes.</summary>
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

internal sealed class Publisher<TContext> : IPublisher, IDisposable
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly WarpConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly JobStaging _staging;
    private bool _staged;
    private ILogger? _unsavedWarningLogger;

    public Publisher(TContext context, IOptions<WarpConfiguration> configuration, TimeProvider timeProvider, IServiceProvider serviceProvider, IWarpNotificationTransport notificationTransport, ServerTaskSignals<TContext> signals)
    {
        WarpModelGuard.EnsureWarpModelApplied(context);
        WarpModelGuard.EnsureWarpStorageContractOnce(context);

        _context = context;
        _configuration = configuration.Value;
        _serviceProvider = serviceProvider;
        _notificationTransport = notificationTransport;
        _signals = signals;
        _staging = new JobStaging(context, _configuration, timeProvider, serviceProvider, MarkStaged);
    }

    // --- IMessage: create Message-kind Job ---
    public async Task<Guid> Publish<T>(T message)
        where T : class, IMessage
    {
        return await CreateMessage(message);
    }

    public async Task<Guid> Publish<T>(T message, string? queue)
        where T : class, IMessage
    {
        return await CreateMessage(message, queue);
    }

    private Task<Guid> CreateMessage<T>(T message, string? queue = null)
        where T : class, IMessage
        => _staging.CreateMessage(message, queue);

    public async Task<Guid> Enqueue<T>(T job)
        where T : class, IJob
        => await CreateJob(job, null, null, null);

    public async Task<Guid> Enqueue<T>(T job, string? queue)
        where T : class, IJob
        => await CreateJob(job, null, queue, null);

    public async Task<Guid> Enqueue<T>(T job, Guid parentJobId)
        where T : class, IJob
        => await CreateJob(job, null, null, parentJobId);

    public async Task<Guid> Enqueue<T>(T job, Guid parentJobId, string? queue)
        where T : class, IJob
        => await CreateJob(job, null, queue, parentJobId);

    public async Task<Guid> Enqueue<T>(T job, JobParameters jobParameters)
        where T : class, IJob
        => await CreateJob(job, jobParameters.ScheduleTime, jobParameters.Queue, jobParameters.ParentId, jobParameters.Metadata);

    public async Task<Guid> Schedule<T>(T job, DateTime scheduleTime)
        where T : class, IJob
        => await CreateJob(job, scheduleTime, null, null);

    public async Task<Guid> Schedule<T>(T job, DateTime scheduleTime, string? queue)
        where T : class, IJob
        => await CreateJob(job, scheduleTime, queue, null);

    public async Task<Guid> Schedule<T>(T job, DateTime scheduleTime, Guid parentJobId)
        where T : class, IJob
        => await CreateJob(job, scheduleTime, null, parentJobId);

    public async Task<Guid> Schedule<T>(T job, DateTime scheduleTime, Guid parentJobId, string? queue)
        where T : class, IJob
        => await CreateJob(job, scheduleTime, queue, parentJobId);

    private Task<Guid> CreateJob<T>(
        T job,
        DateTime? scheduleTime,
        string? queue,
        Guid? parentId,
        Dictionary<string, object>? adHocMetadata = null)
        where T : class, IJob
        => _staging.CreateJob(job, scheduleTime, queue, parentId, adHocMetadata);

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await EnqueueNotifyingSave.SaveChangesAsync(_context, _signals, _notificationTransport, cancellationToken);
    }

    public void Dispose()
    {
        try
        {
            WarnIfUnsavedStagedJobs();
        }
        catch (Exception ex)
        {
            // A diagnostic must never break scope disposal — swallow everything (including a
            // failed logger resolution) rather than let anything propagate out of Dispose.
            Debug.WriteLine($"Warp: unsaved-outbox diagnostic failed and was ignored: {ex.Message}");
        }
    }

    // Development-time diagnostic for the silent outbox footgun: jobs staged via IPublisher are
    // discarded without a trace if the scope ends before SaveChangesAsync. The logger comes from the
    // already-injected IServiceProvider (a constructor parameter would ripple to ~40 test construction sites),
    // and is looked up here, while the scope is alive: the warning is raised from Dispose, and a scope
    // that is disposing its services resolves nothing, so a lookup there never found one and the
    // warning never logged for a publisher disposed by its scope.
    private void MarkStaged()
    {
        _staged = true;
        if (_configuration.WarnOnUnsavedStagedJobs)
        {
            // Stryker disable once Assignment : runs only while the scope is alive, where every lookup returns the same singleton ILogger<T>, or null
            _unsavedWarningLogger ??= _serviceProvider.GetService<ILogger<Publisher<TContext>>>();
        }
    }

    private void WarnIfUnsavedStagedJobs()
    {
        if (!_configuration.WarnOnUnsavedStagedJobs || !_staged)
        {
            return;
        }

        // An attempt whose handler threw or was cancelled: what it staged is discarded on purpose.
        if (JobExecutionContext.Current is { HandlerFailed: true })
        {
            return;
        }

        // Handler scopes included: since 8.0 the worker no longer saves a handler's context, so a handler
        // that stages jobs without saving loses them like any other caller.
        var unsaved = _context.ChangeTracker.Entries<Job>().Count(x => x.State == EntityState.Added);
        if (unsaved == 0)
        {
            return;
        }

        _unsavedWarningLogger?.LogWarning("Warp: {Count} job(s)/message(s) were staged via IPublisher but the scope ended without SaveChangesAsync — they were discarded and will not run. Call 'await publisher.SaveChangesAsync(ct)'. (Disable this check with WarpConfiguration.WarnOnUnsavedStagedJobs = false.)", unsaved);
    }
}
