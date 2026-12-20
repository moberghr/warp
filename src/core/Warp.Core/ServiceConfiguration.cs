using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Adapters;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.ClientObservability;
using Warp.Core.Data;
using Warp.Core.Data.Converters;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Diagnostics;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Events;
using Warp.Core.Handlers;
using Warp.Core.Interceptors;
using Warp.Core.Logging;
using Warp.Core.Notifications;
using Warp.Core.Notifiers;
using Warp.Core.Services;
using Warp.Core.Webhooks;

namespace Warp.Core;

public static class ServiceConfiguration
{
    private static readonly SaveChangesConcurrencyTokenInterceptor _saveChangesInterceptor = new();

    /// <summary>
    /// Registers Warp's publish-side services against the user's <typeparamref name="TContext"/>:
    /// <c>IPublisher</c>, <c>IMediator</c>, <c>IRecurringJobPublisher</c>, the query services, and
    /// the EF Core model customizer / row-lock interceptors. Use this for processes that only
    /// publish or serve the dashboard; call <c>AddWarpServer</c> instead (it calls this internally)
    /// for processes that also execute jobs. <typeparamref name="TContext"/> must already be
    /// registered via <c>AddDbContext</c> (scoped). Opt into a provider — <c>opt.UsePostgreSql()</c>
    /// or <c>opt.UseSqlServer()</c> — and any addons from the <paramref name="configure"/> lambda.
    /// Handlers and pipeline behaviors are discovered by the source generator; there is no
    /// <c>AddHandlers</c> call.
    /// <para>
    /// <b>Adapters and observability register here too.</b> <c>opt.AddAdapter(...)</c>,
    /// <c>opt.AddAdapters()</c>, <c>opt.AddEndpointObservability(...)</c> and
    /// <c>opt.AddClientObservability(...)</c> take the non-generic <c>IWarpBuilder</c> that this builder
    /// implements, so a publisher-only, API-only or dashboard-only process gets the full outbound
    /// adapter pipeline with no server and no worker. Nothing about adapters requires
    /// <c>AddWarpServer</c>; the split between the two entry points is job execution, not observability.
    /// </para>
    /// </summary>
    public static IServiceCollection AddWarp<TContext>(
        this IServiceCollection services,
        Action<WarpBuilder<TContext>>? configure = null)
        where TContext : DbContext
    {
        EnsureDbContextRegisteredAsScoped<TContext>(services);

        var builder = new WarpBuilder<TContext>(services);
        configure?.Invoke(builder);

        // The builder IS the configuration. Register it as the IOptions<WarpConfiguration>
        // value so downstream consumers (JobCommandService, WarpModelCustomizer, etc.) see
        // exactly what the caller set, and so addon-contributed EntityConfigurators survive.
        // TryAdd: if the caller has already registered IOptions<WarpConfiguration> (e.g. via
        // AddWarpServer, which inherits WarpConfiguration), keep theirs.
        services.TryAddSingleton<IOptions<WarpConfiguration>>(Options.Create<WarpConfiguration>(builder));

        // Reverse two-builder order (AddWarpServer first, then AddWarp with its own lambda): the TryAdd
        // above just no-opped, so without this every config field set in THIS lambda would be silently
        // discarded — the addons it registered went straight to `services` and survive, which makes the
        // loss especially easy to miss. Fold them into the registered configuration instead, the mirror of
        // what AddWarpServer does for the other order. A bare AddWarp() (the one AddServerHostCore makes)
        // is all defaults and therefore contributes nothing.
        var registered = services
            .LastOrDefault(x => x.ServiceType == typeof(IOptions<WarpConfiguration>))
            ?.ImplementationInstance as IOptions<WarpConfiguration>;

        if (registered is not null)
        {
            WarpConfigurationMerge.ApplyCoreSettings(builder, registered.Value);
        }

        WebhookConfigurationValidation.Validate(registered?.Value ?? builder);
        Bridging.BridgeConfigurationValidation.Validate(registered?.Value ?? builder);

        var configured = CreateWarpServices<TContext>(services);

        // Non-server application heartbeat host — registered ONLY when this process opted into
        // multi-application observability (ApplicationName set). A deliberate change to the passive
        // AddWarp contract (§2.13): a publisher/API/dashboard-only process now writes an
        // ApplicationInstance row so it is visible in the Applications view. It self-inerts in server
        // processes (the IWarpServerPresence marker is present) — those record themselves on Server.
        // Null ApplicationName ⇒ the host is not registered at all, so behavior is byte-for-byte unchanged.
        if (builder.ApplicationName is not null)
        {
            // Stamp the process-wide origin for cross-application traces (§ tracing). A static is fine:
            // ApplicationName is a deploy-time constant for the process, so every Warp-created Activity in
            // it carries the same warp.application tag. Null ApplicationName ⇒ this is never set and the
            // factories add no tag (feature off).
            WarpTelemetry.ApplicationName = builder.ApplicationName;

            // Shared CPU/RAM sampler (also registered by AddWarpServer). TryAdd so the two paths don't
            // fight when a process calls both AddWarp and AddWarpServer.
            configured.TryAddSingleton<ProcessCpuTracker>();

            // Registered only once per TContext — a second AddWarp<TContext> call must not add a second
            // heartbeat host (which would insert a second ApplicationInstance row for the one process).
            // Mirrors the BackgroundServiceHost guard in Warp.Worker/ServiceConfiguration.
            if (!configured.Any(d =>
                    d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType == typeof(ApplicationHeartbeatHost<TContext>)))
            {
                configured.AddHostedService<ApplicationHeartbeatHost<TContext>>();
            }
        }

        return configured;
    }

    private static IServiceCollection CreateWarpServices<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        ConfigureDbContextOptions<TContext>(services);
        services.TryAddSingleton(sp => new WarpApplicationModelKey(sp.GetRequiredService<IOptions<WarpConfiguration>>().Value));

        services.TryAddSingleton(TimeProvider.System);

        WarpGeneratedHandlerRegistry.ApplyAll(services);
        RemoveExcludedHandlerRegistrations(services);

        AddWarpContext<TContext>(services);

        services.AddScoped<IPublisher>(x => new Publisher<TContext>(
            x.GetRequiredService<TContext>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<TimeProvider>(),
            x,
            x.GetRequiredService<IWarpNotificationTransport>(),
            x.GetRequiredService<ServerTaskSignals<TContext>>()));

        // Decided per resolve from the registered configuration, not at registration: with the two-builder
        // shape (AddWarp + AddWarpServer) the option may be set on either builder, and they are merged.
        services.AddScoped<IMediator>(x =>
            x.GetRequiredService<IOptions<WarpConfiguration>>().Value.Mediator.ScopePerSend
                ? new ScopePerSendMediator(x, x.GetRequiredService<IServiceScopeFactory>(), x.GetServices<ISendScopeInitializer>())
                : new Mediator(x));

