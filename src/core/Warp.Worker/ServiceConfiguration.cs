using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Diagnostics;
using Warp.Core.Events;
using Warp.Core.Logging;
using Warp.Core.Metrics;
using Warp.Core.RateLimit;
using Warp.Core.Services;
using Warp.Core.Webhooks;
using Warp.Worker.BackgroundServices;
using Warp.Worker.Services;
using Warp.Worker.Testing;

namespace Warp.Worker;

/// <summary>
/// Provides methods to configure service for Warp worker.
///
/// based on https://learn.microsoft.com/en-us/dotnet/core/extensions/options-library-authors
/// </summary>
public static class ServiceConfiguration
{
    /// <summary>
    /// Add a Warp <em>server</em> to the service collection. A server registers itself, runs the
    /// supporting server tasks (heartbeat, stale-server cleanup, expiration cleanup), hosts any
    /// registered <see cref="Core.BackgroundServices.WarpBackgroundService"/> instances, and — unless
    /// you call <see cref="WarpServerConfiguration.DisableWorker"/> — runs the job worker
    /// (fetch/execute loop + job-orchestration tasks). The worker is a component of the server.
    /// <para>
    /// Configure inside the lambda: set fields directly (<c>opt.WorkerCount = 10</c>), opt into a
    /// provider (<c>opt.UsePostgreSql()</c>), register background services
    /// (<c>opt.AddBackgroundService&lt;T&gt;()</c>), and worker-side addons (<c>opt.UseDatabasePush()</c>).
    /// For a service-only server (no job processing) call <c>opt.DisableWorker()</c>.
    /// </para>
    /// <para>
    /// Adapters are <em>not</em> a server-side concern. <c>opt.AddAdapter(...)</c> and the other
    /// observability addons register on plain <c>AddWarp</c> just as well — reach for a server when a
    /// process must execute jobs, host background services, or drain the webhook queue.
    /// </para>
    /// </summary>
    public static IServiceCollection AddWarpServer<TContext>(
        this IServiceCollection services,
        Action<WarpServerBuilder<TContext>>? configure = null)
        where TContext : DbContext
    {
        var builder = new WarpServerBuilder<TContext>(services);
        configure?.Invoke(builder);

        // Two-builder shape (AddWarp ran first with its own lambda): the Core-level settings live on THAT
        // builder and this one never saw them, yet WarpServerConfiguration inherits every one of them — so
        // server-side readers (ExpirationCleanup's retention caps, StatisticRollup's tiers, the worker's
        // ApplicationName) would quietly use defaults while Core readers used the configured values. Merge
        // before the validation below so the fail-fast checks run against the same values the runtime sees.
        var registeredCore = services
            .LastOrDefault(x => x.ServiceType == typeof(IOptions<WarpConfiguration>))
            ?.ImplementationInstance as IOptions<WarpConfiguration>;

        if (registeredCore is not null)
        {
            WarpConfigurationMerge.ApplyCoreSettings(registeredCore.Value, builder);
        }

        WebhookConfigurationValidation.Validate(builder);
        Warp.Core.Bridging.BridgeConfigurationValidation.Validate(builder);

        // Fail fast on the contradictory "run the worker, but with zero workers" shape. Without
        // this, such a server registers the worker hosts and all job-orchestration tasks (taking
        // distributed locks, routing messages, activating scheduled jobs) yet never fetches a
        // single job — work silently piles up in Enqueued forever. A service-only server must opt
        // out explicitly via DisableWorker(); a zero-worker default group is only valid when an
        // explicit AddWorkerGroup contributes workers (TotalWorkerCount > 0).
        if (builder.RunWorker && builder.TotalWorkerCount == 0)
        {
            throw new InvalidOperationException(
                "AddWarpServer is configured to run the job worker (RunWorker = true) but the total "
                + "worker count across all groups is 0. Set WorkerCount > 0 (or add a worker group "
                + "with workers) to process jobs, or call opt.DisableWorker() for a service-only "
                + "server that runs background services without processing jobs.");
        }

        // Fail fast on invalid metrics-retention-tier config (§8.30). A zero/negative fine width divides by
        // zero on the hot path (MetricTiers.BucketStart), and out-of-order retentions make StatisticRollup roll
        // a bucket into a coarser parent that is already past its own retention (a same-pass update-then-delete).
        if (builder.FineResolutionMinutes < 1)
        {
            throw new InvalidOperationException(
                $"FineResolutionMinutes must be >= 1 (was {builder.FineResolutionMinutes}). It is the width of "
                + "the finest metrics-retention tier and is used as a divisor when bucketing on the hot path.");
        }

        if (builder.FineResolutionRetention >= builder.HourlyStatisticsRetention
            || (builder.DailyStatisticsRetention is { } dailyRetention && builder.HourlyStatisticsRetention >= dailyRetention))
        {
            throw new InvalidOperationException(
                "Metrics retention tiers must widen with each tier: FineResolutionRetention < "
                + "HourlyStatisticsRetention < DailyStatisticsRetention (§8.30). Out-of-order retentions make "
                + "StatisticRollup roll a bucket into a coarser parent that is already past its own retention.");
        }

        // Fail fast on a non-positive counter-buffer flush interval. It is the sole delay in
        // CounterBufferFlusher's loop, so TimeSpan.Zero spins the flush with no pause and a negative value
        // makes Task.Delay throw every iteration into a catch that logs and immediately retries — a hot CPU
        // loop writing an unbounded error log, in a process that otherwise looks healthy. Neither shape is
        // reachable by accident from code, but both are one ConfigurationBinder typo away.
        if (builder.CounterBufferFlushInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"CounterBufferFlushInterval must be greater than zero (was {builder.CounterBufferFlushInterval}). "
                + "It is the interval at which buffered counter increments are written out as Counter rows; "
                + "a non-positive value leaves the flusher spinning instead of waiting.");
        }

