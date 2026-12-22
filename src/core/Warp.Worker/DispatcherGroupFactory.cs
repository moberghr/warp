using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Events;
using Warp.Core.Notifications;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// Builds a dispatcher worker group's execution half. The one place it is wired: <see cref="WarpDispatcherHost{TContext}"/>
/// builds every group of a server through it, and the test job runner (<see cref="Testing.IWarpJobRunner"/>) builds its
/// one-job group through it too, so the two cannot run a job differently.
/// </summary>
internal sealed class DispatcherGroupFactory<TContext>
    where TContext : DbContext
{
    private readonly WarpServerConfiguration _configuration;
    private readonly IOptions<WarpServerConfiguration> _configurationOptions;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IWarpNotificationTransport _notificationTransport;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDatabaseExceptionClassifier _exceptionClassifier;
    private readonly WarpCounterBuffer _counterBuffer;
    private readonly IWarpSqlQueries<TContext> _sqlQueries;

    public DispatcherGroupFactory(
        IOptions<WarpServerConfiguration> configuration,
        IServiceScopeFactory serviceScopeFactory,
        [FromKeyedServices(DatabaseClock.Key)] TimeProvider timeProvider,
        IWarpNotificationTransport notificationTransport,
        ServerTaskSignals<TContext> signals,
        ILoggerFactory loggerFactory,
        IDatabaseExceptionClassifier exceptionClassifier,
        WarpCounterBuffer counterBuffer,
        IWarpSqlQueries<TContext> sqlQueries)
    {
        _configuration = configuration.Value;
        _configurationOptions = configuration;
        _serviceScopeFactory = serviceScopeFactory;
        _timeProvider = timeProvider;
        _notificationTransport = notificationTransport;
        _signals = signals;
        _loggerFactory = loggerFactory;
        _exceptionClassifier = exceptionClassifier;
        _counterBuffer = counterBuffer;
        _sqlQueries = sqlQueries;
    }

    public DispatcherGroup<TContext> Create(
        IEnumerable<Guid> workerIds,
        ChannelReader<Job> jobReader,
        DispatcherWorkerAvailability availability,
        KeyValuePair<string, object?> diagnosticsTag)
    {
        // One completion buffer for the whole group (rule 6.13).
        var batch = new CompletionBatch(
            _serviceScopeFactory,
            _timeProvider,
            _loggerFactory.CreateLogger<CompletionBatch>(),
            _exceptionClassifier,
            _configuration.CompletionBatchSize,
            _configuration.CompletionFlushInterval,
            _counterBuffer,
            _sqlQueries.CompleteJobsAsync);

        // ... and one loop that writes it, so no worker waits on a completion write (rule 6.13).
        var flusher = new CompletionFlusher<TContext>(
            batch,
            availability,
            _timeProvider,
            _signals,
            _notificationTransport,
            _loggerFactory.CreateLogger<CompletionFlusher<TContext>>(),
            diagnosticsTag);

        // One keep-alive and log flush loop for every job the group runs (rule 6.14).
        var monitor = new RunningJobMonitor(
            _serviceScopeFactory,
            _timeProvider,
            _configuration,
            _sqlQueries.RenewRunningJobsAndReportAsync,
            _loggerFactory.CreateLogger<RunningJobMonitor>());

        var workers = workerIds
            .Select(x =>
                new WarpDispatcherWorker<TContext>(
                    x,
                    jobReader,
                    _serviceScopeFactory,
                    _loggerFactory.CreateLogger<WarpDispatcherWorker<TContext>>(),
                    _configurationOptions,
                    _timeProvider,
                    availability,
                    _counterBuffer,
                    flusher,
                    monitor,
                    diagnosticsTag))
            .ToList();

        return new DispatcherGroup<TContext>(flusher, monitor, workers);
    }
}
