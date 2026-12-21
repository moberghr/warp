using System.Globalization;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Notifications;
using Warp.Core.Services;
using Warp.Worker.Services;

namespace Warp.Worker.Testing;

// Runs one job on a worker group of its own: one worker, built by the factory every server's dispatcher host uses
// (DispatcherGroupFactory), fed by a claim of exactly that job instead of the dispatcher's claim loop. Nothing on the
// worker path is changed or added for it (rule 6.1): the worker gets the job through its channel as from a dispatcher.
internal sealed class WarpJobRunner<TContext> : IWarpJobRunner, IDisposable
    where TContext : DbContext
{
    private readonly WarpServerConfiguration _configuration;
    private readonly WarpConfiguration _resolvedConfiguration;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly WarpCounterBuffer _counterBuffer;
    private readonly DispatcherGroupFactory<TContext> _groups;
    private readonly ILogger _logger;

    // Calls run one at a time, from the claim to the outcome read: an overlapping call could otherwise drain the other's
    // counters before they are written, or claim its immediate retry before it reads its state. Not disposed (rule 2.22).
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WarpJobRunner(
        IOptions<WarpServerConfiguration> configuration,
        IOptions<WarpConfiguration> resolvedConfiguration,
        IServiceScopeFactory scopeFactory,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider timeProvider,
        IWarpNotificationTransport notificationTransport,
        ServerTaskSignals<TContext> signals,
        ILoggerFactory loggerFactory,
        IDatabaseExceptionClassifier exceptionClassifier,
        WarpCounterBuffer counterBuffer,
        IWarpSqlQueries<TContext> sqlQueries)
    {
        _configuration = configuration.Value;
        _resolvedConfiguration = resolvedConfiguration.Value;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _counterBuffer = counterBuffer;
        _logger = loggerFactory.CreateLogger<WarpJobRunner<TContext>>();
        _groups = new DispatcherGroupFactory<TContext>(configuration, scopeFactory, timeProvider, notificationTransport, signals, loggerFactory, exceptionClassifier, counterBuffer, sqlQueries);
    }

    // No server is registered for the runner, so it has no Worker or WorkerGroup rows: its claims are stamped with an
    // id of its own, as a dispatcher stamps its group's id, and its one worker has another. Nothing joins them to rows.
    internal Guid GroupId { get; } = Guid.NewGuid();

    internal Guid WorkerId { get; } = Guid.NewGuid();

    public async Task<JobRunOutcome> RunNextAsync<TJob>(CancellationToken cancellationToken = default)
        where TJob : class, IJob
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await RunNextAsync(typeof(TJob), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        // _gate is deliberately not disposed (rule 2.22): a call may still be waiting on it when the host disposes the
        // runner, and a disposed SemaphoreSlim can leave that wait pending forever. It holds no unmanaged resource.
    }

    private async Task<JobRunOutcome> RunNextAsync(Type jobType, CancellationToken cancellationToken)
    {
        var job = await ClaimNextAsync(jobType, cancellationToken);

        // From here the job is Processing and has to end, so nothing below waits on the caller's token. Cancelling the
        // call cancels the job as the dashboard does (a cancel request the running-job monitor reads at its next
        // keep-alive, rule 8.5): the handler's token is cancelled, and the call ends once the attempt is written.
        Task? cancelRequest = null;
        await using (cancellationToken.Register(() => cancelRequest = RequestCancellationAsync(job.Id)))
        {
            await RunAsync(job);
        }

        if (cancelRequest != null)
        {
            await cancelRequest;
        }

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        // The counters the attempt staged, written now rather than by the counter flusher a test has removed. A drain
        // takes each increment once, so a flusher still running writes none of them twice.
        await CounterRows.WriteBufferedAsync(_counterBuffer, context, CancellationToken.None);

        var state = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == job.Id)
            .Select(x => x.CurrentState)
            .SingleAsync(CancellationToken.None);

        cancellationToken.ThrowIfCancellationRequested();

        if (state == State.Processing)
        {
            throw new InvalidOperationException(
                $"Job {job.Id} is still Processing after its run: the write of its outcome failed. The error is in the "
                + "application's log, from the Warp.Worker category.");
        }

        return new JobRunOutcome(job.Id, state);
    }

    private async Task<Job> ClaimNextAsync(Type jobType, CancellationToken cancellationToken)
    {
        var type = jobType.AssemblyQualifiedName!;
        var queues = DrainedQueues();

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;

        // A row another caller claimed between the pick and the claim is skipped: the next one is picked.
        while (true)
        {
            var job = await TryClaimNextAsync(context, jobType, type, queues, cancellationToken);
            if (job != null)
            {
                return job;
            }
        }
    }

    private async Task<Job?> TryClaimNextAsync(DbContext context, Type jobType, string type, HashSet<string> queues, CancellationToken cancellationToken)
    {
        var queueList = queues.ToArray();

        // In the order the provider's claim reads a queue (rule 6.9), the id breaking a tie it leaves open.
        var jobId = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Enqueued)
            .Where(x => x.Type == type)
            .Where(x => queueList.Contains(x.Queue))
            .OrderBy(x => x.ScheduleTime)
            .ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (jobId is not { } id)
        {
            throw await NothingToRunAsync(context, jobType, type, queues, cancellationToken);
        }

        return await ClaimAsync(context, id, _timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
    }

    // The provider's claim, for one row picked by id: the same columns set to the same values (state, the group's id,
    // the claim time as keep-alive, a new run id), guarded the same way (still Enqueued, a Kind = Job row). The claim
    // stamps nothing else and writes no log row; WarpJobRunnerLockstepTests compares what follows with a real worker's.
    // The claim and the read of the claimed row commit together: a read that fails or is cancelled leaves the job
    // Enqueued, never Processing with nobody to run it.
    private async Task<Job?> ClaimAsync(DbContext context, Guid jobId, DateTime now, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var runId = Guid.NewGuid();
        var claimed = await context.Set<Job>()
            .Where(x => x.Id == jobId)
            .Where(x => x.Kind == JobKind.Job)
            .Where(x => x.CurrentState == State.Enqueued)
            .ExecuteUpdateAsync(
                x => x
                    .SetProperty(p => p.CurrentState, State.Processing)
                    .SetProperty(p => p.CurrentWorkerId, GroupId)
                    .SetProperty(p => p.LastKeepAlive, now)
                    .SetProperty(p => p.RunId, runId),
                cancellationToken);

        if (claimed == 0)
        {
            return null;
        }

        // The whole row, untracked, as the dispatcher's claim hands it to a worker (rule 6.20).
        var job = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(cancellationToken);

        // Not on the caller's token: a commit cancelled after it reached the database would leave the claim unknown.
        await transaction.CommitAsync(CancellationToken.None);

        return job;
    }

    private async Task RunAsync(Job job)
    {
        // A group of one worker that has claimed this job and nothing more, as a dispatcher books a claim: reserved
        // before the worker sees it, and drained, since there is nothing else to claim. The worker's release then finds
        // the group idle, so the completion is written at once (rule 6.13).
        var availability = new DispatcherWorkerAvailability(workerCount: 1, prefetchCount: 0);
        availability.Reserve(1);
        availability.ClaimEnded(drained: true);

        var channel = Channel.CreateBounded<Job>(1);
        channel.Writer.TryWrite(job);
        channel.Writer.Complete();

        var group = _groups.Create([WorkerId], channel.Reader, availability, DispatcherDiagnostics.GroupTag(GroupId));
        try
        {
            // Never the caller's token: a worker reads a cancelled one as the host stopping, which is not a cancel.
            await group.StartAsync(CancellationToken.None);

            // The worker's loop ends by itself once the channel is empty and complete, after the job.
            await Task.WhenAll(group.Workers.Select(x => x.ExecuteTask ?? Task.CompletedTask));
        }
        finally
        {
            // As a host stops a group (WarpDispatcherHost.StopAsync): the writer's final flush, then the monitor's last
            // log rows.
            await group.Flusher.StopAsync(CancellationToken.None);
            await group.Monitor.StopAsync();
            group.Flusher.Dispose();
            foreach (var worker in group.Workers)
            {
                worker.Dispose();
            }

            availability.Dispose();
        }
    }

    // The dashboard's cancel: the job ends Failed with the cancelled reason, or as it would have if it ended first.
    private async Task RequestCancellationAsync(Guid jobId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IJobCommandService>().CancelJob(jobId);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Cancelling job {jobId} for its cancelled run failed; the run waits for its handler", jobId);
        }
    }

    // The queues this server's worker groups claim from, as its registration resolves them: a job elsewhere would not
    // run on the real server either.
    private HashSet<string> DrainedQueues() =>
        _configuration.GetEffectiveWorkerGroups(_resolvedConfiguration.DefaultQueue)
            .Where(x => x.WorkerCount > 0)
            .SelectMany(x => x.Queues)
            .ToHashSet(StringComparer.Ordinal);

    // Says what there is of the type, so a test that expected a job to run reads why none did.
    private static async Task<InvalidOperationException> NothingToRunAsync(DbContext context, Type jobType, string type, HashSet<string> queues, CancellationToken cancellationToken)
    {
        var existing = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Type == type)
            .GroupBy(x => new { x.Kind, x.CurrentState, x.Queue })
            .Select(x =>
                new
                {
                    x.Key.Kind,
                    x.Key.CurrentState,
                    x.Key.Queue,
                    Count = x.Count(),
                })
            .ToListAsync(cancellationToken);

        var drained = string.Join(", ", queues.Order(StringComparer.Ordinal));
        var message = $"No job of type {jobType.FullName} is waiting to run (Enqueued in a queue this server's workers drain: {drained}).";
        if (existing.Count == 0)
        {
            return new InvalidOperationException(
                message + " There is no job of that type at all: was it published, and the publishing context saved (SaveChangesAsync)?");
        }

        var found = existing
            .OrderBy(x => x.Kind)
            .ThenBy(x => x.CurrentState)
            .ThenBy(x => x.Queue, StringComparer.Ordinal)
            .Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Count} {x.CurrentState} in queue '{x.Queue}'{(x.Kind == JobKind.Job ? string.Empty : $" ({x.Kind})")}"));

        return new InvalidOperationException(
            message + $" Jobs of that type: {string.Join("; ", found)}. A Scheduled job is not run before it is due, and a job in "
            + "a queue no worker group drains is not run by this server either.");
    }
}