        // Every bounded server task takes this as its limit: zero routes, finalizes and activates nothing, so
        // scheduled jobs stay Scheduled for good, and a negative limit is "no limit" on SQLite but an error on
        // PostgreSQL and SQL Server.
        if (builder.ServerTaskBatchSize < 1)
        {
            throw new InvalidOperationException(
                $"ServerTaskBatchSize must be at least 1 (was {builder.ServerTaskBatchSize}). It is how many rows "
                + "ScheduledJobActivation, MessageRouter and the Orchestrator take in one pass; with a value below 1 "
                + "scheduled jobs are never activated and messages never routed.");
        }

        // Zero would fail every stale job on its first lost run, which RestartStaleJobsByDefault = false already
        // says plainly; a negative value means nothing.
        if (builder.MaxJobRecoveries is { } maxJobRecoveries && maxJobRecoveries < 1)
        {
            throw new InvalidOperationException(
                $"MaxJobRecoveries must be at least 1 when set (was {maxJobRecoveries}). Set it to null for no limit, "
                + "or set RestartStaleJobsByDefault to false to fail a stale job instead of restarting it.");
        }

        // null is how the idle collection is turned off; zero or a negative value would collect after every
        // job, which no one means.
        if (builder.CollectWhenIdleAfter is { } collectWhenIdleAfter && collectWhenIdleAfter <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"CollectWhenIdleAfter must be greater than zero when set (was {collectWhenIdleAfter}); "
                + "set it to null to turn the idle collection off.");
        }

        // Fail fast on a non-positive custom-metrics rollup interval. null is the supported way to switch the
        // MetricRollup loop off (like StatisticRollupInterval); zero or a negative value is a typo that would
        // otherwise reach the server-task loop as a delay it cannot honour.
        if (builder.MetricRollupInterval is { } metricRollupInterval && metricRollupInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"MetricRollupInterval must be greater than zero when set (was {metricRollupInterval}); "
                + "set it to null to disable the metric rollup loop.");
        }

        // Fail fast when the singleton background-service lease cannot survive a missed renewal. Heartbeat
        // renews the lease, so HealthCheckInterval is the renewal cadence and BackgroundServiceLeaseTtl is
        // the deadline — but they are configured independently, so a TTL under three cadences leaves barely
        // one attempt before expiry, and a single slow round-trip hands a "singleton" service to a second
        // server while the first still runs it. Nothing surfaces that shape at runtime until it bites, and
        // it moves whenever either default changes, so it is checked here rather than documented.
        // A null HealthCheckInterval disables the heartbeat (and lease renewal) altogether — a deliberate
        // limited shape, not a margin violation. A null TTL is NOT skipped: the runtime coalesces it to the
        // 30s default, so the check must run against that same effective value — raising only the heartbeat
        // cadence past a third of the default is exactly the misconfiguration this exists to catch.
        var effectiveLeaseTtl = builder.BackgroundServiceLeaseTtl
            ?? WarpServerConfiguration.DefaultBackgroundServiceLeaseTtl;
        if (builder.HealthCheckInterval is { } healthCheckInterval
            && effectiveLeaseTtl < healthCheckInterval * 3)
        {
            throw new InvalidOperationException(
                $"BackgroundServiceLeaseTtl ({effectiveLeaseTtl}"
                + $"{(builder.BackgroundServiceLeaseTtl is null ? ", the default" : string.Empty)}) must be "
                + $"at least three times HealthCheckInterval ({healthCheckInterval}); the lease is renewed "
                + "by the Heartbeat task, so a shorter TTL leaves fewer than three renewal attempts before "
                + "expiry and one slow round-trip can transfer a singleton service that is still running. "
                + "Raise BackgroundServiceLeaseTtl or lower HealthCheckInterval.");
        }

        // The builder IS the configuration. TryAdd: if AddWarp was called separately first, its
        // builder wins for the Core-level IOptions — addons from that lambda are preserved.
        services.TryAddSingleton<IOptions<WarpServerConfiguration>>(Options.Create<WarpServerConfiguration>(builder));
        services.TryAddSingleton<IOptions<WarpConfiguration>>(Options.Create<WarpConfiguration>(builder));

        return AddWarpServerCore<TContext>(services, builder.RunWorker, builder.CollectWhenIdleAfter != null);
    }

    // Registers the server-host infrastructure, and — when runWorker is true — the job worker
    // hosts and job-only server tasks on top.
    private static IServiceCollection AddWarpServerCore<TContext>(
        IServiceCollection services,
        bool runWorker,
        bool collectWhenIdle)
        where TContext : DbContext
    {
        // Shared server-host infrastructure (always present): server registration, heartbeat,
        // cleanup, the background-service host, and their dependencies.
        AddServerHostCore<TContext>(services);

        if (!runWorker)
        {
            return services;
        }

        // JobLoggerProvider captures job-handler ILogger output into JobLog — worker-only, so it
        // stays gated here. (Trace-correlation scope tracking is configured server-wide in
        // AddServerHostCore so background-service and server-task logs get it too.)
        services.AddLogging(builder => builder.AddProvider(new JobLoggerProvider()));

        // Per-process counter accumulator + its writer. Registered beside the job tasks because only
        // the worker feeds it. The flusher is a BackgroundService, not an IServerTask: the buffer is
        // per-process so each process must write out its own, and taking a cluster-wide lock would be
        // actively wrong — one winner would flush its own buffer and leave every other process's
        // increments in memory (§8.32).
        services.AddSingleton<WarpCounterBuffer>();
        services.AddHostedService<CounterBufferFlusher<TContext>>();

        // The handler type of each job type, so an attempt whose row names none builds its handler once (JobAttempt).
        services.TryAddSingleton<JobHandlerTypes>();

        // Job-only server tasks — routing, orchestration, scheduling, recovery, backlog sampling.
        // Deliberately NOT part of AddServerHostCore: a service-only server has no jobs to drive.
        // (CounterAggregator, ErrorGroupAggregator and SloEvaluator are cluster-locked and fold
        // data any process can write, so they live in AddServerHostCore.)
        services.AddScoped<IServerTask, StaleJobRecovery<TContext>>();

        // Webhook endpoint health (8.1): releases parked deliveries of recovered endpoints and probes failing ones.
        // Job-only because it stages executor jobs; any server with a worker runs it.
        services.AddScoped<IServerTask, WebhookEndpointMonitor<TContext>>();

        // Applies the public-address guard to the warp-webhooks handler once the host has started, so a replaced host
        // handler is reported at startup. Only where attempts run.
        services.AddHostedService<WebhookClientStartupCheck>();

        // Reports the job types this server has unfinished jobs of and cannot run (#558), once, after registration.
        services.TryAddSingleton<UnhandledJobTypeCheck>();
        services.AddHostedService<UnhandledJobTypeStartupCheck<TContext>>();
        services.AddScoped<IServerTask, BacklogSampler<TContext>>();
        services.AddScoped<IServerTask, RecurringJobScheduler<TContext>>();
        services.AddScoped<IServerTask, ScheduledJobActivation<TContext>>();

        // Throttled Wait-mode jobs come back through ScheduledJobActivation, so the rate-limit gate
        // steps their slots no closer together than its cadence. Harmless without AddRateLimit().
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IScheduledActivationCadence, ScheduledActivationCadence>());
        services.AddScoped<IServerTask, Orchestrator<TContext>>();
        services.AddScoped<IServerTask, MessageRouter<TContext>>();

        if (collectWhenIdle)
        {
            services.TryAddSingleton<IHeapCollector, HeapCollector>();
            services.AddSingleton<IdleCollection>();
            services.AddScoped<IServerTask, IdleCollectionTask>();
        }

        // The job worker hot path. Both no-op when their mode flag is off (UseDispatcher), so both
        // are always registered and self-select at StartAsync. Registered after the shared hosted
        // services; WarpServerRegistration (in AddServerHostCore) still starts first so
        // ServerRegistrationState is populated before either host's StartAsync runs.
        services.AddHostedService<WarpDispatcherHost<TContext>>();
        services.AddHostedService<WarpSingleWorkerHost<TContext>>();

        // For an application's tests: runs one job when asked, on a worker group of its own; idle otherwise.
        services.TryAddSingleton<IWarpJobRunner, WarpJobRunner<TContext>>();

        return services;
    }

    // Server-host infrastructure shared by every Warp server (worker or service-only): everything
    // needed to register the server, run the Heartbeat / ServerCleanup / ExpirationCleanup server
    // tasks, aggregate counters/errors/SLOs, and host WarpBackgroundService instances — but none
    // of the job worker hosts or job-only server tasks.
    private static void AddServerHostCore<TContext>(
        IServiceCollection services)
        where TContext : DbContext
    {
        // Core setup is idempotent (TryAdd-based) so calling it here is safe even if the user
        // also called AddWarp separately for their own addon opt-ins.
        services.AddWarp<TContext>();

        // The database's clock as this process sees it (#350): every server component resolves its
        // TimeProvider under DatabaseClock.Key, so a time another server reads or compares is never decided by
        // this server's own clock. It wraps whatever TimeProvider the host registered, a test's fake
        // included, and the heartbeat measures the offset.
        services.TryAddSingleton(sp => new DatabaseClock(sp.GetRequiredService<TimeProvider>()));
        services.TryAddKeyedSingleton<TimeProvider>(DatabaseClock.Key, (sp, _) => sp.GetRequiredService<DatabaseClock>());
        services.TryAddSingleton<ClockSkewState>();

        // The server context: Warp's own context (registered and pooled by AddWarp, rule 2.14), leased by all
        // autonomous server-internal DB work (worker fetch/complete, server tasks, background-service host), with its
        // own logger so server polling doesn't pollute the user's command logs. The connection is supplied by the
        // provider (UsePostgreSql/UseSqlServer/UseSqlite) from TContext's options; without a provider the first lease throws.
        // POOLED: claims, completion flushes, the job monitor and every server-task pass each take one from a fresh
        // scope, and building one cost about 13 KB, the largest single item the dispatcher allocated per job. NEVER
        // keep a server context past the scope that leased it: once returned it belongs to the next lease.
        // Warp's own context logs its commands at Information only with opt.EnableServerCommandLogging.
        services.TryAddSingleton(sp => new WarpCommandLogging(sp.GetService<IOptions<WarpServerConfiguration>>()?.Value.EnableServerCommandLogging == true));

        // Server-internal components depend on IWarpServerContext (not the concrete generic type), resolving the
        // scope's lease of WarpContext<TContext>. The dashboard services in the same scope get a lease of their own.
        // Through a view that is not disposable, never the context itself: the scope would dispose the lease once per
        // registration and could return it to the pool while another scope holds it (WarpServerContextView).
        services.AddScoped<IWarpServerContext>(sp => new WarpServerContextView(sp.GetRequiredService<WarpContext<TContext>>()));

        // Trace-correlation scope tracking applies to every server process (worker or
        // service-only) so background-service and server-task logs carry TraceId/SpanId/ParentId.
        // The job-handler log provider (JobLoggerProvider) is worker-only and added separately.
        services.AddLogging(builder =>
        {
            builder.Configure(options =>
            {
                options.ActivityTrackingOptions |= ActivityTrackingOptions.TraceId
                    | ActivityTrackingOptions.SpanId
                    | ActivityTrackingOptions.ParentId;
            });
        });

        services.AddSingleton<PauseStateHolder>();

        // DispatcherRegistry is registered for every server (not gated on RunWorker): a
        // service-only server with UseDatabasePush() still hosts NotificationListenerTask, which
        // wakes dispatchers through the IDispatcherWake seam. It's a cheap dependency-free
        // singleton; the dispatcher-mode worker is the only other consumer. Exposing the same
        // instance as IDispatcherWake lets the Core listener resolve IEnumerable<IDispatcherWake>
        // (empty in an AddWarp-only process — no dispatchers to wake) without Warp.Core depending
        // on Warp.Worker (§0.5).
        services.AddSingleton<DispatcherRegistry>();
        services.AddSingleton<Warp.Core.Notifications.IDispatcherWake>(sp => sp.GetRequiredService<DispatcherRegistry>());

        // IWarpLockProvider is registered by the provider package (Warp.Provider.PostgreSql /
        // Warp.Provider.SqlServer) via their UsePostgreSql / UseSqlServer builder extensions.
        // If the user never calls one, IWarpLockProvider resolution fails fast the first time
        // a lock is requested.
        // Background-service coordination services. Registered here because the implementations
        // inject IOptions<WarpServerConfiguration> (for ServerId) which lives in Warp.Worker.
        // Interfaces are defined in Warp.Core.BackgroundServices; these TryAddScoped registrations
        // are idempotent — a second registration call skips them.
        services.TryAddScoped<IBackgroundServiceStateService, BackgroundServiceStateService<TContext>>();
        services.TryAddScoped<IBackgroundServiceLeaseCoordinator, BackgroundServiceLeaseCoordinator<TContext>>();
        services.TryAddScoped<IBackgroundServiceLogStore, BackgroundServiceLogStore<TContext>>();

        services.AddSingleton<ServerRegistrationState>();

        // ServerTaskSignals<TContext> is registered in Warp.Core.AddWarp (via TryAddSingleton)
        // so publish-only processes can resolve it. AddWarp is called above, so the registration
        // is in place by the time we get here — no duplicate needed.
        services.AddSingleton<ProcessCpuTracker>();
        services.AddSingleton<HeartbeatLeaseTracker>();

        // The worker hosts add each group's running-job monitor here; the idle collection and the heartbeat read it.
        // On every server, so the heartbeat resolves it: a server without a worker has no monitor in it.
        services.AddSingleton<RunningJobMonitorRegistry>();

        // Marks this process as a server (§multi-app observability). Its only consumer is the
        // Core-side ApplicationHeartbeatHost, which self-inerts when any IWarpServerPresence is
        // present — a server records itself on its Server row, not a duplicate ApplicationInstance.
        services.AddSingleton<IWarpServerPresence, WarpServerPresence>();

        // Server-infrastructure tasks: heartbeat (renews singleton lease + bumps instance
        // heartbeat), stale-server cleanup (releases dead-server leases/instances), and expiration
        // cleanup (background-service log retention + orphaned-definition GC; its job-cleanup half
        // no-ops with no jobs). Also the cluster-locked aggregation tasks — counter folding, error
        // grouping, statistic and custom-metric rollup and SLO evaluation — which fold rows that any process (including
        // a service-only server's custom metrics) writes. Job-only tasks are added by
        // AddWarpServerCore instead.
        services.AddScoped<IServerTask, Heartbeat<TContext>>();
        services.AddScoped<IServerTask, ServerCleanup<TContext>>();
        services.AddScoped<IServerTask, ExpirationCleanup<TContext>>();
        services.AddScoped<IServerTask, StatisticRollup<TContext>>();
        services.AddScoped<IServerTask, MetricRollup<TContext>>();
        services.AddScoped<IServerTask, CounterAggregator<TContext>>();
        services.AddScoped<IServerTask, ErrorGroupAggregator<TContext>>();
        services.TryAddSingleton<ClientIssueAdmissions>();
        services.AddScoped<IServerTask, SloEvaluator<TContext>>();

        // Custom-metrics sink for the per-process MetricFlusher: a server writes on the server context (§2.14).
        // Replace, not TryAdd: AddMetrics registers the AddWarp-side TContext sink with TryAdd, and Replace
        // swaps it out when AddMetrics ran first while leaving this one in place when it ran second, so the
        // server sink wins whatever the call order. Registered for every server — it costs nothing without AddMetrics.
        services.Replace(ServiceDescriptor.Scoped<IMetricPointSink, ServerMetricPointSink>());

        // WarpServerRegistration MUST be registered before ServerTaskHost / BackgroundServiceHost
        // (and, in worker mode, the worker hosts) so its StartAsync populates ServerRegistrationState
        // and creates the Server row before anything else starts.
        services.AddHostedService<WarpServerRegistration<TContext>>();
        services.AddHostedService<ServerTaskHost<TContext>>();

        // BackgroundServiceHost is registered only once per TContext. Multiple registration calls
        // (e.g. via AddBackgroundService inside tests) are safe — the guard prevents duplicate
        // hosted-service registrations.
        if (!services.Any(d =>
                d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(BackgroundServiceHost<TContext>)))
        {
            services.AddHostedService<BackgroundServiceHost<TContext>>();
        }

        // The null observer is the production default — no-op singleton so that
        // BackgroundServiceHost can always resolve IBackgroundServiceStatusObserver
        // regardless of whether AddBackgroundService has been called. Tests replace it with
        // a TestStatusObserver registered AFTER the AddWarp* call (the last AddSingleton wins).
        services.TryAddSingleton<IBackgroundServiceStatusObserver, NullBackgroundServiceStatusObserver>();
    }
}