        services.AddScoped<IRecurringJobPublisher>(x =>
            new RecurringJobPublisher<TContext>(x.GetRequiredService<TContext>(), x.GetRequiredService<TimeProvider>(), x.GetRequiredService<IWarpLockProvider>()));
        services.AddScoped<IJobQueryService>(x => new JobQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context, x.GetRequiredService<TimeProvider>()));
        services.AddScoped<IJobLogQueryService>(x => new JobLogQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));
        services.AddScoped<IJobCommandService>(x => new JobCommandService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<IWarpNotificationTransport>(),
            x.GetRequiredService<IWarpSqlQueries<TContext>>(),
            x.GetRequiredService<ServerTaskSignals<TContext>>(),
            x.GetService<IDatabaseExceptionClassifier>() ?? UnclassifiedDatabaseErrors.Instance));
        services.AddScoped<IJobGroupQueryService>(x => new JobGroupQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));
        services.AddScoped<IRecurringJobService>(x => new RecurringJobService<TContext>(x.GetRequiredService<IWarpContext>().Context, x.GetRequiredService<TimeProvider>(), x.GetRequiredService<IWarpNotificationTransport>(), x.GetRequiredService<ServerTaskSignals<TContext>>()));
        services.AddScoped<IDashboardStatsService>(x => new DashboardStatsService<TContext>(x.GetRequiredService<IWarpContext>().Context, x.GetRequiredService<TimeProvider>()));
        services.AddScoped<IServerCommandService>(x => new ServerCommandService<TContext>(x.GetRequiredService<IWarpContext>().Context, x.GetRequiredService<TimeProvider>()));
        services.AddScoped<IBatchPublisher>(x => new BatchPublisher<TContext>(
            x.GetRequiredService<TContext>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<TimeProvider>(),
            x,
            x.GetRequiredService<IWarpNotificationTransport>(),
            x.GetRequiredService<ServerTaskSignals<TContext>>()));

        // Publishers bound to a caller-supplied context (IDbContextFactory, Blazor Server). Built from
        // the same pieces as the scoped publishers above, so the publish pipeline and the post-save
        // notifications are identical. Resolves without a scoped TContext registration.
        services.AddScoped<IPublisherFactory<TContext>>(x => new PublisherFactory<TContext>(
            context => new Publisher<TContext>(
                context,
                x.GetRequiredService<IOptions<WarpConfiguration>>(),
                x.GetRequiredService<TimeProvider>(),
                x,
                x.GetRequiredService<IWarpNotificationTransport>(),
                x.GetRequiredService<ServerTaskSignals<TContext>>()),
            context => new BatchPublisher<TContext>(
                context,
                x.GetRequiredService<IOptions<WarpConfiguration>>(),
                x.GetRequiredService<TimeProvider>(),
                x,
                x.GetRequiredService<IWarpNotificationTransport>(),
                x.GetRequiredService<ServerTaskSignals<TContext>>())));

        services.AddScoped<JobContext>();
        services.AddScoped<IJobContext>(x => x.GetRequiredService<JobContext>());

        // Background-services dashboard read service. Registered in AddWarp (not AddWarpServer)
        // so dashboard-only / publisher-only processes that call AddWarp without AddWarpServer
        // can still serve the /api/services endpoints. Runs on the Warp context (§2.14).
        services.TryAddScoped<IBackgroundServiceQueryService>(x => new BackgroundServiceQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));

        // Adapters dashboard read service. Registered in AddWarp (not AddAdapters) so dashboard-only /
        // publisher-only processes that never call AddAdapters() can still serve the /api/adapters
        // endpoints (on the Warp context, §2.14). The adapter tables are always
        // in the schema (§2.11); AddAdapters() gates recording services + the addons flag only.
        services.TryAddScoped<IAdapterQueryService>(x => new AdapterQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));

        // Applications dashboard read service (§8.19 multi-app observability). Registered in AddWarp (not
        // gated on ApplicationName) so dashboard-only / publisher-only processes serve /api/applications
        // without running a server — it unifies the Server + ApplicationInstance tables (both always in the
        // schema §2.11) into one roster and runs on the Warp context (§2.14).
        services.TryAddScoped<IApplicationQueryService>(x => new ApplicationQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>()));

        // Deploy history (#325) on its own interface: a host that registered its own IApplicationQueryService before
        // AddWarp (the TryAdd seam) keeps compiling, and still gets Warp's DB-backed deploy reads here.
        services.TryAddScoped<IApplicationDeployQueryService>(x => new ApplicationQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>()));

        // Adapter call-scope primitive is always available (§2.15 telemetry is unconditional): every
        // BeginCall emits its Activity + meters, and manual scopes (e.g. the webhook executor) can record
        // regardless of AddAdapters(). AddAdapters() runs earlier in the AddWarp lambda and TryAdds the real
        // DbAdapterCallRecorder + flusher, so it wins; absent it, the null recorder discards rows while
        // telemetry still flows. The dashboard "adapters" flag keys on IAdapterRecordingMarker, not this.
        services.TryAddSingleton<AdapterRegistry>();
        services.TryAddSingleton<IAdapterCallRecorder, NullAdapterCallRecorder>();
        services.TryAddSingleton<IWarpAdapters, WarpAdapters>();

        // Inbound endpoint observability dashboard read service. Registered in AddWarp (not
        // AddEndpointObservability) so dashboard-only / publisher-only processes can serve /api/endpoints
        // without running the middleware. The EndpointCallLog table is always in the schema (§2.11), so
        // AddEndpointObservability() gates only the recorder/flusher/middleware plus the addons flag.
        services.TryAddScoped<IEndpointQueryService>(x => new EndpointQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));

        // Client (browser) observability read service — registered by AddWarp (like IEndpointQueryService) so
        // dashboard-only / publisher-only processes serve /api/client without running the ingest endpoint. The
        // ClientEventLog table is always in the schema (§2.11). The recording pipeline is registered here too and idles
        // until MapWarpClientObservability() maps the endpoint (§8.27).
        ClientObservabilityServiceConfiguration.AddDefaultPipeline(services, typeof(TContext));
        services.TryAddScoped<IClientEventQueryService>(x => new ClientEventQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));
        services.TryAddScoped<IClientApplicationQueryService>(x => new ClientApplicationQueryService(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>()));
        services.TryAddScoped<IClientFrontendQueryService>(x => new ClientFrontendQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<ClientFrontends>()));

        // Records an error no job, request or call carries (an unmappable bridge message) into the issue pipeline (§8.29).
        services.TryAddSingleton<IErrorOccurrenceRecorder, ErrorOccurrenceRecorder>();

        // Bridge queues (#441): by AddWarp, so a dashboard-only process lists the queues its servers use.
        services.TryAddScoped<IBridgeQueueQueryService>(x => new BridgeQueueQueryService(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetServices<BridgeListenerRegistration>(),
            x.GetServices<BridgeSendEndpoint>(),
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>().Value));

        // Unified trace view (§8.28) — one screen for a trace id, unioned from the rows Warp already persists
        // (client request + endpoint call + jobs + adapter calls). Registered by AddWarp so dashboard-only
        // processes resolve it; no new storage or span collector.
        services.TryAddScoped<ITraceQueryService>(x => new TraceQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));

        // System topology (§8.35) — the aggregate of the trace view over a window, from the same existing rows. The
        // cache is process-wide so dashboard requests inside 30 s share one read.
        services.TryAddSingleton<TopologyCache>();
        services.TryAddScoped<ITopologyQueryService>(x => new TopologyQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>().Value,
            x.GetRequiredService<TopologyCache>(),
            TopologyQueryService<TContext>.DefaultMaxJobRows,
            TopologyQueryService<TContext>.DefaultMaxAdapterRows)
        {
            BridgeSends = [.. x.GetServices<BridgeSendEndpoint>()],
            BridgeListeners = [.. x.GetServices<BridgeListenerRegistration>()],
        });

        // Error grouping / Issues read + command services (§8.29). Registered by AddWarp (like the other
        // observability read services) so dashboard-only / publisher-only processes serve /api/issues without
        // running a server. The ErrorGroup table is always in the schema (§2.11); the aggregator server task
        // (which does the folding) runs only on a server.
        services.TryAddScoped<IErrorGroupQueryService>(x => new ErrorGroupQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>().Value));
        services.TryAddScoped<IErrorGroupCommandService>(x => new ErrorGroupCommandService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<ILogger<ErrorGroupCommandService<TContext>>>()));

        // SLO objectives read/command (§8.31). Registered in AddWarp so dashboard-only hosts resolve them; the
        // SloDefinition/SloEvaluation tables are always in the schema (§2.11), the evaluator runs on a server.
        services.TryAddScoped<ISloQueryService>(x => new SloQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));
        services.TryAddScoped<ISloCommandService>(x => new SloCommandService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<ILogger<SloCommandService<TContext>>>(),
            x.GetService<IWarpSqlQueries<TContext>>()));

        // Collected application metrics read service. Registered in AddWarp (not AddMetrics) so dashboard-only
        // hosts resolve it; the metric_point/metric_instrument tables are always in the schema (§2.11), and
        // AddMetrics() gates only the collector, the flusher and the addons flag.
        services.TryAddScoped<IMetricQueryService>(x => new MetricQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<TimeProvider>()));

        // Metrics health board (#326) read/command. Registered in AddWarp (not AddMetrics / AddMetricBoard) so a
        // dashboard-only host serves the board without the collector; the metric_board_tile table is always in the
        // schema (§2.11), AddMetricBoard() only seeds tiles from code.
        services.TryAddScoped<IMetricBoardQueryService>(x => new MetricBoardQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<ISloQueryService>()));
        services.TryAddScoped<IMetricBoardCommandService>(x => new MetricBoardCommandService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<ILogger<MetricBoardCommandService<TContext>>>(),
            x.GetService<IWarpSqlQueries<TContext>>()));

        // Post-deploy verdict: composes the deploy history, the board and the SLOs above (no query of its own). Registered in
        // AddWarp beside them so a dashboard-only host (or a CI-facing one) serves /api/applications/verdict.
        services.TryAddScoped<IDeployVerdictService, DeployVerdictService>();

        // Metric annotations (#333): known-issue notes on instruments and SLOs. Registered in AddWarp for the same reason
        // as the board: a dashboard-only host edits and shows them; the metric_annotation table is always in the schema.
        services.TryAddScoped<IMetricAnnotationQueryService>(x => new MetricAnnotationQueryService<TContext>(x.GetRequiredService<IWarpContext>().Context));
        services.TryAddScoped<IMetricAnnotationCommandService>(x => new MetricAnnotationCommandService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<ILogger<MetricAnnotationCommandService<TContext>>>()));

        // Webhooks dashboard read + redeliver command services. Registered in AddWarp (not AddWebhooks) so
        // dashboard-only / publisher-only processes that never call AddWebhooks() can still serve the
        // /api/webhooks endpoints (on the Warp context, §2.14). The WebhookDelivery table is always in the
        // schema (§2.11); AddWebhooks() gates the executor/dispatcher + the addons flag only.
        services.AddOptions();
        services.TryAddScoped<IWebhookQueryService>(x => new WebhookQueryService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WebhookReadRedaction>>().Value));
        services.TryAddScoped<IWebhookCommandService>(x => new WebhookCommandService<TContext>(
            x.GetRequiredService<IWarpContext>().Context,
            x.GetRequiredService<TimeProvider>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetServices<IWebhookRedeliveryEnqueuer>(),
            x.GetRequiredService<ServerTaskSignals<TContext>>(),
            x.GetRequiredService<IWarpNotificationTransport>(),
            x.GetRequiredService<IOptions<WebhookSendBehavior>>()));

        // Webhook delivery engine (part of Core, §8.20) wired unconditionally: dispatcher, executor job
        // handler, redelivery enqueuer, and the built-in signer. Always-on: deliveries are ordinary jobs on an
        // ordinary queue, so any worker that drains that queue runs them — nothing runs until SendAsync stages a
        // delivery. Optional host hooks (custom signer, exhausted handler) come from opt.AddWebhooks(...).
        services.TryAddScoped<IWebhookDispatcher, WebhookDispatcher<TContext>>();
        services.TryAddScoped<IJobHandler<ExecuteWebhookDelivery>, ExecuteWebhookDeliveryHandler<TContext>>();
        services.TryAddScoped<IWebhookRedeliveryEnqueuer>(x => new WebhookRedeliveryEnqueuer<TContext>(
            () => x.GetRequiredService<TContext>(),
            () => x.GetRequiredService<IPublisher>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<IOptions<WebhookSendBehavior>>()));
        services.TryAddSingleton<StandardWebhooksSigner>();

        // The webhook executor resolves IHttpClientFactory (the warp-webhooks named client) — and the handler
        // above is registered unconditionally, so Core MUST supply the factory. Without this, a plain AddWarp
        // process (no AddAdapters) has an unresolvable handler that fails ValidateOnBuild — breaking `dotnet ef`
        // and ASP.NET Core startup in Development (both build the provider with validation on). AddHttpClient is
        // additive/idempotent: a host that configures its own "warp-webhooks" client (resilience, proxy) keeps
        // that config; this only guarantees the factory + named client exist.
        // The default primary handler is a SocketsHttpHandler with redirects off (8.1): see WebhookHttpClientSetup.
        WebhookHttpClientSetup.AddDefaultClient(services);

        // Recording config for the warp-webhooks adapter every attempt is logged under (§8.20): response
        // bodies always captured (diagnosis), request bodies never (payload is on the row), call-log
        // retention aligned to the delivery retention, grouped by endpoint. Folded into AdapterRegistry so
        // the executor's manual scope + the flusher resolve it; a row is written only where AddAdapters() ran.
        services.AddSingleton(x =>
        {
            var config = x.GetRequiredService<IOptions<WarpConfiguration>>().Value;

            return new AdapterRegistrationEntry(
                WebhookConstants.AdapterName,
                new WarpAdapterOptions
                {
                    CaptureResponseBodies = CaptureMode.Always,
                    CaptureRequestBodies = CaptureMode.None,
                    GroupLabel = "Endpoint",
                    CallLogRetention = config.WebhookDeliveryRetention,
                },
                ConfigSummary: null);
        });

        // Default no-op transport. opt.UseDatabasePush() (inside the AddWarp/AddWarpServer lambda) replaces this with a
        // provider-specific implementation (Postgres LISTEN/NOTIFY or SQL Server Service Broker).
        services.TryAddSingleton<IWarpNotificationTransport, NullNotificationTransport>();

        // In-process signal bus. Registered here (not in AddWarpServer) so Core-side publishers
        // — IPublisher, IBatchPublisher, IJobCommandService, IRecurringJobService, SagaStore —
        // can inject it from publish-only processes that never call AddWarpServer. Worker-side
        // server-task loops and the dashboard broadcaster subscribe to its channels at host
        // construction; with no subscribers the SignalXxx calls are cheap no-ops.
        services.TryAddSingleton<ServerTaskSignals<TContext>>();

        // Wakes workers for jobs committed by ANY save of TContext, not only IPublisher.SaveChangesAsync
        // (#322). Added to TContext's options in ConfigureDbContextOptions. It depends on no transport:
        // this process is woken through the signals, other processes through the announcements, which
        // the relay UseDatabasePush() registers publishes.
        services.TryAddSingleton<EnqueueAnnouncements>();
        services.TryAddSingleton<EnqueueNotificationInterceptor<TContext>>();

        // Operational-event notifier fan-out. Registered by AddWarp (not AddWarpServer) so every dispatch
        // site — the webhook executor, the saga command service, the server-side stale sweep — resolves it,
        // and so it works in any AddWarp process. Non-generic + guarded: with no IWarpNotifier registered
        // (opt.AddNotifier<T>()), DispatchAsync is a cheap no-op. See Warp.Core.Notifiers.
        services.TryAddSingleton<WarpNotifierDispatcher>();

        // Startup coordination for RequireDatabaseAtStartup: runs the database-dependent startup steps (or defers
        // them while the database is unreachable) and is the gate the server's loops wait on. Open from the start
        // in a process without a Warp server.
        services.TryAddSingleton<WarpStartupGate>();

        // Fail-fast model validation at host startup (plain IHostedService → awaited to completion
        // before the app starts). AddHostedService dedups via TryAddEnumerable, so the second AddWarp
        // call from AddWarpServer's AddServerHostCore doesn't double-register. The Publisher /
        // BatchPublisher constructor guard backstops non-hosted (raw ServiceProvider) usage.
        services.AddHostedService<WarpModelValidationService<TContext>>();

        // Per-process reporter that folds dropped-record counts (adapter/endpoint/client, §8.19/§8.21/§8.27) to
        // the durable warpsys:records-dropped stat and raises a throttled RecordsDropped event, so a saturated
        // lossy pipeline is visible in Warp's own dashboard + alertable without an OTel backend. AddHostedService
        // dedups via TryAddEnumerable; it is idle (no DB work) when nothing has been dropped.
        services.AddHostedService<DroppedRecordReporter<TContext>>();

        // IWarpSqlQueries<TContext> is registered by the provider package (Warp.PostgreSql /
        // Warp.SqlServer) via their UsePostgreSql / UseSqlServer builder extensions.
        return services;
    }

    // Warp's own context (rule 2.14), registered in every AddWarp process and pooled. A server leases it as
    // IWarpServerContext (AddServerHostCore); the dashboard query, command and admin services and the background
    // writers (#344, #376) lease their own as IWarpContext, never the application's TContext (whose interceptors,
    // logging, retry strategy and pool are the application's). Only a registered Warp provider configures it: without
    // one that runs on TContext's database, the first lease throws (WarpContextOptions.Configure), never registration,
    // so a publisher-only process starts and publishes on TContext. Nothing connects or builds a model until a service
    // is first used.
    private static void AddWarpContext<TContext>(IServiceCollection services)
        where TContext : DbContext
    {
        // Resolved physical names for Warp's own context. Default impl reads TContext's model once (the single
        // place TContext is touched); the context consumes the abstraction.
        services.TryAddSingleton<IWarpServerModelNames>(sp =>
            new WarpServerModelNames<TContext>(sp.GetRequiredService<IServiceScopeFactory>()));

        WarpContextOptions.Register<WarpContext<TContext>>(
            services,
            (sp, options) =>
            {
                var logging = sp.GetService<WarpCommandLogging>();
                WarpContextOptions.Configure(
                    options,
                    sp,
                    sp.GetService<IWarpServerContextConfigurator>(),
                    sp.GetRequiredService<WarpDatabaseConnection<TContext>>().Options,
                    demoteCommandLogging: logging is null || !logging.Enabled);
            });

        services.TryAddScoped<IWarpContext>(x => WarpContextHandle.Lease(
            x.GetRequiredService<IDbContextFactory<WarpContext<TContext>>>(),
            WarpContextOptions.CommandTimeoutOf(x.GetRequiredService<WarpDatabaseConnection<TContext>>().Options)));
    }

    // Fails fast when TContext isn't registered as Scoped. The common cause is the user
    // calling AddDbContextFactory<TContext> instead of AddDbContext<TContext>: the factory
    // overload registers IDbContextFactory<TContext> but not TContext itself, so every
    // scoped Warp service that takes TContext via constructor injection blows up at first
    // resolve. Catching this at AddWarp time turns a silent runtime crash into a clear
    // startup error with the fix in the message.
    private static void EnsureDbContextRegisteredAsScoped<TContext>(IServiceCollection services)
        where TContext : DbContext
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(TContext)) ?? throw new InvalidOperationException(
                $"AddWarp<{typeof(TContext).Name}>() requires {typeof(TContext).Name} to be registered " +
                $"via services.AddDbContext<{typeof(TContext).Name}>(...). If you're using " +
                $"AddDbContextFactory<{typeof(TContext).Name}>(...) (e.g. for Blazor / design-time tooling), " +
                $"also call AddDbContext<{typeof(TContext).Name}>(...) so Warp's scoped services can resolve " +
                "the context. For design-time tooling (dotnet ef migrations), the migrations host must " +
                "use a real Host builder that calls AddDbContext — Warp's model customizer wires in via " +
                $"DbContextOptions<{typeof(TContext).Name}>, which AddDbContextFactory does not expose to " +
                "design-time tooling.");
        if (descriptor.Lifetime != ServiceLifetime.Scoped)
        {
            throw new InvalidOperationException(
                $"AddWarp<{typeof(TContext).Name}>() requires a Scoped {typeof(TContext).Name} registration; " +
                $"got {descriptor.Lifetime}. AddDbContext<TContext>(...) registers Scoped by default — " +
                "do not override the lifetime when using Warp.");
        }
    }

    // Strips IRequestHandler / IJobHandler / IMessageHandler / IStreamRequestHandler
    // registrations whose implementation type lives in an excluded assembly. Called once
    // after WarpGeneratedHandlerRegistry.ApplyAll. No-op when no assemblies are excluded.
    private static void RemoveExcludedHandlerRegistrations(IServiceCollection services)
    {
        var optionsDescriptor = services.LastOrDefault(d => d.ServiceType == typeof(IOptions<WarpConfiguration>));
        if (optionsDescriptor?.ImplementationInstance is not IOptions<WarpConfiguration> optionsInstance)
        {
            return;
        }

        var excluded = optionsInstance.Value.ExcludedHandlerAssemblies;
        if (excluded.Count == 0)
        {
            return;
        }

        for (var i = services.Count - 1; i >= 0; i--)
        {
            var descriptor = services[i];
            if (!descriptor.ServiceType.IsGenericType)
            {
                continue;
            }

            var def = descriptor.ServiceType.GetGenericTypeDefinition();
            if (def != typeof(Handlers.IRequestHandler<,>)
                && def != typeof(Handlers.IJobHandler<>)
                && def != typeof(Handlers.IMessageHandler<>)
                && def != typeof(Handlers.IStreamRequestHandler<,>))
            {
                continue;
            }

            var implType = descriptor.ImplementationType;
            if (implType is null)
            {
                continue;
            }

            if (excluded.Contains(implType.Assembly))
            {
                services.RemoveAt(i);
            }
        }
    }

    private static void ConfigureDbContextOptions<TContext>(IServiceCollection services)
        where TContext : DbContext
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(DbContextOptions<TContext>));
        if (descriptor?.ImplementationFactory == null)
        {
            // Nothing to wrap: read the registered options as they are.
            services.TryAddSingleton(sp => new WarpDatabaseConnection<TContext>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                x => x.GetRequiredService<DbContextOptions<TContext>>()));

            return;
        }

        var originalFactory = descriptor.ImplementationFactory;

        // Captured from the application's own factory, before the wrap below. TryAdd: AddWarp runs twice
        // under AddWarpServer, and the second call would see the first call's wrap as its "original".
        services.TryAddSingleton(sp => new WarpDatabaseConnection<TContext>(
            sp.GetRequiredService<IServiceScopeFactory>(),
            x => (DbContextOptions<TContext>)originalFactory(x)));

        services.Remove(descriptor);
        services.Add(ServiceDescriptor.Describe(
            typeof(DbContextOptions<TContext>),
            sp =>
            {
                var options = (DbContextOptions<TContext>)originalFactory(sp);
                var builder = new DbContextOptionsBuilder<TContext>(options);
                builder.AddWarpInterceptors();
                AddEnqueueNotificationInterceptor(builder, sp);
                AddApplicationContextInterceptors(builder, sp);
                builder.ReplaceService<IModelCustomizer, WarpModelCustomizer>();
                KeyModelByWarpConfiguration(builder);
                return builder.Options;
            },
            descriptor.Lifetime));
    }

    // WarpModelCustomizer completes TContext's model from the host's schema and entity configurators, so two hosts
    // in one process on the same TContext with another schema must not share it: key the model by them. An
    // application that keys its model itself (its own IModelCacheKeyFactory, the schema-per-tenant pattern) owns
    // the key, and is left alone.
    private static void KeyModelByWarpConfiguration(DbContextOptionsBuilder builder)
    {
        var replaced = builder.Options.FindExtension<CoreOptionsExtension>()?.ReplacedServices;
        if (replaced != null && replaced.Keys.Any(x => x.Item1 == typeof(IModelCacheKeyFactory)))
        {
            return;
        }

        builder.ReplaceService<IModelCacheKeyFactory, WarpModelCacheKeyFactory>();
    }

    // TContext only: the server context (AddWarpInterceptors in Warp.Worker) must not get it — server
    // tasks dispatch their own notifications post-commit (§2.14/§8.25). AddWarp runs twice under
    // AddWarpServer, which wraps this factory twice, so the instance is added at most once.
    private static void AddEnqueueNotificationInterceptor<TContext>(DbContextOptionsBuilder<TContext> builder, IServiceProvider sp)
        where TContext : DbContext
    {
        var interceptor = sp.GetRequiredService<EnqueueNotificationInterceptor<TContext>>();
        var existing = builder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (existing != null && existing.Contains(interceptor))
        {
            return;
        }

        builder.AddInterceptors(interceptor);
    }

    // A provider's interceptors for TContext (IWarpApplicationContextInterceptors). Singletons that need nothing resolved,
    // so reading them while TContext's options are built cannot deadlock (#322); none registered adds nothing. Each is
    // added at most once: AddWarp wraps this factory twice under AddWarpServer.
    private static void AddApplicationContextInterceptors<TContext>(DbContextOptionsBuilder<TContext> builder, IServiceProvider sp)
        where TContext : DbContext
    {
        foreach (var source in sp.GetServices<IWarpApplicationContextInterceptors>())
        {
            foreach (var interceptor in source.Interceptors)
            {
                var existing = builder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
                if (existing == null || !existing.Contains(interceptor))
                {
                    builder.AddInterceptors(interceptor);
                }
            }
        }
    }

    public static DbContextOptionsBuilder AddWarpInterceptors(this DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(_saveChangesInterceptor);

        return optionsBuilder;
    }

    public static void AddOutboxStateEntity(this ModelBuilder modelBuilder, string? schema = "warp")
    {
        AddJobEntity(modelBuilder, schema);
        AddRecurringJobEntity(modelBuilder, schema);
        AddRecurringJobLogEntity(modelBuilder, schema);
        AddServerEntity(modelBuilder, schema);
        AddWorkerEntity(modelBuilder, schema);
        AddWorkerGroupEntity(modelBuilder, schema);
        AddJobLogEntity(modelBuilder, schema);
        AddStatisticEntity(modelBuilder, schema);
        AddCounterEntity(modelBuilder, schema);
        AddServerTaskEntity(modelBuilder, schema);
        AddClusterTaskEntity(modelBuilder, schema);
        AddServerLogEntity(modelBuilder, schema);
        AddBackgroundServiceDefinitionEntity(modelBuilder, schema);
        AddBackgroundServiceInstanceEntity(modelBuilder, schema);
        AddBackgroundServiceLeaseEntity(modelBuilder, schema);
        AddBackgroundServiceLogEntity(modelBuilder, schema);
        AddAdapterDefinitionEntity(modelBuilder, schema);
        AddAdapterCallLogEntity(modelBuilder, schema);
        AddWebhookDeliveryEntity(modelBuilder, schema);
        AddWebhookEndpointEntity(modelBuilder, schema);
        AddEndpointCallLogEntity(modelBuilder, schema);
        AddClientEventLogEntity(modelBuilder, schema);
        AddApplicationInstanceEntity(modelBuilder, schema);
        AddApplicationInstanceLogEntity(modelBuilder, schema);
        AddApplicationDeployEntity(modelBuilder, schema);
        AddErrorGroupEntity(modelBuilder, schema);
        AddErrorGroupReleaseEntity(modelBuilder, schema);
        AddErrorOccurrenceEntity(modelBuilder, schema);
        AddSloDefinitionEntity(modelBuilder, schema);
        AddSloEvaluationEntity(modelBuilder, schema);
        AddMetricPointEntity(modelBuilder, schema);
        AddMetricInstrumentEntity(modelBuilder, schema);
        AddMetricBoardEntity(modelBuilder, schema);
        AddMetricBoardTileEntity(modelBuilder, schema);
        AddMetricAnnotationEntity(modelBuilder, schema);
        AddReceivedMessageEntity(modelBuilder, schema);
        AddSentMessageEntity(modelBuilder, schema);
    }

    private static void AddJobEntity(ModelBuilder modelBuilder, string? schema)
    {
        var job = modelBuilder.Entity<Job>();

        job.Property(p => p.Id);
        job.HasKey(p => p.Id);

        // Every enum property in the Warp model pins its provider type to int, on purpose. A consuming
        // context is free to declare `configurationBuilder.Properties<Enum>().HaveConversion<string>()`
        // in ConfigureConventions, and TContext owns the schema — so without an explicit pin that
        // convention makes these columns text. Two things then break at once: the provider claim SQL
        // bakes integer literals in (`"current_state" = 1`), and WarpContext mirrors names only,
        // so it keeps mapping the column as int and emits integer literals against text. Nothing would
        // execute. Explicit fluent configuration outranks a convention, so pinning here is the fix.
        job.Property(p => p.Kind).HasConversion<int>();
        job.Property(p => p.Type);
        job.Property(p => p.Message);
        job.Property(p => p.CreateTime);
        job.Property(p => p.ScheduleTime);
        job.Property(p => p.CurrentState).HasConversion<int>();
        job.Property(p => p.Queue);
        job.Property(p => p.ParentJobId);
        job.Property(p => p.HandlerType);
        job.Property(p => p.ExpireAt);
        job.Property(p => p.LastKeepAlive);

        // A concurrency token on Warp's own context only (WarpContext, #347), not here: it applies to every EF
        // update of a job in the context that has it, and the application's own updates of a job are not Warp's
        // to fence. (The SQL Server bulk-requeue deadlock once blamed on it was the requeue's set-based update
        // running through a secondary index; locking the rows in id order fixed it, 22161eaf.)
        job.Property(p => p.RunId);
        job.Property(p => p.TraceId);
        job.Property(p => p.SpawnedByJobId);
        job.Property(p => p.JobCount);
        job.Property(p => p.ContinuationOptions).HasConversion<int>();

        job.HasMany(x => x.ChildJobs)
            .WithOne(x => x.ParentJob)
            .HasForeignKey(x => x.ParentJobId);

        // Worker fetch: Kind + State + Queue + ScheduleTime. This index and the next, the scheduled and
        // the expiry ones are made PARTIAL by WarpPartialIndexes once the model is built (rule 6.15), so
        // a state transition writes no entry into an index whose readers never look for the new state.
        job.HasIndex(p => new { p.Kind, p.CurrentState, p.Queue, p.ScheduleTime });

        // Child job queries + failed children check during completion. It also carries Kind (INCLUDE on PostgreSQL and
        // SQL Server), so the batch list and the child counts, which ask for a parent's children of one kind, read no job
        // row: on SQL Server the batch list was a key lookup per child. Core references no provider, so the INCLUDE is
        // the providers' own annotation, by name; each ignores the other's and SQLite has none (as the client event index
        // below). WarpJobIndexes reads it back for RecreateWarpJobIndexesOnline.
        job.HasIndex(p => new { p.ParentJobId, p.CurrentState })
            .HasAnnotation(WarpJobIndexes.NpgsqlIncludeAnnotation, WarpJobIndexes.ParentIndexIncluded)
            .HasAnnotation(WarpJobIndexes.SqlServerIncludeAnnotation, WarpJobIndexes.ParentIndexIncluded);

        // Dashboard listing pages: filter by Kind (+ CurrentState) and page ORDER BY CreateTime DESC.
        // JobQueryService.Jobs() pins Kind = Job and every list adds a state filter, so this index
        // supplies both the filter and the ordering and the page stops after `take` rows. The finished lists
        // (Completed/Failed/Deleted) sort by finish time only up to JobQueryService.FinishedOrderLimit jobs; a
        // longer one is ordered by CreateTime, then Id, off this index (JobQueryService.ToFinishedPageAsync).
        // Id is its last key so that order is the index's own: the children of a batch share one create time,
        // and without Id PostgreSQL read every job of such a tie and sorted it to return one page. On SQL Server
        // the clustered key (Id) already ends every nonclustered index, so the index there is the same either way.
        //
        // DO NOT DROP IT to speed up the worker claim. It is tempting: profiling a job backlog shows
        // this index reading ~14,000 tuples per scan and accounting for ~98% of all buffer traffic,
        // and dropping it measurably improves the claim (155s -> 12s of claim execution, 119.7M ->
        // 4.8M blocks, over 100k jobs). That is real, and it is still the wrong fix — the traffic is
        // the claim borrowing this index, not this index doing its own job badly.
        //
        // The claim filters Kind = Job AND CurrentState = Enqueued AND Queue = ANY($1) and orders by
        // Queue, ScheduleTime. The planner estimates ONE row for that predicate and actually gets
        // thousands, so it believes a scan-plus-Sort is cheap. A Sort cannot stop early — it must
        // consume its whole input before emitting a row — so LIMIT buys nothing and the claim reads
        // the entire enqueued range to return one job. Deleting this index only removes the plan the
        // planner escapes to; the misestimate that sends it there remains, and the dashboard's list
        // pages lose their index.
        //
        // Measured and REFUTED as fixes for that misestimate, so they need not be retried: autovacuum
        // tuning, more frequent ANALYZE, extended statistics on (Kind, CurrentState, Queue), a partial
        // index matching the claim predicate (verified used, ~31.5k scans, and still no change to the
        // misestimate; the claim index IS partial now, rule 6.15, but for write cost, not for this), and
        // plan_cache_mode = force_custom_plan. Reproduce any of it with
        // `Warp.ServerBenchmarks -- load --tune=...`.
        job.HasIndex(p => new { p.Kind, p.CurrentState, p.CreateTime, p.Id });

        // ScheduledJobActivation's UPDATE ... WHERE CurrentState = Scheduled AND ScheduleTime <= now.
        // It deliberately does NOT filter on Kind — Publisher parks a delayed ITimeoutMessage as
        // Kind=Message in Scheduled (the saga-timeout mechanism), so narrowing the predicate to
        // Kind=Job to reuse the (Kind, CurrentState, ...) index would strand every saga timeout
        // forever. Without a CurrentState-leading index the planner falls back to the
        // (Kind, CurrentState, CreateTime) index on CurrentState alone, then heap-fetches EVERY
        // scheduled row and discards the future-dated ones. Measured on 250k rows / 5,675 scheduled:
        // 31.8ms, 2,686 buffers, "Rows Removed by Filter: 2,841" per tick. With this index the
        // predicate is fully covered: 0.35ms, 4 buffers, zero rows discarded.
        //
        // The cost scales with the number of rows sitting in Scheduled, NOT with total table size.
        // Write cost is one more index entry per insert and per state transition (+17.8% on a bulk
        // insert, +8.9% on a bulk state flip, ~5us of DB time over a job's whole lifetime).
        //
        // There is no jobs/sec break-even: write cost scales with the job rate and read cost scales
        // with the Scheduled backlog, which is itself proportional to the job rate, so throughput
        // cancels. The deciding variable is how LONG work sits in Scheduled — and Warp's own
        // defaults (retry [15,60,300], webhook retries [1m,10m,1h,6h], saga timeouts, rate-limit
        // Wait reschedules) keep that backlog large. A deployment with none of those gains little.
        // See docs/perf-results.md (2026-08-07) for the EXPLAIN output. Also serves the dashboard's
        // "scheduled jobs" listing.
        job.HasIndex(p => new { p.CurrentState, p.ScheduleTime });

        job.HasIndex(p => p.ExpireAt);
        job.HasIndex(p => p.TraceId);

        job.Property(p => p.CancellationMode).HasConversion<int>();

        job.Property(p => p.Metadata);

        job.Property(p => p.Application).HasMaxLength(200);

        job.Metadata.SetSchema(schema);
    }

    private static void AddRecurringJobEntity(ModelBuilder modelBuilder, string? schema)
    {
        var recurringJob = modelBuilder.Entity<RecurringJob>();

        recurringJob.Property(p => p.Id);
        recurringJob.HasKey(p => p.Id);

        recurringJob.Property(p => p.Name);
        recurringJob.HasIndex(p => p.Name).IsUnique();

        recurringJob.Property(p => p.Cron);
        recurringJob.Property(p => p.Queue);
        recurringJob.Property(p => p.CreatedAt);
        recurringJob.Property(p => p.NextExecution);
        recurringJob.Property(p => p.LastExecution);

        recurringJob.Property(p => p.DisabledAt);

        recurringJob.Property(p => p.Version).IsConcurrencyToken();

        recurringJob.Metadata.SetSchema(schema);
    }

    private static void AddRecurringJobLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<RecurringJobLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.RecurringJobId);
        log.Property(p => p.JobId);
        log.Property(p => p.Skipped);
        log.Property(p => p.FinalState).HasConversion<int>();
        log.Property(p => p.CreatedAt);

        log.HasIndex(p => p.RecurringJobId);

        log.HasIndex(p => p.JobId);
        log.HasOne(p => p.Job).WithMany().HasForeignKey(p => p.JobId).OnDelete(DeleteBehavior.SetNull);

        log.Metadata.SetSchema(schema);
    }

    private static void AddServerEntity(ModelBuilder modelBuilder, string? schema)
    {
        var server = modelBuilder.Entity<Server>();

        server.Property(p => p.Id);
        server.HasKey(p => p.Id);

        server.Property(p => p.StartedTime);

        server.Property(p => p.LastHeartbeatTime);

        server.Property(p => p.ServiceCount);

        server.Property(p => p.PausedAt);

        server.Property(p => p.CoordinationVersion);

        server.Property(p => p.Application).HasMaxLength(200);
        server.Property(p => p.Version).HasMaxLength(200);
        server.Property(p => p.Environment).HasMaxLength(200);

        server.Metadata.SetSchema(schema);
    }

    private static void AddWorkerEntity(ModelBuilder modelBuilder, string? schema)
    {
        var worker = modelBuilder.Entity<Worker>();

        worker.Property(p => p.Id);
        worker.HasKey(p => p.Id);

        worker.Property(p => p.ServerId);
        worker.Property(p => p.StartedTime);
        worker.Property(p => p.LastHeartbeatTime);
        worker.Property(p => p.WorkerGroupId);

        worker.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId);

        worker.HasOne(p => p.WorkerGroup)
            .WithMany()
            .HasForeignKey(p => p.WorkerGroupId);

        worker.Metadata.SetSchema(schema);
    }

    private static void AddWorkerGroupEntity(ModelBuilder modelBuilder, string? schema)
    {
        var wg = modelBuilder.Entity<WorkerGroup>();

        wg.Property(p => p.Id);
        wg.HasKey(p => p.Id);

        wg.Property(p => p.ServerId);
        wg.Property(p => p.WorkerCount);
        wg.Property(p => p.Queues);
        wg.Property(p => p.PollingIntervalMs);
        wg.Property(p => p.PausedAt);

        wg.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId);

        wg.Metadata.SetSchema(schema);
    }

    private static void AddJobLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var jobLog = modelBuilder.Entity<JobLog>();

        jobLog.Property(p => p.Id);
        jobLog.HasKey(p => p.Id);

        jobLog.Property(p => p.JobId);
        jobLog.Property(p => p.EventType);
        jobLog.Property(p => p.Timestamp);
        jobLog.Property(p => p.Level);
        jobLog.Property(p => p.Message);
        jobLog.Property(p => p.Exception);
        jobLog.Property(p => p.DurationMs);
        jobLog.Property(p => p.WorkerId);
        jobLog.Property(p => p.Name).HasMaxLength(100);
        jobLog.Property(p => p.Value);

        // Composite index serving two query shapes:
        //   1. WHERE job_id = X — the by-job log listing on the detail page. Leading-column
        //      scan on the composite covers this; no separate (job_id) index needed.
        //   2. WHERE job_id = X AND event_type IN ('Completed','Failed','Deleted') ORDER BY
        //      timestamp DESC — the correlated subquery in
        //      JobQueryService.OrderByFinishedTimeDescending. Without the trailing columns
        //      the planner would table-scan the per-job slice and filter+sort in memory,
        //      which scales poorly for jobs with many log rows (handler logs, progress
        //      reports, retries).
        jobLog.HasIndex(p => new { p.JobId, p.EventType, p.Timestamp });

        // A worker's log page (DashboardStatsService.GetWorkerJobLogs: WHERE worker_id = @id ORDER BY timestamp DESC).
        // Partial: only rows a worker wrote (WarpPartialIndexes sets the filter), which the read's equality implies, so
        // the rows without a worker (created, enqueued, the server's own) cost the index nothing.
        jobLog.HasIndex(p => new { p.WorkerId, p.Timestamp });

        jobLog.Metadata.SetSchema(schema);
    }

    private static void AddStatisticEntity(ModelBuilder modelBuilder, string? schema)
    {
        var stat = modelBuilder.Entity<Statistic>();

        stat.Property(p => p.Key);
        stat.HasKey(p => p.Key);
        stat.Property(p => p.Value);

        // No seed data — Statistic rows are created by the counter aggregator on demand.
        stat.Metadata.SetSchema(schema);
    }

    private static void AddCounterEntity(ModelBuilder modelBuilder, string? schema)
    {
        var counter = modelBuilder.Entity<Counter>();

        counter.Property(p => p.Id);
        counter.HasKey(p => p.Id);
        counter.Property(p => p.Key);
        counter.Property(p => p.Value);

        counter.HasIndex(p => p.Key);

        counter.Metadata.SetSchema(schema);
    }

    private static void AddClusterTaskEntity(ModelBuilder modelBuilder, string? schema)
    {
        var task = modelBuilder.Entity<ClusterTask>();

        task.Property(p => p.Name).HasMaxLength(200);
        task.HasKey(p => p.Name);
        task.Property(p => p.IntervalSeconds);
        task.Property(p => p.NextRunAt);
        task.Property(p => p.LeaseUntil);
        task.Property(p => p.ClaimedBy);
        task.Property(p => p.ClaimedAt);
        task.Property(p => p.RunRequestedAt);
        task.Property(p => p.LastRunAt);
        task.Property(p => p.LastServerId);
        task.Property(p => p.LastStatus);
        task.Property(p => p.LastMessage);
        task.Property(p => p.LastDurationMs);

        task.Metadata.SetSchema(schema);
    }

    private static void AddServerTaskEntity(ModelBuilder modelBuilder, string? schema)
    {
        var serverTask = modelBuilder.Entity<ServerTask>();

        serverTask.Property(p => p.Id);
        serverTask.HasKey(p => p.Id);
        serverTask.Property(p => p.ServerId);
        serverTask.Property(p => p.TaskName);
        serverTask.Property(p => p.IntervalSeconds);
        serverTask.Property(p => p.LastStatus);
        serverTask.Property(p => p.LastMessage);
        serverTask.Property(p => p.LastRun);
        serverTask.Property(p => p.LastDurationMs);

        serverTask.HasOne<Server>()
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Cascade);

        serverTask.HasIndex(p => p.ServerId);

        serverTask.Metadata.SetSchema(schema);
    }

    private static void AddServerLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var serverLog = modelBuilder.Entity<ServerLog>();

        serverLog.Property(p => p.Id);
        serverLog.HasKey(p => p.Id);
        serverLog.Property(p => p.ServerId);
        serverLog.Property(p => p.ServerTaskId);
        serverLog.Property(p => p.TaskName).HasMaxLength(200);
        serverLog.Property(p => p.Status);
        serverLog.Property(p => p.Message);
        serverLog.Property(p => p.Timestamp);
        serverLog.Property(p => p.DurationMs);

        serverLog.HasOne<Server>()
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Cascade);

        serverLog.HasIndex(p => p.ServerId);
        serverLog.HasIndex(p => p.ServerTaskId);
        serverLog.HasIndex(p => p.Timestamp);

        serverLog.Metadata.SetSchema(schema);
    }

    public static void AddCircuitBreakerStateEntity(ModelBuilder modelBuilder, string? schema)
    {
        var state = modelBuilder.Entity<CircuitBreakerState>();

        state.Property(p => p.GroupKey).HasMaxLength(200).IsRequired();
        state.HasKey(p => p.GroupKey);

        state.Property(p => p.FailureCount);
        state.Property(p => p.OpenUntil);
        state.Property(p => p.LastFailureAt);
        state.Property(p => p.State).HasConversion<int>();

        state.HasIndex(p => p.OpenUntil);

        state.Metadata.SetSchema(schema);
    }

    public static void AddConcurrencyLimitEntity(ModelBuilder modelBuilder, string? schema)
    {
        var limit = modelBuilder.Entity<ConcurrencyLimit>();

        limit.Property(p => p.Name).HasMaxLength(200).IsRequired();
        limit.HasKey(p => p.Name);

        limit.Property(p => p.Limit);
        limit.Property(p => p.UpdatedAt);

        limit.Metadata.SetSchema(schema);
    }

    public static void AddRateLimitBucketEntity(ModelBuilder modelBuilder, string? schema)
    {
        var bucket = modelBuilder.Entity<RateLimitBucket>();

        bucket.Property(p => p.Name).HasMaxLength(200).IsRequired();
        bucket.HasKey(p => p.Name);

        bucket.Property(p => p.WindowStartUtc);
        bucket.Property(p => p.CurrentCount);
        bucket.Property(p => p.TimestampsJson);
        bucket.Property(p => p.UpdatedAt);
        bucket.Property(p => p.NextSlotUtc);

        // The stale-bucket sweep (8.1) deletes buckets by last update; without an index it scans the table.
        bucket.HasIndex(p => p.UpdatedAt);

        bucket.Metadata.SetSchema(schema);
    }

    public static void AddRateLimitOverrideEntity(ModelBuilder modelBuilder, string? schema)
    {
        var ovr = modelBuilder.Entity<RateLimitOverride>();

        ovr.Property(p => p.Name).HasMaxLength(200).IsRequired();
        ovr.HasKey(p => p.Name);

        ovr.Property(p => p.Count);
        ovr.Property(p => p.WindowSeconds);
        ovr.Property(p => p.UpdatedAt);

        ovr.Metadata.SetSchema(schema);
    }

    public static void AddSagaJobLinkEntity(ModelBuilder modelBuilder, string? schema)
    {
        var link = modelBuilder.Entity<SagaJobLink>();

        link.HasKey(p => new { p.SagaId, p.JobId });
        link.Property(p => p.CreatedAt);

        // Activity-log ordering: range scan on SagaId + sort by CreatedAt.
        link.HasIndex(p => new { p.SagaId, p.CreatedAt });

        // Belt-and-braces FK to SagaState. The proxy/command-service path already removes links
        // alongside the saga via the change tracker, but a DB-level cascade catches direct DB
        // intervention or any future code path that doesn't go through the staged-RemoveRange
        // pattern.
        link.HasOne<SagaState>()
            .WithMany()
            .HasForeignKey(p => p.SagaId)
            .OnDelete(DeleteBehavior.Cascade);

        link.Metadata.SetSchema(schema);
    }

    public static void AddSagaStateEntity(ModelBuilder modelBuilder, string? schema)
    {
        var sagaState = modelBuilder.Entity<SagaState>();

        sagaState.Property(p => p.Id);
        sagaState.HasKey(p => p.Id);

        sagaState.Property(p => p.Type).HasMaxLength(400).IsRequired();
        sagaState.Property(p => p.CorrelationKey).HasMaxLength(200).IsRequired();
        sagaState.Property(p => p.StateJson).IsRequired();
        sagaState.Property(p => p.CreatedAt);
        sagaState.Property(p => p.UpdatedAt);

        sagaState.Property(p => p.Version).IsConcurrencyToken();

        // One live saga per (Type, CorrelationKey). Completion deletes the row, so re-use of
        // the correlation key after completion is immediately legal — same pattern as Wolverine.
        sagaState.HasIndex(p => new { p.Type, p.CorrelationKey }).IsUnique();

        // SagaQueryService.GetStats filters WHERE CreatedAt >= todayStart for the StartedToday
        // counter. Delete-on-completion bounds the table to live sagas only, but a deployment
        // with many long-lived sagas still benefits from an index lookup over a full scan.
        sagaState.HasIndex(p => p.CreatedAt);

        sagaState.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceDefinitionEntity(ModelBuilder modelBuilder, string? schema)
    {
        var def = modelBuilder.Entity<BackgroundServiceDefinition>();

        def.Property(p => p.Name).HasMaxLength(256).IsRequired();
        def.HasKey(p => p.Name);

        def.Property(p => p.DeclaredScope).HasConversion<int>();
        def.Property(p => p.FirstSeenAt);
        def.Property(p => p.LastSeenAt);

        def.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceInstanceEntity(ModelBuilder modelBuilder, string? schema)
    {
        var inst = modelBuilder.Entity<BackgroundServiceInstance>();

        inst.HasKey(p => new { p.ServerId, p.ServiceName });

        inst.Property(p => p.ServerId);
        inst.Property(p => p.ServiceName).HasMaxLength(256).IsRequired();
        inst.Property(p => p.DeclaredScope).HasConversion<int>();
        inst.Property(p => p.Status).HasConversion<int>();
        inst.Property(p => p.StartedAt);
        inst.Property(p => p.LastHeartbeatAt);
        inst.Property(p => p.LastError).HasMaxLength(4096);
        inst.Property(p => p.LastErrorAt);
        inst.Property(p => p.RestartCount);

        // FK → Definition. Restrict: must delete instance before definition.
        inst.HasOne<BackgroundServiceDefinition>()
            .WithMany()
            .HasForeignKey(p => p.ServiceName)
            .OnDelete(DeleteBehavior.Restrict);

        // FK → Server (nav property). Restrict: ServerCleanup and StopAsync explicitly
        // delete the Instance rows before the Server row, so cascade would be redundant.
        inst.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Restrict);

        // ServerCleanup scans by ServerId to remove stale-server rows.
        inst.HasIndex(p => p.ServerId);

        inst.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceLeaseEntity(ModelBuilder modelBuilder, string? schema)
    {
        var lease = modelBuilder.Entity<BackgroundServiceLease>();

        lease.Property(p => p.ServiceName).HasMaxLength(256).IsRequired();
        lease.HasKey(p => p.ServiceName);

        lease.Property(p => p.HolderServerId);
        lease.Property(p => p.LeaseExpiresAt);

        // FK → Definition. Restrict: must delete lease before definition.
        lease.HasOne<BackgroundServiceDefinition>()
            .WithMany()
            .HasForeignKey(p => p.ServiceName)
            .OnDelete(DeleteBehavior.Restrict);

        // FK → Server via HolderServerId (nav: HolderServer). Restrict: same reasoning as Instance.
        lease.HasOne(p => p.HolderServer)
            .WithMany()
            .HasForeignKey(p => p.HolderServerId)
            .OnDelete(DeleteBehavior.Restrict);

        // ServerCleanup scans by HolderServerId to release leases held by dead servers.
        lease.HasIndex(p => p.HolderServerId);

        lease.Metadata.SetSchema(schema);
    }

    public static void AddAdapterDefinitionEntity(ModelBuilder modelBuilder, string? schema)
    {
        var def = modelBuilder.Entity<AdapterDefinition>();

        def.Property(p => p.Id);
        def.HasKey(p => p.Id);

        def.Property(p => p.Name).HasMaxLength(200).IsRequired();
        def.Property(p => p.FirstSeenAt);
        def.Property(p => p.LastSeenAt);
        def.Property(p => p.ConfigSummary).HasMaxLength(1024);
        def.Property(p => p.GroupLabel).HasMaxLength(64);
        def.Property(p => p.SharedPolicyJson);
        def.Property(p => p.SharedPolicyHash).HasMaxLength(128);
        def.Property(p => p.HasPolicyConflict);

        // Adapter name is the cluster-wide identity — one definition per name.
        def.HasIndex(p => p.Name).IsUnique();

        // ExpirationCleanup scans by LastSeenAt to remove orphaned definitions.
        def.HasIndex(p => p.LastSeenAt);

        def.Metadata.SetSchema(schema);
    }

    public static void AddAdapterCallLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<AdapterCallLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.AdapterName).HasMaxLength(200).IsRequired();
        log.Property(p => p.Operation).HasMaxLength(200).IsRequired();
        log.Property(p => p.GroupName).HasMaxLength(200);
        log.Property(p => p.Timestamp);
        log.Property(p => p.DurationMs);
        log.Property(p => p.Attempts);
        log.Property(p => p.Outcome).HasConversion<int>();
        log.Property(p => p.StatusCode);
        log.Property(p => p.ExceptionType).HasMaxLength(512);
        log.Property(p => p.ExceptionMessage).HasMaxLength(4096);
        log.Property(p => p.RequestSummary).HasMaxLength(2048);
        log.Property(p => p.RequestHeaders);
        log.Property(p => p.ResponseHeaders);
        log.Property(p => p.RequestBody);
        log.Property(p => p.ResponseBody);
        log.Property(p => p.MachineName).HasMaxLength(256).IsRequired();
        log.Property(p => p.TraceId).HasMaxLength(64);
        log.Property(p => p.TagsJson);
        log.Property(p => p.CorrelationId).HasMaxLength(200);
        log.Property(p => p.Application).HasMaxLength(200);
        log.Property(p => p.ExpireAt);

        // Per-adapter recent-calls listing.
        log.HasIndex(p => new { p.AdapterName, p.Timestamp });

        // Per-group recent-calls listing / stats.
        log.HasIndex(p => new { p.AdapterName, p.GroupName, p.Timestamp });

        // Domain-record lookup by correlation id (e.g. webhook delivery attempts).
        log.HasIndex(p => new { p.AdapterName, p.CorrelationId });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddEndpointCallLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<EndpointCallLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.Method).HasMaxLength(16).IsRequired();
        log.Property(p => p.RouteTemplate).HasMaxLength(1024).IsRequired();
        log.Property(p => p.Operation).HasMaxLength(200).IsRequired();
        log.Property(p => p.GroupName).HasMaxLength(200);
        log.Property(p => p.Timestamp);
        log.Property(p => p.DurationMs);
        log.Property(p => p.Outcome).HasConversion<int>();
        log.Property(p => p.StatusCode);
        log.Property(p => p.RemoteIp).HasMaxLength(64);
        log.Property(p => p.Session).HasMaxLength(128);
        log.Property(p => p.UserAgent).HasMaxLength(1024);
        log.Property(p => p.User).HasMaxLength(256);
        log.Property(p => p.ExceptionType).HasMaxLength(512);
        log.Property(p => p.ExceptionMessage).HasMaxLength(4096);
        log.Property(p => p.RequestHeaders);
        log.Property(p => p.ResponseHeaders);
        log.Property(p => p.RequestBody);
        log.Property(p => p.ResponseBody);
        log.Property(p => p.MachineName).HasMaxLength(256).IsRequired();
        log.Property(p => p.TraceId);
        log.Property(p => p.TagsJson);
        log.Property(p => p.Application).HasMaxLength(200);
        log.Property(p => p.ExpireAt);

        // Per-endpoint recent-calls listing (identity = method + route template).
        log.HasIndex(p => new { p.Method, p.RouteTemplate, p.Timestamp });

        // Request→jobs drill-down joins jobs on the shared trace id.
        log.HasIndex(p => p.TraceId);

        // Session-timeline query (all server calls a browser session made).
        log.HasIndex(p => new { p.Session, p.Timestamp });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddClientEventLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<ClientEventLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.Application).HasMaxLength(200);
        log.Property(p => p.Type).HasConversion<int>();
        log.Property(p => p.Name).HasMaxLength(512);
        log.Property(p => p.Level).HasMaxLength(32);
        log.Property(p => p.Message).HasMaxLength(4096);
        log.Property(p => p.Stack);
        log.Property(p => p.Value);
        log.Property(p => p.Url).HasMaxLength(2048);
        log.Property(p => p.TraceId);
        log.Property(p => p.SessionId).HasMaxLength(128);
        log.Property(p => p.Release).HasMaxLength(128);
        log.Property(p => p.UserAgent).HasMaxLength(1024);
        log.Property(p => p.RemoteIp).HasMaxLength(64);
        log.Property(p => p.Properties);
        log.Property(p => p.Breadcrumbs);
        log.Property(p => p.Timestamp);
        log.Property(p => p.ReceivedAt);
        log.Property(p => p.ExpireAt);
        log.Property(p => p.Fingerprint).HasMaxLength(64);

        // Per-application recent-events listing. It carries what a frontend's page counts by, so those reads stay off the
        // wide rows (§8.27). Core references no provider, so the INCLUDE is the providers' own annotation, by name; each
        // ignores the other's (SQLite has none). Type is in the key, not only included, so the index has a name of its
        // own: an upgrade creates it beside the plain (Application, Timestamp) index it replaces, never in its place.
        string[] included = [nameof(ClientEventLog.SessionId), nameof(ClientEventLog.Release), nameof(ClientEventLog.Fingerprint)];
        log.HasIndex(p => new { p.Application, p.Timestamp, p.Type })
            .HasAnnotation("Npgsql:IndexInclude", included)
            .HasAnnotation("SqlServer:Include", included);

        // Filter the event stream by kind.
        log.HasIndex(p => new { p.Type, p.Timestamp });

        // The stored events of one issue in one application, newest first.
        log.HasIndex(p => new { p.Application, p.Fingerprint, p.Timestamp });

        // Session-timeline query (all events for one browser session, chronological).
        log.HasIndex(p => new { p.SessionId, p.Timestamp });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddErrorGroupEntity(ModelBuilder modelBuilder, string? schema)
    {
        var group = modelBuilder.Entity<ErrorGroup>();

        group.Property(p => p.Id);
        group.HasKey(p => p.Id);

        group.Property(p => p.Fingerprint).HasMaxLength(64);
        group.Property(p => p.Source).HasConversion<int>();
        group.Property(p => p.Kind).HasConversion<int>();
        group.Property(p => p.ExceptionType).HasMaxLength(512);
        group.Property(p => p.Title).HasMaxLength(512);
        group.Property(p => p.Culprit).HasMaxLength(512);
        group.Property(p => p.StatusCode);
        group.Property(p => p.Application).HasMaxLength(200);
        group.Property(p => p.FirstSeenAt);
        group.Property(p => p.LastSeenAt);
        group.Property(p => p.Count);
        group.Property(p => p.LastSample);
        group.Property(p => p.SampleTraceId);
        group.Property(p => p.FirstSeenVersion).HasMaxLength(200);
        group.Property(p => p.LastSeenVersion).HasMaxLength(200);
        group.Property(p => p.Environment).HasMaxLength(200);
        group.Property(p => p.RecentSamples);
        group.Property(p => p.Status).HasConversion<int>();
        group.Property(p => p.StatusChangedAt);
        group.Property(p => p.ExpireAt);

        // One row per fingerprint — the upsert lookup key and the URL id.
        group.HasIndex(p => p.Fingerprint).IsUnique();

        // Issues list: filter by source/status, order by recency.
        group.HasIndex(p => new { p.Source, p.Status, p.LastSeenAt });

        // ExpirationCleanup range scan on expiry.
        group.HasIndex(p => p.ExpireAt);

        group.Metadata.SetSchema(schema);
    }

    public static void AddErrorGroupReleaseEntity(ModelBuilder modelBuilder, string? schema)
    {
        var release = modelBuilder.Entity<ErrorGroupRelease>();

        release.Property(p => p.Id);
        release.HasKey(p => p.Id);

        release.Property(p => p.ErrorGroupId);
        release.Property(p => p.Application).HasMaxLength(200).IsRequired();
        release.Property(p => p.Release).HasMaxLength(200).IsRequired();
        release.Property(p => p.FirstSeenAt);

        release.HasOne<ErrorGroup>()
            .WithMany()
            .HasForeignKey(p => p.ErrorGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        // Not unique: a case-insensitive database would refuse "1.0-RC" beside "1.0-rc", and a browser sends both if it
        // likes. The aggregator is the only writer and compares in memory.
        release.HasIndex(p => p.ErrorGroupId);

        release.Metadata.SetSchema(schema);
    }

    public static void AddErrorOccurrenceEntity(ModelBuilder modelBuilder, string? schema)
    {
        var occurrence = modelBuilder.Entity<ErrorOccurrence>();

        occurrence.Property(p => p.Id);
        occurrence.HasKey(p => p.Id);

        occurrence.Property(p => p.Source).HasConversion<int>();
        occurrence.Property(p => p.Kind).HasConversion<int>();
        occurrence.Property(p => p.ExceptionType).HasMaxLength(512);
        occurrence.Property(p => p.Message).HasMaxLength(4096);
        occurrence.Property(p => p.Stack);
        occurrence.Property(p => p.Culprit).HasMaxLength(512);
        occurrence.Property(p => p.StatusCode);
        occurrence.Property(p => p.TraceId);
        occurrence.Property(p => p.JobId);
        occurrence.Property(p => p.Application).HasMaxLength(200);
        occurrence.Property(p => p.Version).HasMaxLength(200);
        occurrence.Property(p => p.Environment).HasMaxLength(200);
        occurrence.Property(p => p.Timestamp);

        // The aggregator drains oldest-first; the orphan sweep ranges on the same column.
        occurrence.HasIndex(p => p.Timestamp);

        occurrence.Metadata.SetSchema(schema);
    }

    public static void AddSloDefinitionEntity(ModelBuilder modelBuilder, string? schema)
    {
        var slo = modelBuilder.Entity<SloDefinition>();

        slo.Property(p => p.Id);
        slo.HasKey(p => p.Id);

        slo.Property(p => p.Name).HasMaxLength(200);
        slo.Property(p => p.Kind).HasConversion<int>();
        slo.Property(p => p.Dimension).HasMaxLength(200);
        slo.Property(p => p.Application).HasMaxLength(200);
        slo.Property(p => p.TargetValue);
        slo.Property(p => p.Percentile);
        slo.Property(p => p.WindowSeconds);
        slo.Property(p => p.Enabled);
        slo.Property(p => p.TagFilter).HasMaxLength(512);
        slo.Property(p => p.SecondaryMetric).HasMaxLength(128);
        slo.Property(p => p.SecondaryTagFilter).HasMaxLength(512);
        slo.Property(p => p.RatioTag).HasMaxLength(64);
        slo.Property(p => p.GoodValues).HasMaxLength(512);
        slo.Property(p => p.BadValues).HasMaxLength(512);
        slo.Property(p => p.BaselineDays);
        slo.Property(p => p.Comparison).HasConversion<int>();
        slo.Property(p => p.GaugeAggregate).HasConversion<int>();
        slo.Property(p => p.CreatedAt);
        slo.Property(p => p.UpdatedAt);

        // Lookup for the config-seed / command upsert existence check. Not unique at the DB level —
        // nullable Application/Percentile make NULL-uniqueness diverge across providers (Postgres treats
        // NULLs as distinct, SqlServer as equal), so uniqueness is enforced in the seed/command layer
        // (query-by-key then upsert), mirroring the ErrorGroupAggregator's fingerprint upsert.
        slo.HasIndex(p => new { p.Kind, p.Dimension, p.Application });

        slo.Metadata.SetSchema(schema);
    }

    public static void AddSloEvaluationEntity(ModelBuilder modelBuilder, string? schema)
    {
        var eval = modelBuilder.Entity<SloEvaluation>();

        // PK is the owning definition id — one rolling-status row per objective (1:1), upserted each tick. It is
        // the FK (caller-supplied), NOT auto-generated, so it must not be a SqlServer IDENTITY column.
        eval.Property(p => p.SloDefinitionId).ValueGeneratedNever();
        eval.HasKey(p => p.SloDefinitionId);

        eval.Property(p => p.Attainment);
        eval.Property(p => p.BudgetRemaining);
        eval.Property(p => p.BurnRateShort);
        eval.Property(p => p.BurnRateLong);
        eval.Property(p => p.State).HasConversion<int>();
        eval.Property(p => p.AcknowledgedUntil);
        eval.Property(p => p.LastEvaluatedAt);

        eval.Metadata.SetSchema(schema);
    }

    public static void AddMetricPointEntity(ModelBuilder modelBuilder, string? schema)
    {
        var point = modelBuilder.Entity<MetricPoint>();

        point.Property(p => p.Id);
        point.HasKey(p => p.Id);

        point.Property(p => p.Instrument).HasMaxLength(128);
        point.Property(p => p.Application).HasMaxLength(128);
        point.Property(p => p.Version).HasMaxLength(128);
        point.Property(p => p.Tags).HasMaxLength(512);
        point.Property(p => p.Tier).HasConversion<int>();
        point.Property(p => p.BucketStart);
        point.Property(p => p.Count);
        point.Property(p => p.Sum);
        point.Property(p => p.Min);
        point.Property(p => p.Max);
        point.Property(p => p.Buckets).HasMaxLength(512);
        point.Property(p => p.Bounds).HasMaxLength(256);
        point.Property(p => p.Compacted);

        // Reads: one instrument, one tier, a time range.
        point.HasIndex(p => new { p.Instrument, p.Tier, p.BucketStart });

        // The rollup's scans: uncompacted rows of a tier, oldest bucket first.
        point.HasIndex(p => new { p.Tier, p.Compacted, p.BucketStart });

        point.Metadata.SetSchema(schema);
    }

    public static void AddMetricInstrumentEntity(ModelBuilder modelBuilder, string? schema)
    {
        var instrument = modelBuilder.Entity<MetricInstrument>();

        // The PK is the instrument name — caller-supplied, never generated.
        instrument.Property(p => p.Name).HasMaxLength(128).ValueGeneratedNever();
        instrument.HasKey(p => p.Name);

        instrument.Property(p => p.Meter).HasMaxLength(128);
        instrument.Property(p => p.Kind).HasConversion<int>();
        instrument.Property(p => p.Unit).HasMaxLength(32);
        instrument.Property(p => p.Description).HasMaxLength(256);
        instrument.Property(p => p.Bounds).HasMaxLength(256);
        instrument.Property(p => p.TagKeys).HasMaxLength(256);
        instrument.Property(p => p.FirstSeenAt);
        instrument.Property(p => p.LastSeenAt);
        instrument.Property(p => p.CollapsedAt);
        instrument.Property(p => p.CollapsedTags).HasMaxLength(256);

        instrument.Metadata.SetSchema(schema);
    }

    public static void AddMetricBoardTileEntity(ModelBuilder modelBuilder, string? schema)
    {
        var tile = modelBuilder.Entity<MetricBoardTile>();

        tile.Property(p => p.Id);
        tile.HasKey(p => p.Id);

        tile.Property(p => p.BoardId);
        tile.Property(p => p.Name).HasMaxLength(200);
        tile.Property(p => p.Position);
        tile.Property(p => p.Instrument).HasMaxLength(128);
        tile.Property(p => p.Application).HasMaxLength(200);
        tile.Property(p => p.TagFilter).HasMaxLength(512);
        tile.Property(p => p.Kind).HasConversion<int>();
        tile.Property(p => p.ChartQuery).HasMaxLength(2000);
        tile.Property(p => p.SloDefinitionId);
        tile.Property(p => p.RatioTag).HasMaxLength(64);
        tile.Property(p => p.GoodValues).HasMaxLength(512);
        tile.Property(p => p.BadValues).HasMaxLength(512);
        tile.Property(p => p.GaugeAggregate).HasConversion<int>();
        tile.Property(p => p.StatusRule).HasConversion<int>();
        tile.Property(p => p.Comparison).HasConversion<int>();
        tile.Property(p => p.Threshold);
        tile.Property(p => p.BaselineDays);
        tile.Property(p => p.MaxDeviation);
        tile.Property(p => p.DeviationDirection).HasConversion<int>();
        tile.Property(p => p.CreatedAt);
        tile.Property(p => p.UpdatedAt);

        // A board is a handful of rows read whole, in board order. Names are NOT unique: only the config seeds are kept
        // apart (MetricBoardOptions rejects a repeat), the dashboard may create a tile under any name, and the seeder skips
        // a seed whose name a stored tile already has. No unique index, as for SloDefinition (NULL-uniqueness differs
        // across providers). A board read filters by board first, then orders; the Default board's tiles have a null
        // BoardId, which both providers index.
        tile.HasIndex(p => new { p.BoardId, p.Position, p.Id });

        tile.Metadata.SetSchema(schema);
    }

    public static void AddMetricBoardEntity(ModelBuilder modelBuilder, string? schema)
    {
        var board = modelBuilder.Entity<MetricBoard>();

        board.Property(p => p.Id);
        board.HasKey(p => p.Id);

        board.Property(p => p.Name).HasMaxLength(200);
        board.Property(p => p.Description).HasMaxLength(500);
        board.Property(p => p.Position);
        board.Property(p => p.Application).HasMaxLength(200);
        board.Property(p => p.IsDefault);
        board.Property(p => p.SeedKey).HasMaxLength(200);
        board.Property(p => p.CreatedAt);
        board.Property(p => p.UpdatedAt);
        board.Property(p => p.CreatedBy).HasMaxLength(200);

        // At most MetricBoardValidation.MaxBoards rows, always read whole. No unique index on Name: uniqueness ignores
        // case, which a collation decides differently per provider, so the command service and the seeder enforce it in
        // memory under the warp:metric-board lock (the SLO seeder's rule).
        board.Metadata.SetSchema(schema);
    }

    public static void AddMetricAnnotationEntity(ModelBuilder modelBuilder, string? schema)
    {
        var annotation = modelBuilder.Entity<MetricAnnotation>();

        annotation.Property(p => p.Id);
        annotation.HasKey(p => p.Id);

        annotation.Property(p => p.Target).HasConversion<int>();
        annotation.Property(p => p.Instrument).HasMaxLength(128);
        annotation.Property(p => p.TagFilter).HasMaxLength(512);
        annotation.Property(p => p.SloDefinitionId);
        annotation.Property(p => p.Note).HasMaxLength(500);
        annotation.Property(p => p.Author).HasMaxLength(200);
        annotation.Property(p => p.StartsAt);
        annotation.Property(p => p.EndsAt);
        annotation.Property(p => p.AcknowledgedNoise);
        annotation.Property(p => p.CreatedAt);
        annotation.Property(p => p.UpdatedAt);

        // Reads are per target and overlap a window: a chart / the board reads by instrument, the SLO page by objective.
        annotation.HasIndex(p => new { p.Instrument, p.StartsAt });
        annotation.HasIndex(p => p.SloDefinitionId);

        annotation.Metadata.SetSchema(schema);
    }

    public static void AddWebhookDeliveryEntity(ModelBuilder modelBuilder, string? schema)
    {
        var delivery = modelBuilder.Entity<WebhookDelivery>();

        delivery.Property(p => p.Id);
        delivery.HasKey(p => p.Id);

        // Column caps mirror the SendAsync build choke point's clamp in the WebhookDispatcher (the single
        // place a WebhookDelivery row is built from caller input) so an over-long caller value clamps before
        // insert and never fails the row write. Only capped columns carry a length. HeadersJson, PayloadJson,
        // the converted RetrySchedule, and SuccessCodesJson hold unbounded content.
        delivery.Property(p => p.EventType).HasMaxLength(200).IsRequired();
        delivery.Property(p => p.EventId).HasMaxLength(200).IsRequired();
        delivery.Property(p => p.Url).HasMaxLength(2048).IsRequired();
        delivery.Property(p => p.HeadersJson);
        delivery.Property(p => p.GroupName).HasMaxLength(200);
        delivery.Property(p => p.Reference).HasMaxLength(200);
        delivery.Property(p => p.PayloadJson).IsRequired();
        delivery.Property(p => p.SigningMode).HasConversion<int>();
        delivery.Property(p => p.Secret).HasMaxLength(512);
        delivery.Property(p => p.RetrySchedule).HasConversion(RetryScheduleConverter.Converter, RetryScheduleConverter.Comparer);
        delivery.Property(p => p.SuccessCodesJson);
        delivery.Property(p => p.Status).HasConversion<int>();
        delivery.Property(p => p.AttemptCount);
        delivery.Property(p => p.ExhaustedCallbackPending);
        delivery.Property(p => p.NextAttemptAt);
        delivery.Property(p => p.CreatedAt);
        delivery.Property(p => p.Application).HasMaxLength(200);
        delivery.Property(p => p.ExpireAt);
        delivery.Property(p => p.LastStatusCode);
        delivery.Property(p => p.LastFailureReason).HasConversion<int?>();
        delivery.Property(p => p.LastAttemptAt);
        delivery.Property(p => p.TrackEndpointHealth);
        delivery.Property(p => p.DedupeKey).HasMaxLength(64);

        // Unbounded like Job.Queue, which it is copied into: a cap here would be a limit the job queue does not have.
        delivery.Property(p => p.Queue);

        // Dedupe (8.1): unique among the rows that carry a key. EF Core's SQL Server provider filters a unique
        // index on a nullable column to non-null values, and PostgreSQL treats nulls as distinct, so deliveries
        // sent without deduplication (null key) never collide on either provider.
        delivery.HasIndex(p => p.DedupeKey).IsUnique();

        // Endpoint health (8.1): a group's parked deliveries oldest first (release, probe, parked count) and the
        // endpoints page's per-group status counts.
        delivery.HasIndex(p => new { p.GroupName, p.Status, p.CreatedAt });

        // Status filtering + display of the pending/next-attempt band.
        delivery.HasIndex(p => new { p.Status, p.NextAttemptAt });

        // Host lookup by its own subscription/definition reference.
        delivery.HasIndex(p => p.Reference);

        // Deliveries-by-event-type listing, newest first.
        delivery.HasIndex(p => new { p.EventType, p.CreatedAt });

        // ExpirationCleanup count-trim orders the settled set by CreatedAt globally (the composite
        // (EventType, CreatedAt) index can't serve a cross-event-type sort). A dedicated CreatedAt index
        // gives the sweep a pre-sorted scan — Pending rows are the residual predicate, not a sort key.
        delivery.HasIndex(p => p.CreatedAt);

        // ExpirationCleanup range scan on expiry.
        delivery.HasIndex(p => p.ExpireAt);

        delivery.Metadata.SetSchema(schema);
    }

    public static void AddWebhookEndpointEntity(ModelBuilder modelBuilder, string? schema)
    {
        var endpoint = modelBuilder.Entity<WebhookEndpoint>();

        endpoint.Property(p => p.Name).HasMaxLength(200);
        endpoint.HasKey(p => p.Name);

        endpoint.Property(p => p.State).HasConversion<int>();
        endpoint.Property(p => p.FailingSince);
        endpoint.Property(p => p.LastSuccessAt);
        endpoint.Property(p => p.LastFailureAt);
        endpoint.Property(p => p.NextProbeAt);
        endpoint.Property(p => p.StillFailingNotifiedAt);
        endpoint.Property(p => p.CreatedAt);

        // The endpoint monitor's due-probe scan: failing endpoints by next probe time.
        endpoint.HasIndex(p => new { p.State, p.NextProbeAt });

        endpoint.Metadata.SetSchema(schema);
    }

    public static void AddApplicationInstanceEntity(ModelBuilder modelBuilder, string? schema)
    {
        var instance = modelBuilder.Entity<ApplicationInstance>();

        instance.Property(p => p.Id);
        instance.HasKey(p => p.Id);

        instance.Property(p => p.ApplicationName).HasMaxLength(200).IsRequired();
        instance.Property(p => p.MachineName).HasMaxLength(256).IsRequired();
        instance.Property(p => p.StartedAt);
        instance.Property(p => p.LastHeartbeatAt);
        instance.Property(p => p.CpuUsagePercent);
        instance.Property(p => p.MemoryWorkingSetBytes);
        instance.Property(p => p.Version).HasMaxLength(200);
        instance.Property(p => p.Environment).HasMaxLength(200);

        // Applications overview: instances grouped by application.
        instance.HasIndex(p => p.ApplicationName);

        // ExpirationCleanup stale-instance sweep by last heartbeat.
        instance.HasIndex(p => p.LastHeartbeatAt);

        instance.Metadata.SetSchema(schema);
    }

    public static void AddApplicationInstanceLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<ApplicationInstanceLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        // InstanceId is a soft reference (Server.Id OR ApplicationInstance.Id) — no FK, like JobLog.
        log.Property(p => p.InstanceId);
        log.Property(p => p.ApplicationName).HasMaxLength(200).IsRequired();
        log.Property(p => p.Timestamp);
        log.Property(p => p.EventType).HasConversion<int>();
        log.Property(p => p.Message).HasMaxLength(4096);
        log.Property(p => p.ExpireAt);

        // Per-instance lifecycle timeline, newest first.
        log.HasIndex(p => new { p.InstanceId, p.Timestamp });

        // Per-application lifecycle timeline.
        log.HasIndex(p => new { p.ApplicationName, p.Timestamp });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddApplicationDeployEntity(ModelBuilder modelBuilder, string? schema)
    {
        var deploy = modelBuilder.Entity<ApplicationDeploy>();

        deploy.Property(p => p.Id);
        deploy.HasKey(p => p.Id);

        deploy.Property(p => p.Application).HasMaxLength(200).IsRequired();
        deploy.Property(p => p.Version).HasMaxLength(200).IsRequired();
        deploy.Property(p => p.Environment).HasMaxLength(200).IsRequired();
        deploy.Property(p => p.FirstSeenAt);

        // InstanceId is a soft reference (Server.Id OR ApplicationInstance.Id) — no FK, the instance is swept
        // long before its deploy record.
        deploy.Property(p => p.InstanceId);
        deploy.Property(p => p.InstanceName).HasMaxLength(256);

        // One deploy per (application, environment, version): the race between two instances of a new version
        // registering at once is settled here, and the loser treats its duplicate-key error as "already recorded".
        deploy.HasIndex(p => new { p.Application, p.Environment, p.Version }).IsUnique();

        // Deploy history for one application within a time range, newest first.
        deploy.HasIndex(p => new { p.Application, p.FirstSeenAt });

        // Deploy history across applications, and the retention sweep.
        deploy.HasIndex(p => p.FirstSeenAt);

        deploy.Metadata.SetSchema(schema);
    }

    public static void AddSentMessageEntity(ModelBuilder modelBuilder, string? schema)
    {
        var sent = modelBuilder.Entity<SentMessage>();

        sent.Property(p => p.Id).ValueGeneratedNever();
        sent.HasKey(p => p.Id);

        sent.Property(p => p.QueueId).HasMaxLength(ReceivedMessageLimits.QueueId).IsRequired();
        sent.Property(p => p.SentAt);
        sent.Property(p => p.JobId);
        sent.Property(p => p.MessageId).HasMaxLength(ReceivedMessageLimits.MessageId);
        sent.Property(p => p.TypeName).HasMaxLength(ReceivedMessageLimits.TypeName);
        sent.Property(p => p.DurationMs);

        // The retention sweep (all queues, oldest first).
        sent.HasIndex(p => p.SentAt);

        // The queue page's sent list: one queue, newest first, keyset on (SentAt, Id).
        sent.HasIndex(p => new { p.QueueId, p.SentAt, p.Id });

        sent.Metadata.SetSchema(schema);
    }

    public static void AddReceivedMessageEntity(ModelBuilder modelBuilder, string? schema)
    {
        var received = modelBuilder.Entity<ReceivedMessage>();

        // The id is computed by the receiver (a UUIDv5 of source and message), never generated: a duplicate
        // delivery must collide on the primary key.
        received.Property(p => p.Id).ValueGeneratedNever();
        received.HasKey(p => p.Id);

        received.Property(p => p.Source).HasMaxLength(2048).IsRequired();
        received.Property(p => p.ReceivedAt);
        received.Property(p => p.QueueId).HasMaxLength(ReceivedMessageLimits.QueueId);
        received.Property(p => p.JobId);
        received.Property(p => p.MessageId).HasMaxLength(ReceivedMessageLimits.MessageId);
        received.Property(p => p.TypeName).HasMaxLength(ReceivedMessageLimits.TypeName);
        received.Property(p => p.SentAt);

        // The retention sweep (all queues, oldest first).
        received.HasIndex(p => p.ReceivedAt);

        // The queue page's recent messages: one queue, newest first, keyset on (ReceivedAt, Id) — a seek, not a scan.
        received.HasIndex(p => new { p.QueueId, p.ReceivedAt, p.Id });

        received.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<BackgroundServiceLog>();

        log.Property(p => p.Id).ValueGeneratedOnAdd();
        log.HasKey(p => p.Id);

        log.Property(p => p.ServerId);
        log.Property(p => p.ServiceName).HasMaxLength(256).IsRequired();
        log.Property(p => p.Timestamp);
        log.Property(p => p.Level).HasConversion<int>();
        log.Property(p => p.Source).HasConversion<int>();
        log.Property(p => p.Message).HasMaxLength(4096).IsRequired();
        log.Property(p => p.ExceptionType).HasMaxLength(512);
        log.Property(p => p.ExceptionMessage).HasMaxLength(4096);

        // Cascade from Instance: when an instance row is removed, all its logs go with it.
        // This is the ONLY cascade in the background-services feature.
        log.HasOne<BackgroundServiceInstance>()
            .WithMany()
            .HasForeignKey(p => new { p.ServerId, p.ServiceName })
            .OnDelete(DeleteBehavior.Cascade);

        // FK → Server via nav property. Restrict (same reasoning as Instance/Lease) —
        // Logs are removed via the Instance cascade above before Server itself is deleted.
        log.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Restrict);

        // Dashboard log-tail query: range scan for a specific instance, ordered newest-first.
        log.HasIndex(p => new { p.ServerId, p.ServiceName, p.Id });

        // Dashboard log-tail query filtered by service name only (cross-server view): range scan
        // on ServiceName with descending Id so the DB can return the N newest rows without a sort.
        log.HasIndex(p => new { p.ServiceName, p.Id })
            .IsDescending(false, true);

        log.Metadata.SetSchema(schema);
    }
}
