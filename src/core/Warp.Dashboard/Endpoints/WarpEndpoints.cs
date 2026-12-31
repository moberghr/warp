using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.ClientObservability;
using Warp.Core.Concurrency;
using Warp.Core.Endpoints;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.RateLimit;
using Warp.Core.Sagas;
using Warp.Core.Services;
using Warp.Core.Webhooks;
using Warp.Dashboard.Extensions;
using Warp.Dashboard.Push;

namespace Warp.Dashboard.Endpoints;

internal static class WarpEndpoints
{
    // A bulk call works in chunks, each its own transaction; the dashboard sends one page's selection (at most 500).
    internal const int MaxBulkJobIds = 10_000;

    // The ConcurrencyLimit.Name column's length.
    internal const int MaxConcurrencyNameLength = 200;

    private const string BulkJobIdsTooMany = "A bulk call takes at most 10000 job ids.";
    private const string ConcurrencyNameTooLong = "A concurrency limit name is at most 200 characters.";

    /// <summary>
    /// Maps the dashboard's REST API. Returns the group so <c>MapWarpDashboard</c> can hand the host's endpoint
    /// conventions — <c>RequireAuthorization</c> and friends — to every endpoint in it.
    /// </summary>
    public static RouteGroupBuilder MapWarpApiEndpoints(this WebApplication app, WarpDashboardOptions options, List<IWarpDashboardExtension> extensions)
    {
        var apiGroup = app.MapGroup($"{options.RoutePrefix}/api");

        // The dashboard is never observed by inbound endpoint observability, even when the host opts in a
        // convention that reaches these endpoints (WithWarpObservability on the dashboard builder).
        apiGroup.WithMetadata(new ExcludeFromWarpObservabilityAttribute());

        // Every state-changing API call must carry the SPA's request header (WarpRequestHeaderGuard). Applied here,
        // not in MapWarpDashboard, so a host that maps the API through this method directly gets it too; it is a
        // group convention, so the login/logout endpoints MapWarpDashboard adds to the group later are covered.
        apiGroup.RequireRequestHeader();

        // Pin the dashboard's own JSON shape (camelCase, numeric enums) instead of inheriting the
        // host's process-wide ConfigureHttpJsonOptions — see WarpDashboardJson. Registered first so it
        // wraps every route under the prefix, extension sub-groups included.
        apiGroup.AddEndpointFilter(WarpDashboardJson.NormalizeAsync);
        apiGroup.AddEndpointFilter(DashboardPaging.ClampAsync);

        apiGroup.MapGet("status", async ([FromServices] IDashboardStatsService statsService) => await statsService.GetWarpStatus());

        apiGroup.MapGet("jobs/enqueued", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery] string? application, [FromQuery(Name = "queue")] string[]? queue) => await jobQueryService.GetJobsList(request, State.Enqueued, application, queue));

        apiGroup.MapGet("jobs/completed", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery] string? application) => await jobQueryService.GetJobsList(request, State.Completed, application));

        apiGroup.MapGet("jobs/failed", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery] string? application, [FromQuery(Name = "queue")] string[]? queue) => await jobQueryService.GetJobsList(request, State.Failed, application, queue));

        // Per-queue job counts for one state's list (the queue filter); an unknown state or one without the filter gives none.
        apiGroup.MapGet("jobs/queues", async ([FromServices] IJobQueryService jobQueryService, [FromQuery] string? state) =>
            Enum.TryParse<State>(state, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? await jobQueryService.GetQueueCounts(parsed)
                : []);

        apiGroup.MapGet("jobs/failed/types", async ([FromServices] IJobQueryService jobQueryService) => await jobQueryService.GetFailedJobTypeCounts());

        apiGroup.MapGet("jobs/failed/by-type", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery] string type, [FromQuery(Name = "queue")] string[]? queue) => await jobQueryService.GetFailedJobsByType(request, type, queue));

        // The optional edge filters (§8.35) narrow the list to one topology edge; without them the list is unchanged.
        apiGroup.MapGet("jobs/by-type", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery] string type, [FromQuery] string? state, [FromQuery] string? application, [AsParameters] JobEdgeFilterQuery edge) =>
        {
            var parsedState = Enum.TryParse<State>(state, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : (State?)null;
            if (!edge.HasAny())
            {
                return await jobQueryService.GetJobsByType(request, type, parsedState, application);
            }

            return await jobQueryService.GetJobsByType(request, new JobListFilter
            {
                Type = type,
                State = parsedState,
                Application = application,
                From = edge.From,
                To = edge.To,
                Handler = edge.Handler,
                SpawnedByType = edge.SpawnedByType,
                SpawnedByHandler = edge.SpawnedByHandler,
                ParentType = edge.ParentType,
                ParentHandler = edge.ParentHandler,
                ParentKind = edge.ParentKind,
                ParentUnnamed = edge.ParentUnnamed == true,
                AnyVersion = edge.AnyVersion == true,
            });
        });

        apiGroup.MapPost("jobs/failed/delete-by-type", async ([FromServices] IJobCommandService jobCommandService, [FromQuery] string type) => await jobCommandService.DeleteFailedJobsByType(type));

        apiGroup.MapPost("jobs/failed/requeue-by-type", async ([FromServices] IJobCommandService jobCommandService, [FromQuery] string type) => await jobCommandService.RequeueFailedJobsByType(type));

        apiGroup.MapGet("jobs/processing", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery(Name = "queue")] string[]? queue) => await jobQueryService.GetJobStatesInProcess(request, queue));

        apiGroup.MapGet("jobs/scheduled", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery(Name = "queue")] string[]? queue) => await jobQueryService.GetScheduledJobs(request, queue));

        apiGroup.MapGet("jobs/retrying", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request) => await jobQueryService.GetRetryingJobs(request));

        // Count-only sibling for the sidebar badge: the paged route would run the backlog scan twice
        // (CountAsync + the page query) and materialise a row the badge discards.
        apiGroup.MapGet("jobs/retrying/count", async ([FromServices] IJobQueryService jobQueryService) => await jobQueryService.CountRetryingJobs());

        apiGroup.MapGet("jobs/awaiting", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery(Name = "queue")] string[]? queue) => await jobQueryService.GetAwaitingJobs(request, queue));

        apiGroup.MapGet("jobs/deleted", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request, [FromQuery] string? application) => await jobQueryService.GetJobsList(request, State.Deleted, application));

        apiGroup.MapGet("jobs/{jobId}/siblings", async ([FromServices] IJobQueryService jobQueryService, Guid jobId, [AsParameters] BaseListRequest request) => await jobQueryService.GetSiblingJobs(jobId, request));

        apiGroup.MapGet("jobs/{jobId}/children", async ([FromServices] IJobQueryService jobQueryService, Guid jobId, [AsParameters] BaseListRequest request) => await jobQueryService.GetChildJobs(jobId, request));

        apiGroup.MapGet("jobs/{jobId}/trace", async ([FromServices] IJobQueryService jobQueryService, Guid jobId, [AsParameters] BaseListRequest request) => await jobQueryService.GetTraceJobs(jobId, request));

        apiGroup.MapGet("trace/{traceId}", async ([FromServices] IJobQueryService jobQueryService, Guid traceId) => await jobQueryService.GetTraceGraph(traceId));

        // Unified trace view (§8.28): everything for a trace id — client request + endpoint call + jobs +
        // outbound adapter calls — unioned from existing rows. Superset of the job-only GetTraceTree above.
        apiGroup.MapGet("traces/{traceId}", async ([FromServices] ITraceQueryService svc, Guid traceId, CancellationToken ct) =>
        {
            var trace = await svc.GetTrace(traceId, ct);

            return trace is null ? Results.NotFound() : Results.Ok(trace);
        });

        // System topology (§8.35): the aggregate of the trace view over a window, from the same existing rows.
        apiGroup.MapGet("topology", async ([FromServices] ITopologyQueryService svc, [FromQuery] string? range, [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? application, [FromQuery] string? compare, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await svc.GetTopology(new TopologyQuery { Range = range, From = from, To = to, Application = application, Compare = compare }, ct));
            }
            catch (TopologyQueryValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        apiGroup.MapGet("detail/{id}", async ([FromServices] IJobQueryService jobQueryService, Guid id) =>
        {
            var result = await jobQueryService.GetJobDetailById(id);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        apiGroup.MapGet("jobs/{jobId}/progress", async ([FromServices] IJobLogQueryService jobLogQueryService, Guid jobId) => await jobLogQueryService.GetProgress(jobId));

        apiGroup.MapGet("jobs/{jobId}/logs", async ([FromServices] IJobLogQueryService jobLogQueryService, Guid jobId, [AsParameters] BaseListRequest request) => await jobLogQueryService.GetHandlerLogs(jobId, request));

        apiGroup.MapPost("jobs/{jobId}/requeue", async ([FromServices] IJobCommandService jobCommandService, Guid jobId) =>
        {
            try
            {
                await jobCommandService.RequeueJob(jobId);
            }
            catch (RecurringJobRunInProgressException ex)
            {
                // A run of a recurring job, and another run of it is alive: nothing changed. The UI shows the detail.
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Ok();
        });

        // Cancel stops a running job and leaves it Failed (never retried); delete stops it and deletes it (§8.5).
        apiGroup.MapPost("jobs/{jobId}/cancel", async ([FromServices] IJobCommandService jobCommandService, Guid jobId) => await jobCommandService.CancelJob(jobId));

        apiGroup.MapPost("jobs/{jobId}/delete", async ([FromServices] IJobCommandService jobCommandService, Guid jobId) => await jobCommandService.DeleteJob(jobId));

        apiGroup.MapPost("jobs/bulk/delete", async ([FromServices] IJobCommandService jobCommandService, [FromBody] BulkJobRequest request) =>
            request.JobIds.Length > MaxBulkJobIds
                ? Results.BadRequest(new { error = BulkJobIdsTooMany })
                : Results.Ok(await jobCommandService.BulkDeleteJobs(request.JobIds)));

        apiGroup.MapPost("jobs/bulk/requeue", async ([FromServices] IJobCommandService jobCommandService, [FromBody] BulkJobRequest request) =>
            request.JobIds.Length > MaxBulkJobIds
                ? Results.BadRequest(new { error = BulkJobIdsTooMany })
                : Results.Ok(await jobCommandService.BulkRequeueJobs(request.JobIds)));

        apiGroup.MapGet("messages", async ([FromServices] IJobGroupQueryService svc, [AsParameters] BaseListRequest request, string? state) => await svc.GetJobGroups(JobKind.Message, request, state));

        apiGroup.MapGet("messages/{messageId}", async ([FromServices] IJobGroupQueryService svc, Guid messageId) =>
        {
            var model = await svc.GetJobGroupById(messageId);
            return model is null ? Results.NotFound() : Results.Ok(model);
        });

        apiGroup.MapGet("messages/{messageId}/jobs", async ([FromServices] IJobGroupQueryService svc, Guid messageId, [AsParameters] BaseListRequest request, string? state) =>
        {
            try
            {
                return Results.Ok(await svc.GetJobGroupJobs(messageId, request, state));
            }
            catch (ArgumentException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        apiGroup.MapGet("messages/{messageId}/jobs/counts", async ([FromServices] IJobGroupQueryService svc, Guid messageId) => await svc.GetJobGroupJobCounts(messageId));

        // Recurring jobs are addressed by the NAME they were registered under — the identity
        // IRecurringJobService keys on, unique-indexed and stable across a delete-and-re-register
        // (the surrogate Id is not, so a bookmarked id-keyed URL could outlive its definition). A raw
        // name can hold '/' and spaces, so the {id} segment is its URL-safe base64 (UrlSafeId, the
        // shared codec the endpoints and applications routes use). RecurringAction decodes it and
        // maps an unknown name to 404.
        apiGroup.MapGet("recurring", async ([FromServices] IRecurringJobService svc, [AsParameters] BaseListRequest request) => await svc.GetRecurringJobs(request));

        apiGroup.MapGet("recurring/{id}", async ([FromServices] IRecurringJobService svc, string id) =>
            await RecurringAction(id, async name =>
            {
                var model = await svc.GetRecurringJob(name);

                return model is null ? Results.NotFound() : Results.Ok(model);
            }));

        apiGroup.MapGet("recurring/{id}/jobs", async ([FromServices] IRecurringJobService svc, string id, [AsParameters] BaseListRequest request) =>
            await RecurringAction(id, async name => Results.Ok(await svc.GetRecurringJobHistory(name, request))));

        apiGroup.MapPost("recurring/{id}/trigger", async ([FromServices] IRecurringJobService svc, string id) =>
            await RecurringAction(id, async name =>
            {
                try
                {
                    await svc.TriggerRecurringJob(name);
                }
                catch (RecurringJobRunInProgressException ex)
                {
                    // One run alive at a time: nothing was created. The page shows the detail as its error toast.
                    return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
                }

                return Results.Ok();
            }));

        apiGroup.MapPost("recurring/{id}/enable", async ([FromServices] IRecurringJobService svc, string id) =>
            await RecurringAction(id, async name =>
            {
                await svc.EnableRecurringJob(name);

                return Results.Ok();
            }));

        apiGroup.MapPost("recurring/{id}/disable", async ([FromServices] IRecurringJobService svc, string id) =>
            await RecurringAction(id, async name =>
            {
                await svc.DisableRecurringJob(name);

                return Results.Ok();
            }));

        apiGroup.MapDelete("recurring/{id}", async ([FromServices] IRecurringJobService svc, string id) =>
            await RecurringAction(id, async name =>
            {
                await svc.DeleteRecurringJob(name);

                return Results.Ok();
            }));

        apiGroup.MapGet("batches", async ([FromServices] IJobGroupQueryService svc, [AsParameters] BaseListRequest request, string? state) => await svc.GetJobGroups(JobKind.Batch, request, state));

        apiGroup.MapGet("batches/{batchId}", async ([FromServices] IJobGroupQueryService svc, Guid batchId) =>
        {
            var model = await svc.GetJobGroupById(batchId);
            return model is null ? Results.NotFound() : Results.Ok(model);
        });

        apiGroup.MapGet("batches/{batchId}/jobs", async ([FromServices] IJobGroupQueryService svc, Guid batchId, [AsParameters] BaseListRequest request, string? state) =>
        {
            try
            {
                return Results.Ok(await svc.GetJobGroupJobs(batchId, request, state));
            }
            catch (ArgumentException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        apiGroup.MapGet("batches/{batchId}/jobs/counts", async ([FromServices] IJobGroupQueryService svc, Guid batchId) => await svc.GetJobGroupJobCounts(batchId));

        apiGroup.MapPost("batches/{batchId}/cancel", async ([FromServices] IJobCommandService jobCommandService, Guid batchId) => await jobCommandService.CancelBatch(batchId));

        apiGroup.MapGet("stats/history", async ([FromServices] IDashboardStatsService statsService, [FromQuery] int? hours) => await statsService.GetStatsHistory(hours ?? 24));

        apiGroup.MapGet("stats/counters", async ([FromServices] IDashboardStatsService statsService) => await statsService.GetCounters());

        apiGroup.MapGet("stats/counters/history", async ([FromServices] IDashboardStatsService statsService, [FromQuery] int? hours) => await statsService.GetCountersHistory(hours ?? 24));

        // Single discovery endpoint. The dashboard probes opt-in addons in one round-trip
        // rather than firing a GET against each addon's data route and treating 404 as the
        // signal. Always returns 200; per-addon flags reflect DI service presence. This
        // replaced the per-addon hide-on-404 probes (e.g. dashboard/push/probe) that were
        // removed when the dashboard switched to single-call discovery.
        apiGroup.MapGet("addons", async (
            [FromServices] IConcurrencyLimitManager? concurrency,
            [FromServices] IRateLimitManager? rateLimits,
            [FromServices] IDashboardPushMarker? push,
            [FromServices] ISagaQueryService? sagas,
            [FromServices] IBridgeQueueQueryService? bridges,
            [FromServices] IAdapterRecordingMarker? adapters,
            [FromServices] IEndpointObservabilityMarker? endpoints,
            [FromServices] IClientObservabilityMarker? client,
            [FromServices] ClientFrontends? frontends,
            [FromServices] IWebhookRedeliveryEnqueuer? webhooks,
            [FromServices] Warp.Core.Slo.ISloMarker? slo,
            [FromServices] Warp.Core.Metrics.IMetricsMarker? metrics,
            [FromServices] IOptions<WarpConfiguration> configuration,
            CancellationToken ct) =>
            Results.Ok(new WarpAddonsInfo
            {
                // Every marker below answers "is the addon registered in THIS process", which is the wrong
                // question for a dashboard-only host (AddWarp + a provider, no AddWarpServer): the workers
                // hold the addons and the page gets hidden over data that is in the database. So an explicit
                // MapWarpDashboard(o => o.ShowX()) declaration wins over the marker wherever one was made.
                Retry = options.Ui.Retry ?? true,
                Concurrency = concurrency is not null,
                Push = push is not null,
                RateLimits = rateLimits is not null,
                Sagas = sagas is not null,

                // Any listener registered here, or run by a server lately (its identity row): a dashboard-only
                // process shows the page too. The one flag that reads the database: a primary-key prefix probe.
                Bridges = bridges is not null && await bridges.HasQueuesAsync(ct),

                // IWarpAdapters is registered only by AddAdapters(); IAdapterQueryService (always
                // registered by AddWarp for dashboard-only processes) can't gate the flag.
                Adapters = options.Ui.Adapters ?? adapters is not null,

                // IEndpointObservabilityMarker is registered only by AddEndpointObservability() (regardless of
                // sink); IEndpointQueryService (always registered by AddWarp for dashboard-only processes)
                // can't gate the flag. The endpoints nav shows wherever inbound requests are being observed.
                Endpoints = options.Ui.Endpoints ?? endpoints is not null,

                // Shown where this process maps the ingest endpoint or sets its options, whatever the sink. The query service
                // can't gate the flag: AddWarp always registers it.
                Client = options.Ui.Client ?? (client is not null || frontends?.IngestPath is not null),

                // IWebhookRedeliveryEnqueuer is registered only by AddWebhooks(); IWebhookQueryService /
                // IWebhookCommandService (always registered by AddWarp for dashboard-only processes) can't
                // gate the flag. The webhooks nav shows only where a delivery can actually be executed.
                Webhooks = webhooks is not null,

                // ISloMarker is registered only by AddSlo(); the SLO query/command services are always
                // registered by AddWarp, so this gates the nav, not the API.
                Slo = options.Ui.Slo ?? slo is not null,

                // IMetricsMarker is registered only by AddMetrics(); the metrics query service is always
                // registered by AddWarp, so this gates the nav, not the API.
                Metrics = options.Ui.Metrics ?? metrics is not null,

                // Multi-app observability (§8.19). Unlike the other flags (which gate on a DI service), this
                // reads config: the feature is on when this process set an ApplicationName. The Applications
                // page itself (the renamed Servers page) is always available; the flag toggles app-grouping.
                Applications = configuration.Value.ApplicationName is not null,

                // Not a flag — the liveness threshold the browser needs to re-derive a decaying fact for
                // itself. Floored at one second: a sub-second grace would truncate to 0 and read every
                // instance as stale on arrival.
                InstanceStaleAfterSeconds = Math.Max(1, (int)Math.Round(configuration.Value.ApplicationInstanceStaleGrace.TotalSeconds)),
                Version = WarpVersion.Current,
            }));

        apiGroup.MapGet("concurrency", async ([FromServices] IConcurrencyLimitManager? mgr, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            var list = await mgr.ListLimits(ct);

            return Results.Ok(list);
        });

        apiGroup.MapGet("concurrency/{name}", async ([FromServices] IConcurrencyLimitManager? mgr, string name, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (RejectConcurrencyName(name) is { } rejected)
            {
                return rejected;
            }

            var info = await mgr.GetLimit(name, ct);

            return info is null ? Results.NotFound() : Results.Ok(info);
        });

        apiGroup.MapPost("concurrency", async ([FromServices] IConcurrencyLimitManager? mgr, [FromBody] UpsertConcurrencyLimitRequest body, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (body is null || body.Limit < 1)
            {
                return Results.BadRequest();
            }

            if (RejectConcurrencyName(body.Name) is { } rejected)
            {
                return rejected;
            }

            await mgr.AddOrUpdateLimit(body.Name, body.Limit, ct);
            var info = await mgr.GetLimit(body.Name, ct);

            return Results.Ok(info);
        });

        apiGroup.MapPut("concurrency/{name}", async ([FromServices] IConcurrencyLimitManager? mgr, string name, [FromBody] UpdateConcurrencyLimitRequest body, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (body is null || body.Limit < 1)
            {
                return Results.BadRequest();
            }

            if (RejectConcurrencyName(name) is { } rejected)
            {
                return rejected;
            }

            await mgr.AddOrUpdateLimit(name, body.Limit, ct);
            var info = await mgr.GetLimit(name, ct);

            return Results.Ok(info);
        });

        apiGroup.MapDelete("concurrency/{name}", async ([FromServices] IConcurrencyLimitManager? mgr, string name, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (RejectConcurrencyName(name) is { } rejected)
            {
                return rejected;
            }

            var removed = await mgr.RemoveLimit(name, ct);

            return removed ? Results.Ok() : Results.NotFound();
        });

        apiGroup.MapGet("ratelimits", async ([FromServices] IRateLimitManager? mgr, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            var list = await mgr.ListLimits(ct);

            return Results.Ok(list);
        });

        apiGroup.MapGet("ratelimits/{name}", async ([FromServices] IRateLimitManager? mgr, string name, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                return Results.BadRequest();
            }

            var info = await mgr.GetLimit(name, ct);

            return info is null ? Results.NotFound() : Results.Ok(info);
        });

        apiGroup.MapPost("ratelimits", async ([FromServices] IRateLimitManager? mgr, [FromBody] UpsertRateLimitRequest body, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            // Validate at the endpoint so a too-long name returns 400 rather than bubbling
            // ArgumentException from the manager as a 500. Length cap matches MaxNameLength
            // in RateLimitManager.
            if (body is null
                || string.IsNullOrWhiteSpace(body.Name)
                || body.Name.Length > 200
                || body.Count < 1
                || body.WindowSeconds < 1)
            {
                return Results.BadRequest();
            }

            await mgr.AddOrUpdateLimit(body.Name, body.Count, body.WindowSeconds, ct);
            var info = await mgr.GetLimit(body.Name, ct);

            return Results.Ok(info);
        });

        apiGroup.MapPut("ratelimits/{name}", async ([FromServices] IRateLimitManager? mgr, string name, [FromBody] UpdateRateLimitRequest body, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(name)
                || name.Length > 200
                || body is null
                || body.Count < 1
                || body.WindowSeconds < 1)
            {
                return Results.BadRequest();
            }

            await mgr.AddOrUpdateLimit(name, body.Count, body.WindowSeconds, ct);
            var info = await mgr.GetLimit(name, ct);

            return Results.Ok(info);
        });

        apiGroup.MapDelete("ratelimits/{name}", async ([FromServices] IRateLimitManager? mgr, string name, CancellationToken ct) =>
        {
            if (mgr is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                return Results.BadRequest();
            }

            var removed = await mgr.RemoveLimit(name, ct);

            return removed ? Results.Ok() : Results.NotFound();
        });

        apiGroup.MapGet("servers", async ([FromServices] IDashboardStatsService statsService) => await statsService.GetServers());

        apiGroup.MapGet("servers/{serverId}", async ([FromServices] IDashboardStatsService statsService, Guid serverId) =>
        {
            var model = await statsService.GetServerById(serverId);
            return model is null ? Results.NotFound() : Results.Ok(model);
        });

        apiGroup.MapGet("servers/{serverId}/tasks", async ([FromServices] IDashboardStatsService statsService, Guid serverId) => await statsService.GetServerTaskSummaries(serverId));

        apiGroup.MapGet("servers/{serverId}/logs", async ([FromServices] IDashboardStatsService statsService, Guid serverId, [AsParameters] BaseListRequest request, [FromQuery] string? taskName) => await statsService.GetServerLogs(serverId, request, taskName));

        apiGroup.MapPost("servers/{serverId}/pause", async ([FromServices] IServerCommandService svc, Guid serverId) =>
        {
            var result = await svc.PauseServer(serverId);
            return result ? Results.Ok() : Results.NotFound();
        });

        apiGroup.MapPost("servers/{serverId}/resume", async ([FromServices] IServerCommandService svc, Guid serverId) =>
        {
            var result = await svc.ResumeServer(serverId);
            return result ? Results.Ok() : Results.NotFound();
        });

        apiGroup.MapPost("groups/{groupId}/pause", async ([FromServices] IServerCommandService svc, Guid groupId) =>
        {
            var result = await svc.PauseWorkerGroup(groupId);
            return result ? Results.Ok() : Results.NotFound();
        });

        apiGroup.MapPost("groups/{groupId}/resume", async ([FromServices] IServerCommandService svc, Guid groupId) =>
        {
            var result = await svc.ResumeWorkerGroup(groupId);
            return result ? Results.Ok() : Results.NotFound();
        });

        apiGroup.MapGet("workers/{workerId}", async ([FromServices] IDashboardStatsService statsService, Guid workerId) =>
        {
            var model = await statsService.GetWorkerById(workerId);
            return model is null ? Results.NotFound() : Results.Ok(model);
        });

        apiGroup.MapGet("workers/{workerId}/logs", async ([FromServices] IDashboardStatsService statsService, Guid workerId, [AsParameters] BaseListRequest request) => await statsService.GetWorkerJobLogs(workerId, request));

        apiGroup.MapGet("created", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request) => await jobQueryService.GetJobsList(request, State.Enqueued));

        apiGroup.MapGet("completed", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request) => await jobQueryService.GetJobsList(request, State.Completed));

        apiGroup.MapGet("failed", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request) => await jobQueryService.GetJobsList(request, State.Failed));

        apiGroup.MapGet("processing", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request) => await jobQueryService.GetJobStatesInProcess(request));

        apiGroup.MapGet("scheduled", async ([FromServices] IJobQueryService jobQueryService, [AsParameters] BaseListRequest request) => await jobQueryService.GetScheduledJobs(request));

        // Bridge queues (#441): every queue a bridge receives from or sends to, with its numbers; 404 without any.
        apiGroup.MapGet("bridges/queues", async ([FromServices] IBridgeQueueQueryService? svc, [FromQuery] int? hours, CancellationToken ct) =>
            svc is null || !await svc.HasQueuesAsync(ct) ? Results.NotFound() : Results.Ok(await svc.ListAsync(hours ?? 24, ct)));
        apiGroup.MapGet("bridges/queues/{id}", async ([FromServices] IBridgeQueueQueryService? svc, string id, [FromQuery] int? hours, CancellationToken ct) =>
            svc is null || await svc.GetAsync(id, hours ?? 24, ct) is not { } detail ? Results.NotFound() : Results.Ok(detail));

        // The queue's received messages from the inbox, newest first; `before` is the previous page's `next`.
        apiGroup.MapGet("bridges/queues/{id}/messages", async ([FromServices] IBridgeQueueQueryService? svc, string id, [FromQuery] string? before, [FromQuery] int? limit, CancellationToken ct) =>
            svc is null || !await svc.HasQueuesAsync(ct) ? Results.NotFound() : Results.Ok(await svc.RecentMessagesAsync(id, before, limit ?? 25, ct)));
        apiGroup.MapGet("bridges/queues/{id}/sent", async ([FromServices] IBridgeQueueQueryService? svc, string id, [FromQuery] string? before, [FromQuery] int? limit, CancellationToken ct) =>
            svc is null || !await svc.HasQueuesAsync(ct) ? Results.NotFound() : Results.Ok(await svc.SentMessagesAsync(id, before, limit ?? 25, ct)));

        // Sagas — endpoints return 404 when the addon isn't registered (drives sidebar hide).
        apiGroup.MapGet("sagas", async (
            [FromServices] ISagaQueryService? svc,
            [FromQuery] int page,
            [FromQuery] int pageSize,
            [FromQuery] string? type,
            [FromQuery] string? key) =>
        {
            if (svc is null)
            {
                return Results.NotFound();
            }

            var request = DashboardPaging.Clamp(new BaseListRequest { Page = page, PageSize = pageSize > 0 ? pageSize : 20 });
            var result = await svc.GetSagas(request, type, key);

            return Results.Ok(result);
        });

        apiGroup.MapGet("sagas/types", async ([FromServices] ISagaQueryService? svc) =>
        {
            if (svc is null)
            {
                return Results.NotFound();
            }

            var types = await svc.GetSagaTypes();

            return Results.Ok(types);
        });

        apiGroup.MapGet("sagas/stats", async ([FromServices] ISagaQueryService? svc) =>
        {
            if (svc is null)
            {
                return Results.NotFound();
            }

            var stats = await svc.GetStats();

            return Results.Ok(stats);
        });

        apiGroup.MapGet("sagas/{id}", async ([FromServices] ISagaQueryService? svc, Guid id) =>
        {
            if (svc is null)
            {
                return Results.NotFound();
            }

            var saga = await svc.GetSagaById(id);

            return saga is null ? Results.NotFound() : Results.Ok(saga);
        });

        apiGroup.MapGet("sagas/{id}/activity", async ([FromServices] ISagaQueryService? svc, Guid id) =>
        {
            if (svc is null)
            {
                return Results.NotFound();
            }

            var activity = await svc.GetSagaActivity(id);

            return Results.Ok(activity);
        });

        apiGroup.MapDelete("sagas/{id}", async ([FromServices] ISagaCommandService? svc, Guid id) =>
        {
            if (svc is null)
            {
                return Results.NotFound();
            }

            var removed = await svc.ForceComplete(id);

            return removed ? Results.NoContent() : Results.NotFound();
        });

        // Adapters — outbound service-call observability. IAdapterQueryService is always registered by
        // AddWarp (dashboard-only processes resolve it), so these endpoints are non-nullable; the
        // sidebar nav is gated on the addons flag (IWarpAdapters presence), not on a 404.
        apiGroup.MapGet("adapters", async ([FromServices] IAdapterQueryService svc, [FromQuery] string? application, CancellationToken ct) =>
            string.IsNullOrEmpty(application)
                ? Results.Ok(await svc.GetAdapters(ct))
                : Results.Ok(await svc.GetAdapterStatsByApplication(application, ct)));

        apiGroup.MapGet("adapters/history", async ([FromServices] IAdapterQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetGlobalHistory(ct)));

        apiGroup.MapGet("adapters/{name}", async ([FromServices] IAdapterQueryService svc, string name, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return Results.BadRequest();
            }

            var detail = await svc.GetAdapterDetail(name, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapGet("adapters/{name}/calls/{id}", async ([FromServices] IAdapterQueryService svc, string name, Guid id, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return Results.BadRequest();
            }

            var detail = await svc.GetCallDetail(name, id, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        // Endpoints — inbound endpoint observability. IEndpointQueryService is always registered by AddWarp
        // (dashboard-only processes resolve it); the sidebar nav is gated on the addons flag
        // (IEndpointCallRecorder presence), not on a 404. The {id} is the URL-safe encoded route identity.
        apiGroup.MapGet("endpoints", async ([FromServices] IEndpointQueryService svc, [FromQuery] string? application, CancellationToken ct) =>
            string.IsNullOrEmpty(application)
                ? Results.Ok(await svc.GetEndpoints(ct))
                : Results.Ok(await svc.GetEndpointStatsByApplication(application, ct)));

        apiGroup.MapGet("endpoints/history", async ([FromServices] IEndpointQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetGlobalHistory(ct)));

        apiGroup.MapGet("endpoints/{id}", async ([FromServices] IEndpointQueryService svc, string id, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return Results.BadRequest();
            }

            var detail = await svc.GetEndpointDetail(id, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapGet("endpoints/{id}/calls/{callId}", async ([FromServices] IEndpointQueryService svc, string id, Guid callId, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return Results.BadRequest();
            }

            var detail = await svc.GetCallDetail(id, callId, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        // Client (browser) observability (§8.27). IClientEventQueryService is always registered by AddWarp, so
        // these resolve in dashboard-only / publisher-only processes without the ingest endpoint.
        apiGroup.MapGet("client/summary", async ([FromServices] IClientEventQueryService svc, [FromQuery] string? application, CancellationToken ct) =>
            Results.Ok(await svc.GetSummary(application, ct)));

        apiGroup.MapGet("client/applications", async ([FromServices] IClientEventQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetApplications(ct)));

        // One frontend's health and problems, by application NAME. 404 when no client event of it is stored.
        apiGroup.MapGet("client/overview", async ([FromServices] IClientApplicationQueryService svc, [FromQuery] string? application, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(application))
            {
                return Results.BadRequest(new { error = "'application' is required." });
            }

            var overview = await svc.GetOverview(application, ct);

            return overview is null ? Results.NotFound() : Results.Ok(overview);
        });

        // The stored browser errors behind an issue, for its drill-down to an event and a session.
        apiGroup.MapGet("client/issues/{fingerprint}/events", async (
            [FromServices] IClientApplicationQueryService svc,
            string fingerprint,
            [FromQuery] string? application,
            CancellationToken ct) =>
            string.IsNullOrWhiteSpace(application)
                ? Results.BadRequest(new { error = "'application' is required." })
                : Results.Ok(await svc.GetIssueEvents(application, fingerprint, ct)));

        apiGroup.MapGet("client/events", async (
            [FromServices] IClientEventQueryService svc,
            [FromQuery] string? application,
            [FromQuery] string? type,
            [FromQuery] string? session,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            // page/pageSize are NULLABLE so the SPA can omit them for the first page — a non-nullable int
            // query param would 400 when absent (matches the webhooks route pattern).
            var parsedType = Enum.TryParse<ClientEventType>(type, ignoreCase: true, out var t) ? t : (ClientEventType?)null;
            var filter = new ClientEventFilter
            {
                Application = application,
                Type = parsedType,
                SessionId = session,
                Page = page ?? 0,
                PageSize = pageSize ?? 50,
            };

            return Results.Ok(await svc.GetEvents(filter, ct));
        });

        apiGroup.MapGet("client/events/{id}", async ([FromServices] IClientEventQueryService svc, Guid id, CancellationToken ct) =>
        {
            var detail = await svc.GetEvent(id, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapGet("client/sessions/{sessionId}", async ([FromServices] IClientEventQueryService svc, string sessionId, CancellationToken ct) =>
        {
            var session = await svc.GetSession(sessionId, ct);

            return session is null ? Results.NotFound() : Results.Ok(session);
        });

        // Setup of browser frontends (§8.27): refused requests, and the path for the script tag.
        apiGroup.MapGet("client/setup", async ([FromServices] IClientFrontendQueryService svc, HttpContext http, CancellationToken ct) =>
        {
            var setup = await svc.GetSetup(ct);

            return Results.Ok(setup.IngestPath is null ? setup : setup with { IngestPath = http.Request.PathBase + setup.IngestPath });
        });

        // Error grouping / Issues per §8.29. The query + command services are always registered by AddWarp, so
        // dashboard-only processes resolve them and these data routes are non-nullable. The sidebar Issues nav is
        // always shown as a Core feature with no addons flag. Enum filters bind as nullable strings parsed
        // case-insensitively so the SPA can omit them — a nullable int query param would reject a bad value.
        apiGroup.MapGet("issues", async (
            [FromServices] IErrorGroupQueryService svc,
            [FromQuery] string? source,
            [FromQuery] string? status,
            [FromQuery] string? application,
            [FromQuery] string? kind,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            var parsedSource = Enum.TryParse<ErrorSource>(source, ignoreCase: true, out var s) ? s : (ErrorSource?)null;
            var parsedStatus = Enum.TryParse<ErrorGroupStatus>(status, ignoreCase: true, out var st) ? st : (ErrorGroupStatus?)null;
            var parsedKind = Enum.TryParse<ErrorKind>(kind, ignoreCase: true, out var k) ? k : (ErrorKind?)null;

            return Results.Ok(await svc.GetGroups(parsedSource, parsedStatus, application, parsedKind, page ?? 0, pageSize ?? 50, ct));
        });

        apiGroup.MapGet("issues/{fingerprint}", async ([FromServices] IErrorGroupQueryService svc, string fingerprint, CancellationToken ct) =>
        {
            var detail = await svc.GetGroup(fingerprint, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapPost("issues/{fingerprint}/status", async ([FromServices] IErrorGroupCommandService svc, string fingerprint, [FromBody] ErrorGroupStatusRequest body, CancellationToken ct) =>
        {
            var updated = await svc.SetStatus(fingerprint, body.Status, ct);

            return updated ? Results.NoContent() : Results.NotFound();
        });

        // SLO / error-budget objectives (§8.31). ISloQueryService / ISloCommandService are always registered by
        // AddWarp (dashboard-only processes resolve them); the sidebar nav is gated on the addons `slo` flag
        // (ISloMarker presence), not a 404.
        apiGroup.MapGet("slo", async ([FromServices] ISloQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetObjectives(ct)));

        apiGroup.MapGet("slo/{id:int}", async ([FromServices] ISloQueryService svc, int id, CancellationToken ct) =>
        {
            var objective = await svc.GetObjective(id, ct);

            return objective is null ? Results.NotFound() : Results.Ok(objective);
        });

        apiGroup.MapPost("slo", async (
            [FromServices] ISloCommandService svc,
            [FromServices] IMetricQueryService metrics,
            [FromServices] IOptions<WarpConfiguration> configuration,
            [FromBody] SloUpsertRequest body,
            CancellationToken ct) =>
        {
            var definition = body.ToDefinition();

            // Metric kinds validate against the registry kind of both instruments (a gauge has no event count, as a
            // primary or as a gap's secondary) and the hourly retention (R29: a 7-day baseline must still be hourly).
            // The seeder runs the same validator.
            var (ok, error) = await Warp.Core.Slo.SloDefinitionValidator.ValidateAsync(definition, metrics, configuration.Value.HourlyStatisticsRetention, ct);
            if (!ok)
            {
                return Results.BadRequest(error);
            }

            var id = await svc.Upsert(definition, ct);

            // 0: the edited objective was deleted meanwhile; an edit never re-creates it.
            return id == 0
                ? Results.NotFound(new { error = "The SLO objective no longer exists: it was deleted while you edited it." })
                : Results.Ok(new { id });
        });

        apiGroup.MapDelete("slo/{id:int}", async ([FromServices] ISloCommandService svc, int id, CancellationToken ct) =>
        {
            bool deleted;
            try
            {
                deleted = await svc.Delete(id, ct);
            }
            catch (TimeoutException)
            {
                // The delete also removes the objective's board tiles, under the board lock a board write or a seed held.
                return BoardBusy();
            }

            return deleted ? Results.NoContent() : Results.NotFound();
        });

        apiGroup.MapPost("slo/{id:int}/ack", async ([FromServices] ISloCommandService svc, [FromServices] TimeProvider timeProvider, int id, [FromBody] SloAckRequest body, CancellationToken ct) =>
        {
            var until = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(body.Minutes <= 0 ? 60 : body.Minutes);
            var acked = await svc.Acknowledge(id, until, ct);

            return acked ? Results.NoContent() : Results.NotFound();
        });

        // Collected application metrics. IMetricQueryService is always registered by AddWarp (dashboard-only
        // processes resolve it); the nav is gated on the addons `metrics` flag, not a 404. No per-route auth —
        // these inherit the group's conventions (§1.5). {id} is the URL-safe base64 of the instrument name.
        apiGroup.MapGet("metrics", async ([FromServices] IMetricQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListInstruments(ct)));

        apiGroup.MapGet("metrics/{id}/series", async ([FromServices] IMetricQueryService svc, string id, HttpRequest request, CancellationToken ct) =>
        {
            var instrument = UrlSafeId.TryDecode(id);
            if (string.IsNullOrEmpty(instrument))
            {
                return Results.NotFound();
            }

            if (!MetricSeriesRequestParser.TryParse(request.Query, out var query, out var error))
            {
                return Results.BadRequest(new { error });
            }

            try
            {
                var series = await svc.GetSeries(instrument, query, ct);

                return series is null ? Results.NotFound() : Results.Ok(series);
            }
            catch (MetricQueryValidationException e)
            {
                // The service enforces its own limits (defence in depth); what it rejects as invalid is the caller's
                // 400. Anything else is a server fault and surfaces as a 500.
                return Results.BadRequest(new { error = e.Message });
            }
        });

        // Metrics health board (#326). IMetricBoardQueryService / IMetricBoardCommandService are always registered by
        // AddWarp (dashboard-only hosts resolve them without AddMetrics); the board is a view of the Metrics page, so it
        // rides the same `metrics` nav flag. Same group conventions (§1.5) as every other route, writes included, like
        // the SLO upsert. Literal segments, so they win over metrics/{id}.
        // ?board={id} picks a named board; without it the Default board (which owns the tiles stored before named boards).
        apiGroup.MapGet("metrics/board", async ([FromServices] IMetricBoardQueryService svc, HttpRequest request, CancellationToken ct) =>
        {
            if (!MetricSeriesRequestParser.TryParseRange(request.Query, out var from, out var to, out var error))
            {
                return Results.BadRequest(new { error });
            }

            if (!TryParseBoardId(request.Query, out var boardId))
            {
                return Results.BadRequest(new { error = "'board' must be a board id." });
            }

            try
            {
                if (boardId is null)
                {
                    return Results.Ok(await svc.GetBoard(from, to, ct));
                }

                var board = await svc.GetBoard(boardId.Value, from, to, ct);

                return board is null
                    ? Results.NotFound(new { error = "The metric board no longer exists." })
                    : Results.Ok(board);
            }
            catch (MetricQueryValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        // Named boards: the picker's list (the Default board is created here on first use, so it always has an id to
        // rename and to move tiles to), create/rename, and delete with its tiles. Writes take the board lock, so a busy
        // lock is a 503 like the tile insert.
        apiGroup.MapGet("metrics/boards", async (
            [FromServices] IMetricBoardQueryService svc,
            [FromServices] IMetricBoardCommandService command,
            CancellationToken ct) =>
        {
            try
            {
                await command.EnsureDefaultBoard(ct);
            }
            catch (TimeoutException)
            {
                return BoardBusy();
            }

            return Results.Ok(await svc.GetBoards(ct));
        });

        apiGroup.MapPost("metrics/boards", async (
            [FromServices] IMetricBoardCommandService svc,
            [FromBody] MetricBoardUpsertRequest body,
            HttpContext http,
            CancellationToken ct) =>
        {
            var board = body.ToBoard();
            if (!Warp.Core.Metrics.MetricBoardValidation.TryValidateBoard(board, out var error))
            {
                return Results.BadRequest(new { error });
            }

            MetricBoardWriteResult result;
            try
            {
                result = await svc.UpsertBoard(board, DashboardUser.Name(http), ct);
            }
            catch (TimeoutException)
            {
                return BoardBusy();
            }

            return result.Status switch
            {
                MetricBoardWriteStatus.Saved => Results.Ok(new { id = result.Id }),
                MetricBoardWriteStatus.NotFound => Results.NotFound(new { error = "The metric board no longer exists: it was deleted while you edited it." }),
                MetricBoardWriteStatus.NameTaken => Results.BadRequest(new { error = $"A metric board named '{board.Name}' already exists." }),
                _ => Results.BadRequest(new { error = $"At most {Warp.Core.Metrics.MetricBoardValidation.MaxBoards} metric boards can exist." }),
            };
        });

        apiGroup.MapDelete("metrics/boards/{id:int}", async ([FromServices] IMetricBoardCommandService svc, int id, HttpContext http, CancellationToken ct) =>
        {
            MetricBoardDeleteStatus status;
            try
            {
                status = await svc.DeleteBoard(id, DashboardUser.Name(http), ct);
            }
            catch (TimeoutException)
            {
                return BoardBusy();
            }

            return status switch
            {
                MetricBoardDeleteStatus.Deleted => Results.NoContent(),
                MetricBoardDeleteStatus.DefaultBoard => Results.BadRequest(new { error = "The Default board cannot be deleted." }),
                _ => Results.NotFound(new { error = "The metric board no longer exists." }),
            };
        });

        apiGroup.MapGet("metrics/board/tiles", async ([FromServices] IMetricBoardQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetTiles(ct)));

        apiGroup.MapPost("metrics/board/tiles", async (
            [FromServices] IMetricBoardCommandService svc,
            [FromServices] IMetricQueryService metrics,
            [FromServices] ISloQueryService objectives,
            [FromBody] MetricBoardTileUpsertRequest body,
            CancellationToken ct) =>
        {
            var tile = body.ToTile();

            // The seeder runs the same validator: the instrument's registry kind decides whether a ratio is allowed, and an
            // SLO tile must name an existing objective.
            var (ok, error) = await Warp.Core.Metrics.MetricBoardTileValidator.ValidateAsync(tile, metrics, objectives, ct);
            if (!ok)
            {
                return Results.BadRequest(error);
            }

            int? id;
            try
            {
                id = await svc.Upsert(tile, ct);
            }
            catch (TimeoutException)
            {
                // Another write or a replica's seed held the board lock past the wait: busy, not broken, so a retry
                // can succeed. 503 rather than the unhandled 500.
                return BoardBusy();
            }

            if (id == IMetricBoardCommandService.ObjectiveMissing)
            {
                // The objective was deleted after the validator saw it (the upsert checks again under the board lock).
                return Results.BadRequest(Warp.Core.Metrics.MetricBoardTileValidator.ObjectiveNotFound);
            }

            if (id == 0)
            {
                // The edited tile, or the board it is put on, was deleted meanwhile; an edit never re-creates either.
                return Results.NotFound(new { error = "The metric board tile or its board no longer exists: it was deleted while you edited it." });
            }

            if (id is not null)
            {
                return Results.Ok(new { id });
            }

            return Results.BadRequest(tile.Kind == MetricTileKind.Chart
                ? $"A metric board holds at most {Warp.Core.Metrics.MetricBoardValidation.MaxTiles} tiles, of which at most {Warp.Core.Metrics.MetricBoardValidation.MaxChartTiles} charts."
                : $"A metric board holds at most {Warp.Core.Metrics.MetricBoardValidation.MaxTiles} tiles.");
        });

        apiGroup.MapDelete("metrics/board/tiles/{id:int}", async ([FromServices] IMetricBoardCommandService svc, int id, CancellationToken ct) =>
        {
            var deleted = await svc.Delete(id, ct);

            return deleted ? Results.NoContent() : Results.NotFound();
        });

        // Metric annotations (#333): known-issue notes on an instrument (optionally filtered) or an SLO objective. The
        // services are always registered by AddWarp (dashboard-only hosts resolve them) and the routes carry the group's
        // conventions (§1.5) like every other admin write. The author is the authenticated dashboard user, never a body
        // field; the audit is the command service's structured LogInformation, naming that user.
        apiGroup.MapGet("annotations", async ([FromServices] IMetricAnnotationQueryService svc, HttpRequest request, CancellationToken ct) =>
        {
            if (!MetricSeriesRequestParser.TryParseAnnotationQuery(request.Query, out var query, out var error))
            {
                return Results.BadRequest(new { error });
            }

            try
            {
                return Results.Ok(await svc.GetAnnotations(query, ct));
            }
            catch (MetricQueryValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        apiGroup.MapPost("annotations", async (
            [FromServices] IMetricAnnotationCommandService svc,
            [FromServices] IMetricQueryService metrics,
            [FromServices] ISloQueryService slos,
            [FromBody] MetricAnnotationUpsertRequest body,
            HttpContext http,
            CancellationToken ct) =>
        {
            var annotation = body.ToAnnotation();
            var (ok, error) = await Warp.Core.Metrics.MetricAnnotationValidator.ValidateAsync(annotation, metrics, slos, ct);
            if (!ok)
            {
                return Results.BadRequest(error);
            }

            var id = await svc.Upsert(annotation, DashboardUser.Name(http), ct);

            // null: the edited note was deleted meanwhile; an edit never re-creates it.
            return id is null
                ? Results.NotFound(new { error = "The annotation no longer exists: it was deleted while you edited it." })
                : Results.Ok(new { id });
        });

        apiGroup.MapDelete("annotations/{id:int}", async ([FromServices] IMetricAnnotationCommandService svc, int id, HttpContext http, CancellationToken ct) =>
        {
            var deleted = await svc.Delete(id, DashboardUser.Name(http), ct);

            return deleted ? Results.NoContent() : Results.NotFound();
        });

        // Webhooks — durable outbound delivery. IWebhookQueryService / IWebhookCommandService are always
        // registered by AddWarp (dashboard-only processes resolve them), so these data routes are
        // non-nullable; the sidebar nav is gated on the addons flag (IWebhookRedeliveryEnqueuer presence),
        // not on a 404. Attempt timelines ride on the detail payload (AdapterCallLog via CorrelationId).
        apiGroup.MapGet("webhooks", async (
            [FromServices] IWebhookQueryService svc,
            [FromQuery] int? status,
            [FromQuery] string? eventType,
            [FromQuery] string? reference,
            [FromQuery] string? group,
            [FromQuery] DateTime? since,
            [FromQuery] DateTime? until,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            var filter = new WebhookDeliveryFilter
            {
                Status = status.HasValue ? (WebhookDeliveryStatus?)status.Value : null,
                EventType = eventType,
                Reference = reference,
                GroupName = group,
                Since = since,
                Until = until,
                Page = page ?? 0,
                PageSize = pageSize ?? 20,
            };

            return Results.Ok(await svc.GetDeliveries(filter, ct));
        });

        apiGroup.MapGet("webhooks/groups", async (
            [FromServices] IWebhookQueryService svc,
            [FromQuery] string? by,
            CancellationToken ct) =>
        {
            var dimension = string.Equals(by, "endpoint", StringComparison.OrdinalIgnoreCase)
                ? WebhookGroupBy.Endpoint
                : WebhookGroupBy.EventType;

            return Results.Ok(await svc.GetGroups(dimension, ct));
        });

        apiGroup.MapGet("webhooks/history", async (
            [FromServices] IWebhookQueryService svc,
            [FromQuery] string? eventType,
            [FromQuery] string? group,
            CancellationToken ct) =>
        {
            var filter = new WebhookDeliveryFilter { EventType = eventType, GroupName = group };

            return Results.Ok(await svc.GetDeliveryHistory(filter, ct));
        });

        apiGroup.MapGet("webhooks/summary", async ([FromServices] IWebhookQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetSummary(ct)));

        apiGroup.MapGet("webhooks/{id}", async ([FromServices] IWebhookQueryService svc, Guid id, CancellationToken ct) =>
        {
            var detail = await svc.GetDeliveryDetail(id, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapPost("webhooks/{id}/redeliver", async ([FromServices] IWebhookCommandService svc, Guid id, CancellationToken ct) =>
        {
            var result = await svc.Redeliver(id, ct);

            return result switch
            {
                WebhookRedeliveryResult.Enqueued => Results.Ok(),
                WebhookRedeliveryResult.NotFound => Results.NotFound(),
                WebhookRedeliveryResult.Rejected => Results.Conflict(
                    new { message = "Delivery is already pending — it already has a live executor job." }),
                WebhookRedeliveryResult.Unavailable => Results.Conflict(
                    new { message = "Redelivery is unavailable in this process — no webhooks worker is wired here. Redeliver from a server host running AddWebhooks()." }),
                _ => Results.NotFound(),
            };
        });

        apiGroup.MapPost("webhooks/{id}/cancel", async ([FromServices] IWebhookCommandService svc, Guid id, CancellationToken ct) =>
        {
            var result = await svc.Cancel(id, ct);

            return result switch
            {
                WebhookCancelResult.Cancelled => Results.Ok(),
                WebhookCancelResult.Rejected => Results.Conflict(
                    new { message = "Delivery is already settled (delivered, exhausted or cancelled) — only pending or parked deliveries can be cancelled." }),
                _ => Results.NotFound(),
            };
        });

        // Endpoint (delivery group) actions (8.1). The group travels in the query string: a group name is the host's
        // own identifier and may contain characters that do not survive a path segment.
        apiGroup.MapPost("webhooks/groups/cancel", async ([FromServices] IWebhookCommandService svc, [FromQuery] string? group, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(group))
            {
                return Results.BadRequest(new { message = "The group query parameter is required." });
            }

            return Results.Ok(new { cancelled = await svc.CancelGroup(group, ct) });
        });

        apiGroup.MapPost("webhooks/groups/retry", async ([FromServices] IWebhookCommandService svc, [FromQuery] string? group, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(group))
            {
                return Results.BadRequest(new { message = "The group query parameter is required." });
            }

            var result = await svc.ProbeEndpoint(group, ct);

            return result switch
            {
                WebhookProbeResult.Probing => Results.Ok(),
                WebhookProbeResult.NotFound => Results.NotFound(new { message = "No endpoint health is recorded for this group." }),
                WebhookProbeResult.NotFailing => Results.Conflict(new { reason = "healthy", message = "The endpoint is healthy — there is nothing to retry." }),
                WebhookProbeResult.NothingParked => Results.Conflict(new { reason = "nothing-parked", message = "The endpoint has no parked delivery to re-send; it recovers on its next successful delivery." }),
                _ => Results.Conflict(new { reason = "unavailable", message = "Retry is unavailable in this process — no webhooks worker is wired here." }),
            };
        });

        apiGroup.MapGet("services", async ([FromServices] IBackgroundServiceQueryService svc, CancellationToken ct) =>
        {
            var list = await svc.ListAsync(ct);

            return Results.Ok(list);
        });

        apiGroup.MapGet("services/{name}", async ([FromServices] IBackgroundServiceQueryService svc, string name, CancellationToken ct) =>
        {
            var detail = await svc.GetAsync(name, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapGet("services/{name}/logs", async (
            [FromServices] IBackgroundServiceQueryService svc,
            string name,
            [FromQuery] BackgroundServiceLogSource? source,
            [FromQuery] int? level,
            [FromQuery] long? fromId,
            [FromQuery] int? limit,
            CancellationToken ct) =>
        {
            var minLevel = level.HasValue ? (Microsoft.Extensions.Logging.LogLevel?)level.Value : null;
            var logs = await svc.GetLogsAsync(name, source, minLevel, fromId, limit ?? 100, ct);

            return Results.Ok(logs);
        });

        apiGroup.MapGet("services/{name}/lease", async ([FromServices] IBackgroundServiceQueryService svc, string name, CancellationToken ct) =>
        {
            var lease = await svc.GetLeaseAsync(name, ct);

            return lease is null ? Results.NotFound() : Results.Ok(lease);
        });

        // Applications — multi-app observability roster (§8.19). IApplicationQueryService is always
        // registered by AddWarp (dashboard-only processes resolve it), so these routes are non-nullable; the
        // Applications page is the renamed Servers page and is always shown. The {id} is the URL-safe base64
        // of the application name (UrlSafeId.Encode/TryDecode — the shared codec, also used by the endpoints
        // detail route).
        apiGroup.MapGet("applications", async ([FromServices] IApplicationQueryService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetApplications(ct)));

        // Detected deploys (§8.23) across every application, newest first; ?application= narrows to one by NAME (the
        // Metrics page's application filter is a name, not a route id). A literal segment, so it wins over {id}.
        apiGroup.MapGet("applications/deploys", async (
            [FromServices] IApplicationDeployQueryService svc,
            [FromQuery] string? application,
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            CancellationToken ct) =>
        {
            var fromUtc = ToUtc(from);
            var toUtc = ToUtc(to);
            if (fromUtc >= toUtc)
            {
                return Results.BadRequest(new { error = "'from' must be before 'to'." });
            }

            var name = string.IsNullOrEmpty(application) ? null : application;

            return Results.Ok(await svc.GetDeploys(name, fromUtc, toUtc, ct));
        });

        // Post-deploy verdict: pass / warn / fail / pending / noData for one deploy of an application, by NAME (a CI step
        // knows the name, not the route id). Read-only, under the group's conventions like every route (§1.5); a literal
        // segment, so it wins over {id}. 400 for bad input, 404 when no recorded deploy matches.
        apiGroup.MapGet("applications/verdict", async (
            [FromServices] IDeployVerdictService svc,
            [FromQuery] string? application,
            [FromQuery] string? version,
            [FromQuery] string? environment,
            [FromQuery] string? minWindowMinutes,
            [FromQuery] string? minCoverage,
            [FromQuery] string? board,
            CancellationToken ct) =>
        {
            if (!DeployVerdictQuery.TryCreate(application, version, environment, minWindowMinutes, minCoverage, board, out var query, out var error))
            {
                return Results.BadRequest(new { error });
            }

            DeployVerdictModel? verdict;
            try
            {
                verdict = await svc.GetVerdict(query, ct);
            }
            catch (MetricBoardNotFoundException e)
            {
                return Results.NotFound(new { error = e.Message });
            }

            return verdict is null
                ? Results.NotFound(new { error = "No recorded deploy of that application matches the version and environment." })
                : Results.Ok(verdict);
        });

        apiGroup.MapGet("applications/{id}/deploys", async (
            [FromServices] IApplicationDeployQueryService svc,
            string id,
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            CancellationToken ct) =>
        {
            var application = UrlSafeId.TryDecode(id);
            if (application is null)
            {
                return Results.NotFound();
            }

            var fromUtc = ToUtc(from);
            var toUtc = ToUtc(to);

            return fromUtc >= toUtc
                ? Results.BadRequest(new { error = "'from' must be before 'to'." })
                : Results.Ok(await svc.GetDeploys(application, fromUtc, toUtc, ct));
        });

        apiGroup.MapGet("applications/{id}", async ([FromServices] IApplicationQueryService svc, string id, CancellationToken ct) =>
        {
            var application = UrlSafeId.TryDecode(id);
            if (application is null)
            {
                return Results.NotFound();
            }

            var detail = await svc.GetApplicationDetail(application, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        apiGroup.MapGet("applications/{id}/instances/{instanceId}", async ([FromServices] IApplicationQueryService svc, string id, Guid instanceId, CancellationToken ct) =>
        {
            var application = UrlSafeId.TryDecode(id);
            if (application is null)
            {
                return Results.NotFound();
            }

            var detail = await svc.GetInstanceDetail(application, instanceId, ct);

            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        // Global job execution metrics (by-type / by-handler, from the durable Statistic aggregates, so they
        // survive Job-row cleanup). Optional ?application= narrows to a single executor application. The model
        // carries both ByType and ByHandler; the Jobs-by-Type page toggles between them client-side.
        apiGroup.MapGet("jobs/metrics", async ([FromServices] IJobQueryService svc, [FromQuery] string? application) =>
            Results.Ok(await svc.GetJobExecutionMetrics(application)));

        // Per-queue SLIs: queue-wait latency (avg + p95/p99, from the durable qwait fold) + latest backlog
        // depth/oldest-age (§8.26). Optional ?application= narrows to a single executor application. Always
        // registered (IJobQueryService is always registered by AddWarp), like jobs/metrics.
        apiGroup.MapGet("queues/metrics", async ([FromServices] IJobQueryService svc, [FromQuery] string? application) =>
            Results.Ok(await svc.GetQueueMetrics(application)));

        // Per-app job execution metrics (by-type / by-handler, from the durable Statistic aggregates).
        apiGroup.MapGet("applications/{id}/jobstats", async ([FromServices] IJobQueryService svc, string id) =>
        {
            var application = UrlSafeId.TryDecode(id);

            return application is null
                ? Results.NotFound()
                : Results.Ok(await svc.GetJobExecutionMetrics(application));
        });

        // Extension manifests
        var manifests = extensions.ConvertAll(x => x.GetManifest());
        apiGroup.MapGet("extensions", () => manifests);

        // Extension API endpoints (each under /ext/{name}/, so they inherit the group's authorization)
        foreach (var ext in extensions)
        {
            var extGroup = apiGroup.MapGroup($"ext/{ext.Name}");
            ext.MapEndpoints(extGroup);
        }

        return apiGroup;
    }

    // Query-bound instants are compared with UTC columns: an offset-bearing value is converted, a bare one is read as UTC.
    private static DateTime? ToUtc(DateTime? value)
    {
        return value switch
        {
            null => null,
            { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
            { Kind: DateTimeKind.Unspecified } unspecified => DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
            { } utc => utc,
        };
    }

    // Another board write or a replica's seed held the board lock past the wait: busy, not broken, so a retry can succeed.
    private static IResult BoardBusy()
        => Results.Json(
            new { error = "The metric board is busy with another change; try again." },
            statusCode: StatusCodes.Status503ServiceUnavailable);

    // ?board= on the board read: absent or blank = the Default board, else a positive board id.
    private static bool TryParseBoardId(IQueryCollection query, out int? boardId)
    {
        boardId = null;
        var text = query["board"].ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            return false;
        }

        boardId = parsed;

        return true;
    }

    // The manager refuses a name over the column length by throwing; answer 400 before reaching it.
    private static IResult? RejectConcurrencyName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.BadRequest();
        }

        return name.Length > MaxConcurrencyNameLength ? Results.BadRequest(new { error = ConcurrencyNameTooLong }) : null;
    }

    // Decodes the URL-safe base64 {id} segment back to the recurring job's name and runs the action
    // against it. A malformed id, an empty name, and a name no definition matches are all the same
    // answer over HTTP — 404 — so the ArgumentException IRecurringJobService throws for an unknown
    // name (and its normalizer throws for an unusable one) does not surface as a 500.
    private static async Task<IResult> RecurringAction(string id, Func<string, Task<IResult>> action)
    {
        var name = UrlSafeId.TryDecode(id);

        if (string.IsNullOrWhiteSpace(name))
        {
            return Results.NotFound();
        }

        try
        {
            return await action(name);
        }
        catch (ArgumentException)
        {
            return Results.NotFound();
        }
    }
}

// Validates the series query string at the boundary: a bad range, percentile, compare offset or filter is a 400, never a 500.
internal static class MetricSeriesRequestParser
{
    // The service's own limits: it enforces them too, so the parser and the service can never disagree.
    private const int MaxRangeDays = IMetricQueryService.MaxRangeDays;
    private const int MaxFilters = IMetricQueryService.MaxFilters;
    private const int MaxNameLength = 128;
    private const int MaxFilterValueLength = 512;

    // The UI sends Date.toISOString() ("...ss.fffZ"); "O" is .NET's round-trip form. Nothing else is accepted, so a
    // culture-dependent or partial timestamp is a 400 instead of a guess.
    private static readonly string[] InstantFormats = ["O", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"];

    // The from/to pair every metric read takes (the series and the health board): ISO instants, from before to, within
    // the readable calendar and at most MaxRangeDays apart.
    public static bool TryParseRange(IQueryCollection query, out DateTime from, out DateTime to, [NotNullWhen(false)] out string? error)
    {
        to = default;
        if (!TryParseInstant(query["from"].ToString(), out from) || !TryParseInstant(query["to"].ToString(), out to))
        {
            error = "from and to are required ISO 8601 timestamps.";

            return false;
        }

        if (from >= to)
        {
            error = "from must be before to.";

            return false;
        }

        if (from < IMetricQueryService.EarliestFrom || to > IMetricQueryService.LatestTo)
        {
            error = "from and to are out of the readable range.";

            return false;
        }

        if (to - from > TimeSpan.FromDays(MaxRangeDays))
        {
            error = $"The range must not exceed {MaxRangeDays} days.";

            return false;
        }

        error = null;

        return true;
    }

    public static bool TryParse(IQueryCollection query, [NotNullWhen(true)] out MetricSeriesQuery? parsed, [NotNullWhen(false)] out string? error)
    {
        parsed = null;

        if (!TryParseRange(query, out var from, out var to, out error))
        {
            return false;
        }

        int? percentile = null;
        var percentileText = query["percentile"].ToString();
        if (percentileText.Length > 0)
        {
            if (!int.TryParse(percentileText, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 1 or > 99)
            {
                error = "percentile must be an integer between 1 and 99.";

                return false;
            }

            percentile = value;
        }

        var compare = new List<MetricCompareOffset>();
        foreach (var label in query["compare"].SelectMany(x => (x ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!MetricCompareOffsets.TryParse(label, out var offset))
            {
                error = "compare must be 1d, 7d or both (comma-separated).";

                return false;
            }

            compare.Add(offset.Value);
        }

        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var filter in query["filter"])
        {
            var separator = (filter ?? string.Empty).IndexOf(':', StringComparison.Ordinal);
            if (filter is null || separator <= 0 || separator == filter.Length - 1)
            {
                error = "filter must be key:value.";

                return false;
            }

            var key = filter[..separator];
            var value = filter[(separator + 1)..];
            if (key.Length > MaxNameLength || value.Length > MaxFilterValueLength)
            {
                error = $"A filter key must be at most {MaxNameLength} characters and a value at most {MaxFilterValueLength}.";

                return false;
            }

            var star = value.IndexOf('*', StringComparison.Ordinal);
            if (key.Contains('*', StringComparison.Ordinal) || (star >= 0 && star != value.Length - 1))
            {
                error = "A filter key must not contain '*', and a value may only use '*' as its last character.";

                return false;
            }

            if (!filters.TryAdd(key, value))
            {
                error = $"filter key '{key}' appears more than once.";

                return false;
            }
        }

        if (filters.Count > MaxFilters)
        {
            error = $"At most {MaxFilters} filters are allowed.";

            return false;
        }

        var application = NullIfEmpty(query["application"].ToString());
        var breakdown = NullIfEmpty(query["breakdown"].ToString());
        if (application?.Length > MaxNameLength || breakdown?.Length > MaxNameLength)
        {
            error = $"application and breakdown must be at most {MaxNameLength} characters.";

            return false;
        }

        parsed = new MetricSeriesQuery
        {
            From = from,
            To = to,
            Application = application,
            Breakdown = breakdown,
            Filters = filters,
            Compare = compare,
            Percentile = percentile,
        };
        error = null;

        return true;
    }

    // GET annotations: ?instrument= or ?slo= (an objective id), and an optional ?from= / ?to= window (ISO instants,
    // either end open). Shape errors are a 400 here; both targets or an inverted window are the service's 400.
    public static bool TryParseAnnotationQuery(IQueryCollection query, [NotNullWhen(true)] out MetricAnnotationQuery? parsed, [NotNullWhen(false)] out string? error)
    {
        parsed = null;

        var sloText = query["slo"].ToString();
        int? slo = null;
        if (sloText.Length > 0)
        {
            if (!int.TryParse(sloText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                error = "slo must be a positive objective id.";

                return false;
            }

            slo = id;
        }

        DateTime? from = null;
        DateTime? to = null;
        var fromText = query["from"].ToString();
        var toText = query["to"].ToString();
        if (fromText.Length > 0)
        {
            if (!TryParseInstant(fromText, out var instant))
            {
                error = "from must be an ISO 8601 timestamp.";

                return false;
            }

            from = DateTime.SpecifyKind(instant, DateTimeKind.Utc);
        }

        if (toText.Length > 0)
        {
            if (!TryParseInstant(toText, out var instant))
            {
                error = "to must be an ISO 8601 timestamp.";

                return false;
            }

            to = DateTime.SpecifyKind(instant, DateTimeKind.Utc);
        }

        parsed = new MetricAnnotationQuery
        {
            Instrument = NullIfEmpty(query["instrument"].ToString()),
            SloDefinitionId = slo,
            From = from,
            To = to,
        };
        error = null;

        return true;
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseInstant(string text, out DateTime instant)
        => DateTime.TryParseExact(text, InstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out instant);
}

internal sealed record ErrorGroupStatusRequest(ErrorGroupStatus Status);

internal sealed record SloUpsertRequest(
    int Id,
    string Name,
    SloKind Kind,
    string Dimension,
    string? Application,
    double TargetValue,
    int? Percentile,
    int WindowSeconds,
    bool Enabled,
    string? TagFilter = null,
    string? SecondaryMetric = null,
    string? SecondaryTagFilter = null,
    string? RatioTag = null,
    string? GoodValues = null,
    string? BadValues = null,
    int? BaselineDays = null,
    SloComparison? Comparison = null,
    SloGaugeAggregate? GaugeAggregate = null)
{
    public Warp.Core.Data.Entities.SloDefinition ToDefinition() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Dimension = Dimension,
        Application = Application,
        TargetValue = TargetValue,
        Percentile = Percentile,
        WindowSeconds = WindowSeconds,
        Enabled = Enabled,
        TagFilter = TagFilter,
        SecondaryMetric = SecondaryMetric,
        SecondaryTagFilter = SecondaryTagFilter,
        RatioTag = RatioTag,
        GoodValues = GoodValues,
        BadValues = BadValues,
        BaselineDays = BaselineDays,
        Comparison = Comparison,
        GaugeAggregate = GaugeAggregate,
    };
}

internal sealed record MetricBoardTileUpsertRequest(
    int Id,
    string Name,
    string Instrument,
    MetricTileKind Kind = MetricTileKind.Value,
    int Position = 0,
    string? Application = null,
    string? TagFilter = null,
    string? RatioTag = null,
    string? GoodValues = null,
    string? BadValues = null,
    SloGaugeAggregate? GaugeAggregate = null,
    MetricTileStatusRule StatusRule = MetricTileStatusRule.None,
    SloComparison? Comparison = null,
    double? Threshold = null,
    int? BaselineDays = null,
    double? MaxDeviation = null,
    MetricDeviationDirection? DeviationDirection = null,
    int? BoardId = null,
    string? ChartQuery = null,
    int? SloDefinitionId = null)
{
    public Warp.Core.Data.Entities.MetricBoardTile ToTile() => new()
    {
        Id = Id,
        BoardId = BoardId,
        Name = Name ?? string.Empty,
        Instrument = Instrument ?? string.Empty,
        Kind = Kind,
        ChartQuery = ChartQuery,
        SloDefinitionId = SloDefinitionId,
        Position = Position,
        Application = Application,
        TagFilter = TagFilter,
        RatioTag = RatioTag,
        GoodValues = GoodValues,
        BadValues = BadValues,
        GaugeAggregate = GaugeAggregate,
        StatusRule = StatusRule,
        Comparison = Comparison,
        Threshold = Threshold,
        BaselineDays = BaselineDays,
        MaxDeviation = MaxDeviation,
        DeviationDirection = DeviationDirection,
    };
}

// No creator: a new board's creator is the authenticated dashboard user, taken from the request by the route.
internal sealed record MetricBoardUpsertRequest(
    int Id,
    string Name,
    string? Description = null,
    int Position = 0,
    string? Application = null)
{
    public Warp.Core.Data.Entities.MetricBoard ToBoard() => new()
    {
        Id = Id,
        Name = Name ?? string.Empty,
        Description = Description,
        Position = Position,
        Application = Application,
    };
}

internal sealed record MetricAnnotationUpsertRequest(
    int Id,
    string Note,
    MetricAnnotationTarget Target = MetricAnnotationTarget.Instrument,
    string? Instrument = null,
    string? TagFilter = null,
    int? SloDefinitionId = null,
    DateTime StartsAt = default,
    DateTime? EndsAt = null,
    bool AcknowledgedNoise = false)
{
    // No author: it is the authenticated dashboard user, taken from the request by the route (DashboardUser).
    public Warp.Core.Data.Entities.MetricAnnotation ToAnnotation() => new()
    {
        Id = Id,
        Note = Note ?? string.Empty,
        Target = Target,
        Instrument = Instrument,
        TagFilter = TagFilter,
        SloDefinitionId = SloDefinitionId,
        StartsAt = StartsAt,
        EndsAt = EndsAt,
        AcknowledgedNoise = AcknowledgedNoise,
    };
}

internal sealed record SloAckRequest(int Minutes);

internal sealed record UpsertConcurrencyLimitRequest(string Name, int Limit);

internal sealed record UpdateConcurrencyLimitRequest(int Limit);

internal sealed record UpsertRateLimitRequest(string Name, int Count, int WindowSeconds);

internal sealed record UpdateRateLimitRequest(int Count, int WindowSeconds);
