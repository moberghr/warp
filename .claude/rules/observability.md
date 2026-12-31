---
paths:
  - "src/core/Warp.Core/{Adapters,Webhooks,Endpoints,ClientObservability,ErrorGrouping,Metrics,Slo,Observability,Notifiers,Buffering}/**"
  - "src/core/Warp.Core/Application*.cs"
  - "src/core/Warp.Core/Services/*{Metric,Slo,ErrorGroup,Deploy,Application,Trace,Topology,QueueWait,Backlog,Dropped,JobStat,Adapter,Endpoint,Client,Annotation,Board,Counter,DashboardStats}*.cs"
  - "src/core/Warp.Core/Models/*{Metric,Slo,Error,Deploy,Application,Instance,Trace,Topology,Queue,Client,Annotation,Board}*.cs"
  - "src/core/Warp.Core/Data/Entities/*{Metric,Slo,Error,Application,Adapter,Endpoint,ClientEvent,Webhook,Statistic,Counter}*.cs"
  - "src/core/Warp.Worker/Services/*{Slo,Metric,ErrorGroup,Statistic,Backlog,Counter,ExpirationCleanup,Webhook}*.cs"
  - "src/core/Warp.Http/{Observability,ClientObservability}/**"
  - "src/core/{Warp.Adapters.Http,Warp.Adapters.Refit}/**"
  - "src/core/Warp.Dashboard/Endpoints/**"
  - "src/tests/Warp.Tests/{Adapters,Applications,ClientObservability,Endpoints,ErrorGrouping,Metrics,Notifiers,Observability,Slo,Topology,Trace,Webhooks}/**"
  - "src/ui/src/pages/{adapters,applications,client,counters,endpoints,issues,metrics,slo,topology,trace,webhooks,servers}/**"
  - "src/ui/src/demo/**"
  - "src/ui/src/lib/{metricUnit,metricPattern,deployMarkerPlugin,topologyModel,topologyLayout,traceLayout}*"
  - "website/docs/features/{adapters,webhooks,endpoint-observability,applications,observability-sinks,queue-metrics,client-observability,tracing,error-grouping,metrics-retention,slo-error-budget,custom-metrics,operational-notifications,topology}.md"
---

# Observability: shared rules (§8.22, §8.24, §8.32)

> Rules only. Why, history, measurements and full guard lists: `.claude/references/design-notes/<section>-*.md`. Read the note, where there is one, before you change a section's area.
> Per surface: adapters and endpoints (§2.15, §8.19, §8.21) `adapters-and-endpoints.md`; webhooks (§8.20) `webhooks.md`; browser events (§8.27) `client-observability.md`; queue metrics, tiers, SLOs, custom metrics (§8.26, §8.30, §8.31, §8.34) `metrics.md`; Issues (§8.29) `issues.md`; applications, trace, topology (§8.23, §8.28, §8.35) `applications-and-topology.md`; notifiers (§8.25) `project-specific.md`; outcome stats (§8.33) `job-lifecycle.md`. Each loads with its own files. When you change a surface from a shared file such as `WarpEndpoints.cs`, read its rule first.

## Shared shape (applies to every surface below)

- **Telemetry always emits; DB recording is opt-in.** Spans + meters fire unconditionally (null-listener, zero cost); rows are written only where the host opted in.
- **Entities are always in the schema** (§2.11, `WarpModelCustomizer`) and mirrored by Warp's own contexts (§2.14); builder methods gate runtime behaviour only. Entities live in `Warp.Core.Data.Entities` (§8.13). Migrations are additive.
- **Read services are registered by `AddWarp` itself** so dashboard-only / publisher-only processes resolve them. Query services read and the `AddWarp` background writers (flushers, metric sink, application heartbeat, dropped-record reporter, seeders) write on the Warp context (`IWarpContext`); server tasks write on the server context (§2.14).
- **Recording pipelines are lossy by design** (`DrainQueue`/`DrainService`, §2.19): a full channel drops the record and counts it (§8.32); user calls/requests are never blocked or failed.
- **Durable metrics go `Counter` → `CounterAggregator` → `Statistic`** (worker path: `WarpCounterBuffer`, §6.2) so counts/error-rate/latency survive raw-row cleanup. Never write `Statistic` from a hot path.
- **Counter-key namespaces are disjoint by first segment** (`adapter-app`, `endpoint-app`, `jobstat`/`jobstat-app`, `qwait`/`qwait-app`, `qbacklog`, `clientevent`/`clientevent-app`, `clientreject`, `errorgroup`/`errorgroup-app`, `warpsys`, `deadline`): add new slices under a NEW prefix, never change an existing key.
- **Cardinality guards on anything unbounded** collapse overflow to `{other}`, warn once, and never put a raw value in a report (§1.2). Client-sent values are never trusted bounded.
- **PII (§1.2):** captured bodies/headers are opt-in per tier (`None`/`OnFailure`/`Always`), truncated and passed through `CapturedHeaderRedaction` (one helper for adapters, endpoints and webhook responses): the options' `RedactedHeaders` names plus their `RedactedHeaderNameParts` (default `CapturedHeaderRedaction.DefaultNameParts`; webhook responses use the webhook options' parts), both user-owned; never log captured content at Info+.
- **Worker hot path untouched (§0.2/§6.1)** — at most an in-memory increment/meter at an existing finalization site, in BOTH worker modes (§8.33).
- **Dashboard nav flags** (`GET {prefix}/api/addons`) key on presence markers registered regardless of sink.

## Retention, sinks, dropped records

- **§8.22** **Log retention is age + count** for adapter call logs, webhook deliveries, endpoint call logs (and client events, app-instance logs): `*Retention` `TimeSpan` + `*RetentionCount` `int?` (null = off), whichever trims first, batched + `MaxSweepBatchesPerTick`-capped in `ExpirationCleanup`. Adapters also take a per-adapter `CallLogRetentionCount` persisted on `AdapterDefinition`. Webhook count-trim excludes `Pending`. Average latency is backed by a `dur` duration-sum counter so aggregates outlive the sweeps.
- **§8.24** **Observability sinks** — `RecordingSink { Database=1, Otel=2, Both=3 }`, default `Database`. Per surface (`AddAdapters(o => o.Sink)`, `AddEndpointObservability(o => o.Sink)`, `WarpConfiguration.JobMetricsSink`). `Otel` wires **no recorder, no flusher** (no rows, no per-app counters) and instead enriches the span Warp already emits, only when `Activity.IsAllDataRequested`. **No OTel-log recorder** — routing payloads through `ILogger` leaks to every log provider; do not reintroduce. Repeated `AddAdapters` calls merge into one options bag and the explicit `Sink` wins in either order (`RecordingSinkWiringTests`). `IAdapterCallRecorder` stays internal. Control-plane state (jobs, servers, sagas, webhooks, roster) always stays in the DB. Meter tags low-cardinality only; `group` stays off meters.
- **§8.32** **Dropped-record visibility** — every drop site calls `DroppedRecordCounters.Track(DropPipeline, n)` (one interlocked add) besides the OTel meter (except `DropPipeline.Issues`, which `ErrorGroupAggregator` writes as a `Counter` row in its own save); per-process `DroppedRecordReporter` (`BackgroundService`, not a locked task; no DB work when nothing dropped) folds to `warpsys:records-dropped:{pipeline}` and raises a throttled `RecordsDropped` notification post-commit. In-box it is the System counters page (`warpsys` family); the dashboard's "Dropped (24h)" tile was removed (#476), and `DashboardStatistics.{Adapter|Endpoint|Client|Bridge}RecordsDropped` (last 24h) stay on `/status` for API readers.
