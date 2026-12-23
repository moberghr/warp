using System.Reflection;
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
using Warp.Core.Data.Queries;
using Warp.Core.Diagnostics;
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

public static partial class ServiceConfiguration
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

        // The options come from the registered configuration when the mediator is first resolved, not from here: with
        // the two-builder shape (AddWarp + AddWarpServer) they may be set on either builder, and the two are merged.
        services.AddWarpMediator();
        services.AddSingleton(x => x.GetRequiredService<IOptions<WarpConfiguration>>().Value.Mediator);
        RemoveExcludedHandlerRegistrations(services);

        AddWarpContext<TContext>(services);

        services.AddScoped<IPublisher>(x => new Publisher<TContext>(
            x.GetRequiredService<TContext>(),
            x.GetRequiredService<IOptions<WarpConfiguration>>(),
            x.GetRequiredService<TimeProvider>(),
            x,
            x.GetRequiredService<IWarpNotificationTransport>(),
            x.GetRequiredService<ServerTaskSignals<TContext>>()));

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
    // registrations whose implementation type lives in an excluded assembly: those already there, and through
    // Exclude those a later AddWarpMediator call would bring. No-op when no assemblies are excluded.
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
            if (IsExcludedHandler(services[i], excluded))
            {
                services.RemoveAt(i);
            }
        }

        WarpGeneratedMediatorRegistry.Exclude(services, x => IsExcludedHandler(x, excluded));
    }

    private static bool IsExcludedHandler(ServiceDescriptor descriptor, HashSet<Assembly> excluded)
    {
        // A keyed registration throws when asked for its ImplementationType, and is never one of the generator's.
        if (descriptor.IsKeyedService || !descriptor.ServiceType.IsGenericType)
        {
            return false;
        }

        var definition = descriptor.ServiceType.GetGenericTypeDefinition();
        if (definition != typeof(Handlers.IRequestHandler<,>)
            && definition != typeof(Handlers.IJobHandler<>)
            && definition != typeof(Handlers.IMessageHandler<>)
            && definition != typeof(Handlers.IStreamRequestHandler<,>))
        {
            return false;
        }

        return descriptor.ImplementationType is { } implementation && excluded.Contains(implementation.Assembly);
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
}
