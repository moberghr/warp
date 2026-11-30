# System topology (live system overview), phase 1

- **Date:** 2026-11-29
- **Status:** approved 2026-11-29
- **Scope classification:** new feature, additive. A read-only dashboard page and one read API. No existing read, write path or page changes behaviour; the job list gains optional filters.
- **Security impact:** low. The graph carries names only (route templates, message/job/handler type names, adapter and operation names, webhook event types, recurring job names, application names) and counts/durations. It never returns or logs `Job.Message`, and reads it in exactly one place: for `ExecuteWebhookDelivery` executor jobs only (selected by the executor's type-name prefix), whose payload is Warp's own `{ DeliveryId }` and holds no host data; it is parsed for the delivery id and then discarded (decision 21). Never call-log bodies/headers, `TagsJson`, group names, rate-limit/mutex keys, IPs or users (§1.2).
- **Schema impact:** none. No column, no index, no migration (phase 1 constraint). Reads only what Warp already persists.
- **Write path impact:** none. Nothing new is recorded; the worker hot path is untouched (§0.2).
- **Delivery:** on `feat/system-topology`, merged when done. Release note under `## 8.4.0 *unreleased*` in `website/docs/releases.md` (8.3.0 ships without topology); it stays in 8.4.0 when main is merged in.

## Problem

The trace page (§8.28, `TraceQueryService`) answers "what did *this* request do". Nobody can answer "what does the system do": which endpoints start which jobs, which messages fan out to which handlers, which jobs call which outside services, and where the errors and latency sit along those paths. Teams draw that diagram by hand and it rots. Warp already has every link on its rows (the trace page uses them per trace); this page aggregates the same links over a time window.

## Decisions

| # | Decision | Choice |
|---|---|---|
| 1 | Data source | Existing rows only: `Job`, `JobLog` (terminal `DurationMs`), `RecurringJobLog`, `EndpointCallLog`, `AdapterCallLog`, plus existing counters/`Statistic` for node totals and badges. Same joins as `TraceQueryService`, aggregated. |
| 2 | Node kinds | `endpoint` (method + route template), `recurring` (recurring job name), `message` (message type), `batch` (batch type, or `Batch` when untyped), `job` (job type for a direct job; handler type for a message-routed job), `adapter` (adapter + operation), `webhook` (event type; decision 21), plus one synthetic `external` entry per lane for root jobs with no attributable source. |
| 3 | Node identity | Short type name for display; the id is the stored name WITHOUT `Version`, `Culture` and `PublicKeyToken` (generic arguments included): `Job.Type`/`HandlerType` carry the assembly version, and a deploy mid-window would otherwise split every type into two nodes (and read as new in a compare). Two types with the same short name never merge. The job list behind a node or edge matches the version-free name in any assembly version (`JobListFilter.AnyVersion`, a LIKE pattern with `%` after each assembly name). A batch is named by its free-text name (not shortened); an unnamed batch is `batch:` and its edges filter on a parent batch with no name (`ParentKind` + `ParentUnnamed`). *(Second review, 2026-11-30.)* |
| 4 | Edge kinds and exactness | All job-to-job edges are **exact** (row links). Endpoint → job is exact but **sampled** on the endpoint side (decision 8). Job → adapter/webhook is **approximate** (decision 7). Every edge carries `exact: bool` and `estimated: bool`; the UI draws approximate edges dashed and prefixes estimated counts with `≈`. |
| 5 | Window | `range` presets `15m`, `1h`, `6h`, `24h` (default `1h`) or explicit `from`/`to`. Capped at the job retention the serving process is configured with (`JobExpirationTimeout`, default 1 day): `from` is clamped to `now − JobExpirationTimeout` and the response says it was clamped. Reason: completed jobs are deleted after the timeout but failed jobs are kept forever, so a window reaching past retention shows only failures and every error rate in it reads ~100%. |
| 6 | Row cap and truncation | At most **20,000** job rows per request (`MaxJobRows`, newest first, like `MaxSpansPerSource` on the trace page). When the cap bites, the graph covers `[coveredFrom, to]` instead of `[from, to]` and the response carries `truncated: true` + `coveredFrom`; the UI says "row cap reached: showing the last N min of the window". A newest-first prefix of the window is internally consistent (every edge and rate covers the same sub-window), unlike a random subset. The same cap applies to adapter rows (`MaxAdapterRows` 20,000) and endpoint rows (bounded by the job set, decision 8). Numbers to be confirmed by the measurement below; they are constants, not options, in phase 1. Outbound-call rows have their own cap (`MaxAdapterRows`, 20,000, newest first over the covered window); when it bites, `adapterRowsTruncated` is set and call counts are marked `lowerBound` rather than extrapolated. |
| 7 | Adapter call attribution | `AdapterCallLog` carries only the 32-hex trace id. A call is attributed to the job **in the same trace whose execution interval** (`terminal log timestamp − DurationMs`, terminal timestamp) **contains the call's start timestamp**; when several do, the one that started last (innermost). No job contains it ⇒ the trace's endpoint row if there is one (a call made by the request itself), else the trace root. Edges built this way are `exact: false`. **Why not "attach to the trace root":** it would draw every outbound call from the endpoint even when a job three hops down made it, which is the opposite of what the diagram is for; the overlap rule is what the trace waterfall already shows visually, so the two screens agree. Known error: two jobs of one trace running concurrently and overlapping the call; the innermost-start tie-break picks one. |
| 8 | Sampling on endpoint/adapter rows | `SampleRate` (adapter and endpoint options) drops **successful** rows only, failures are always kept, and the rate is per process, not stored on the row. Counters count every call but only hourly (adapter and endpoint counters have no fine tier, so a 5-minute alignment is not available; phase 2). So every endpoint and adapter number is the **window's rows**, successes scaled by the keep ratio `counter successes ÷ success rows`, both counted over the same WHOLE hours around the window: from the hour of its start to the end of the hour holding its end (rows past the window's end in that hour count for the ratio, not for the node). `estimated` when the ratio > 1.01. Counters never supply a node's count directly: hour-snapped counters made a window ending mid-hour borrow the next window's traffic and read as sampled. **Endpoint → job edges are not scaled** but marked `lowerBound` (the jobs are real rows; the ones whose request row was not kept enter from external). Failures are never sampled, so a counter/row gap in failures means rows were trimmed or dropped: `lowerBound`. No `successesNotRecorded` scaling (`FailuresOnly`, `SampleRate = 0`): failures only, said on the node. One grouped COUNT per table (adapters by `AdapterName IN`, endpoints by `Method IN` × `RouteTemplate IN` from the counters' route list) instead of a query per adapter/route; no MIN. *(Second review, 2026-11-30.)* |
| 9 | Retention/count caps on call logs | Covered by decision 8: a failure-row deficit against the counters means trimmed or dropped rows (`lowerBound`); trimmed successes are covered by the keep ratio. The earlier per-route `MIN(Timestamp)` check was dropped (a query per route). |
| 10 | Lanes | One horizontal lane per **application**. Endpoint nodes: `EndpointCallLog.Application` (owner). Adapter nodes: `AdapterCallLog.Application` (caller). Job/handler nodes: the **executing** application, from the window's `jobstat-app` execution history (exact, survives job cleanup); when several apps execute a type, the node sits in the lane with the most executions and lists the others. Message/batch nodes: `Job.Application` (publisher). Recurring nodes: the lane that executes their job type (`RecurringJobScheduler` leaves `Job.Application` null). Anything unattributable (feature off: `ApplicationName` null) goes to one lane, which is then the only lane and has no header. *(Batch 3.)* The `external` entry is split per lane (`external:{app}`, by the lane of the job it starts; `external` when no application is known). `applications` lists every lane plus every secondary executor, for the picker. |
| 11 | Left to right | Column ranks within a lane: entry points (endpoint, recurring, external) → messages/batches/jobs (ranked by dagre from the edges) → outside world (adapter, webhook) in the last column. |
| 12 | Encoding | Edge thickness = log-scaled throughput (1–8 px, relative to the busiest edge in view). Edge colour = error rate: neutral < 1 %, amber 1–5 %, red ≥ 5 % (same thresholds as the endpoint list). Node shows count, error rate, p95. |
| 13 | `application` filter | Shows that application's lane plus every node one hop away from it (cross-app edges stay visible, other lanes collapse to just those neighbours). Not a row filter on `Job.Application` (that is the publisher, §8.23). *(Batch 3.)* Applied per request to the cached graph; the comparison is cut the same way. |
| 14 | Layout | **No new npm dependency.** `@dagrejs/dagre` and `@xyflow/react` are already dependencies (the trace page lays out its graph with them, `src/lib/traceLayout.ts`). Each lane is laid out with dagre (`rankdir: LR`) with entry and outside-world nodes pinned to the first/last rank; lanes are stacked vertically with a header band; cross-lane edges are plain React Flow edges. elkjs would give true swimlanes but is ~1.4 MB and the hand-rolled stacking is ~100 lines with a pure, testable layout-input function. |
| 15 | Caching | Server-side, per process, keyed `(application, from, to, compare)` with relative ranges rounded down to 30 s, TTL 30 s, at most 32 entries (LRU). A plain singleton, not `IMemoryCache` (must work in an `AddWarp`-only process with no extra registration). Concurrent identical requests share one in-flight computation. *(Batch 3.)* The cache holds the whole enriched graph (lanes, badges) per `(from, to)`; the application cut, the node cap and the comparison are applied per request, so every view of a window shares one read, and the previous window is cached under its own key. |
| 16 | Compare | Optional `compare=previous` only (the window of equal length immediately before). Allowed **only** when the whole compared window is inside job retention; otherwise 400 with the reason (with the 1-day default, available for windows ≤ 12 h). Compare returns per-node and per-edge deltas; new and vanished edges are flagged. Deploy comparison is phase 2 (resolved question 3). *(Batch 3.)* Also refused when the current window was itself clamped to retention. Previous-window values are returned per node id and per `"{source}->{target}:{kind}"` edge key (edges are keyed by kind too: published and continuation links between two types are two edges) (`count`, `errorRate`, `p95Ms`); folded nodes have no comparison. |
| 17 | Node badges (cheap only) | SLO state (one read of `SloDefinition` + `SloEvaluation`, mapped where the objective's dimension names the node: endpoint route, job type/handler, adapter); open circuit breaker (`CircuitBreakerState` with `OpenUntil > now`, mapped by group key where it names a job type); unresolved error groups (`ErrorGroup` by `Culprit`, which is already handler / method+route / adapter.operation, index `(Source, Status, LastSeenAt)`); backlog on job nodes from the existing `qbacklog:` statistics of the node's queue(s). A badge is shown only where the mapping is exact; no fuzzy matching. *(Batch 3, exact rules.)* **SLO:** enabled objectives with an evaluation; `SuccessRate`/`ExecutionLatency`/`DeadlineAttainment` on job-type and message nodes whose sanitized type equals the objective's `Dimension` (the jobstat id); `QueueWaitLatency`/`BacklogDepth` on job nodes that ran on that queue; an application-scoped objective only on its own lane; the worst state wins (Breaching > Warning > Acknowledged > NoData > Healthy). **Circuit breaker:** a non-closed `CircuitBreakerState` whose `GroupKey` equals the node's short type name, which is the breaker's default group (handler class for routed jobs, request type otherwise); custom `[CircuitBreaker(Group=…)]` groups are not mapped. **Issues:** unresolved `ErrorGroup`s: jobs by culprit = type without assembly, on job-type nodes only (a routed handler's errors carry the message type, so they cannot be told apart per handler); endpoints by `METHOD route` (case-insensitive, 5xx and 4xx groups); adapters by `adapter.operation`. **Backlog:** the last `qbacklog:{queue}:depth` of the node's queues, summed (queue-global, shared with other types on the queue). |
| 18 | Clicks | Node → existing page: endpoint detail, adapter detail (operation pre-selected), webhooks page (event type filter), recurring job detail, job list by type, messages list by type. Edge → job list filtered to the pair (decision 19) for job-to-job, message → handler and recurring → job; endpoint → job opens the job list by type for the window; job → adapter opens the adapter page for the operation. |
| 19 | Job list pair filter | `GET jobs/by-type` gains optional `from`, `to` (on `CreateTime`), `handler` (exact `HandlerType`), `spawnedByType` (parent's `Type`, via `SpawnedByJobId` → parent PK) and `parentType` (via `ParentJobId` → parent PK, for message/batch children). Additive; existing calls unchanged. The `type` + `CreateTime` filter keeps it on an indexed range; the parent join is a PK lookup. *(Batch 3.)* Also `spawnedByHandler`/`parentHandler` (a publisher or parent that is a routed handler is named by its handler), via a new default interface member `IJobQueryService.GetJobsByType(BaseListRequest, JobListFilter)` (throws `NotSupportedException` for a host's own implementation, the webhook-command pattern). Job nodes carry `identifiedBy` (`type`/`handler`) and `queues` so the page can build the filter. |
| 20 | Registration | `ITopologyQueryService` + `TopologyQueryService<TContext>` in `Warp.Core/Services`, registered by `AddWarp` next to `ITraceQueryService` (works in a dashboard/publisher-only process). Dashboard endpoint `GET {prefix}/api/topology`. |
| 21 | Webhooks (collapsed) | The `ExecuteWebhookDelivery` executor job is **not** a node. A webhook node per `WebhookDelivery.EventType`; the edge is sender → webhook. Derivation is exact: an executor job's payload is Warp's own `ExecuteWebhookDelivery { DeliveryId }` (no host data; parsed in memory, never returned), the delivery row by PK gives `EventType`, `Status`, `AttemptCount`; the sender is the first executor's `SpawnedByJobId` parent (a send outside a job ⇒ the sender is the trace's endpoint, else `external`). The executor's queue wait, attempts (executor jobs per delivery in the window) and retries, and the backlog of the delivery queue go on the webhook node and its edge; delivery outcome counts (delivered / exhausted / parked / pending) come from `WebhookDelivery` rows on `(EventType, CreatedAt)`. `warp-webhooks` adapter rows are skipped by the adapter scan (they are the same attempts). |

## Edge derivations

All reads are `AsNoTracking`, `Select` projections (§5.3, §6.4), two-step fetches with no `Set<>()` inside a projection (§5.2). Every id list is sent as **one** parameter (`EF.Parameter(ids).Contains(...)`: `OPENJSON` on SQL Server, `= ANY(array)` on PostgreSQL) in chunks of 5,000. EF's default (one parameter per id) cost SQL Server ~85 ms of compilation per 2,000-id list and doubled the request time (measured below).

**Step 1: jobs in the window.** `Job` where `CreateTime` in `[from, to)`, on the existing `(Kind, CurrentState, CreateTime)` index (not partial), newest first, `Take(MaxJobRows + 1)`, **one query per (kind, state)** (3 × 7 = 21 short queries): each is an ordered index range that stops at the cap, where one query over all states would have to sort the whole window. Any row in the window's newest N is in its own (kind, state) newest N, so merging and re-cutting to N is exact. Projection: `Id, Kind, Type, HandlerType, CurrentState, ParentJobId, SpawnedByJobId, TraceId, CreateTime, ScheduleTime, Application`.

**Step 2: parents outside the set.** Distinct `SpawnedByJobId` ∪ `ParentJobId` not already loaded → `Job` by primary key, projection `Id, Kind, Type, HandlerType`. (Parents created just before `from` still get their edge.) No `SpawnedByJobId` index is needed: the lookup goes child → parent by PK, never parent → children.

**Step 3: execution times.** Terminal `JobLog` rows (`DurationMs != null`) for the loaded job ids, on `(JobId, EventType, Timestamp)`; latest per job wins (same rule as the trace page). Gives each job's duration, execution interval and queue wait ≈ `max(0, start − ScheduleTime)` (`ScheduleTime` is reset on requeue, so this is the last attempt's wait, consistent with `qwait`).

| Edge | Derivation | Exact |
|---|---|---|
| job → job it published | child `SpawnedByJobId` → parent node | yes |
| job → message it published | message row `SpawnedByJobId` → parent node | yes |
| message → routed handler job | child `ParentJobId` with parent `Kind = Message`; child node = `HandlerType` | yes |
| job → batch, batch → its jobs | batch `SpawnedByJobId`; child `ParentJobId` with parent `Kind = Batch` | yes |
| recurring → job | root jobs (`SpawnedByJobId` and `ParentJobId` null) → `RecurringJobLog` by `JobId` (indexed), → `RecurringJob.Name` | yes |
| endpoint → root job | remaining root jobs with a `TraceId` → `EndpointCallLog` by `TraceId` (indexed), `Method + RouteTemplate`; the LATEST request of the trace that had started before the job (a cross-service trace's first request is the upstream caller), else the first | yes, endpoint side sampled (decision 8) |
| external → root job | root jobs with no recurring log and no endpoint row (publisher outside a request, unsampled request, or log aged out) | n/a |
| job/endpoint → sender → webhook | executor job payload → `WebhookDelivery` by PK; sender = executor's `SpawnedByJobId` parent (decision 21) | yes |
| job/endpoint → adapter | `AdapterCallLog` in the window via `(AdapterName, Timestamp)` per known `AdapterDefinition` name except `warp-webhooks`, `Take(MaxAdapterRows + 1)`; matched to loaded jobs by `TraceId` (`"N"` form) + interval overlap (decision 7) | **no** (approximate) |

Calls with no trace id, or whose trace has no loaded job and no endpoint row, are counted on the adapter node only (they are inbound to it from `external`).

**Edge statistics.** `count` (scaled where decision 8 applies), `errors` (target job ended `Failed`; adapter/endpoint `Outcome != Success`), `errorRate`, `p50`/`p95` of the **target's** duration, `queueWaitP50`/`P95` for edges into a job (from step 3; absent where the log aged out). Percentiles are computed in memory from the loaded rows (exact over the rows, not bucketed). Jobs still running count toward `count` and `inFlight`, not toward rates or percentiles. `finished` is the rate's denominator (completed + failed jobs, calls, settled deliveries; deleted jobs are not executions), so merged nodes and edges (folded `{other}`, per-lane external) compute their rate the same way.

**Node statistics.** Job/message/batch/recurring nodes: from the same rows (so node and edge numbers agree, and share the truncation). Endpoint and adapter nodes: from the counters (decision 8).

## Limits surfaced in the UI

A banner row under the controls lists whichever apply:

- **Window clamped to job retention** ("completed jobs are kept for 1 day").
- **Row cap reached** with `coveredFrom`.
- **Sampled sources**: endpoint/adapter nodes whose keep ratio > 1.01 ("≈ counts scaled from a 10 % sample").
- **Trimmed call logs**: `≥` counts where retention count caps trimmed rows inside the window.
- **Approximate edges**: the dashed-edge legend entry, always shown when any exist.
- **Job logs aged out**: jobs whose terminal `JobLog` is gone (no duration) are counted but excluded from percentiles; a node shows "duration n/a" if it has none.
- **Recording off**: `AddAdapters()` not called / `Sink = Otel` ⇒ no adapter rows, no outside-world column; endpoint observability off ⇒ root jobs land on `external`. Said once, not per node.

## API

`GET {prefix}/api/topology?range=1h&application=shop-api&compare=previous`
(`from`/`to` ISO-8601 UTC instead of `range`; `compare` optional.)

```jsonc
{
  "from": "...", "to": "...", "coveredFrom": "...",      // coveredFrom == from unless truncated
  "retentionClamped": false, "truncated": false,
  "applications": ["shop-api", "shop-worker"],
  "nodes": [{
    "id": "job:Shop.SendInvoice, Shop", "kind": "job", "name": "SendInvoice", "application": "shop-worker",
    "otherApplications": [], "count": 1204, "errors": 12, "errorRate": 0.0099,
    "p50Ms": 41, "p95Ms": 230, "inFlight": 3, "statsSource": "rows",   // or "counters" (hour-snapped)
    "sampled": false, "lowerBound": false,
    "badges": { "slo": "Healthy", "circuitOpen": false, "openIssues": 2, "backlog": 14 },
    "link": { "page": "jobsByType", "type": "Shop.SendInvoice, Shop" }
  }],
  "edges": [{
    "source": "endpoint:POST api/orders", "target": "message:Shop.OrderPlaced, Shop", "kind": "endpointToJob",
    "count": 980, "errors": 0, "errorRate": 0, "p50Ms": 12, "p95Ms": 40, "queueWaitP50Ms": 8, "queueWaitP95Ms": 31,
    "exact": true, "estimated": true, "lowerBound": false
  }],
  "compare": null,  // or { "from", "to", "truncated", "nodes": {id: {count, errorRate, p95Ms}}, "edges": {"src->dst:kind": {...}} }
  // batch 2/3 additions: adapterRowsTruncated, application, applications, foldedNodes; on nodes identifiedBy,
  // queues, otherApplications, estimated, lowerBound, successesNotRecorded, attempts, statuses; on edges attempts
}
```

Errors: `from >= to` or unknown `range` → 400; `compare` partly outside retention → 400 with the reason. An empty window returns empty `nodes`/`edges` (200), not 404. Node cap: 200 nodes; beyond it the lowest-traffic job nodes of a lane fold into one `{other}` node per lane and the response says how many were folded.

## Caching and cost

- 30 s server-side cache (decision 15); the page refetches every 30 s while visible and pauses when hidden.
- Worst case per request: 3 index range scans on `Job` (≤ 20,001 rows), PK lookups for parents (chunked), ≤ 10 chunked `JobLog` lookups, ≤ 10 chunked `RecurringJobLog`/`EndpointCallLog` lookups, one `(AdapterName, Timestamp)` range per adapter, one `MIN(Timestamp)` per adapter/route, counter reads for the window, badge reads (4 small queries).
- **Measurement (2026-11-29, batch 1).** `TopologyMeasurementTestsBase` (explicit, never in CI: `dotnet test ... -- --filter-class "*TopologyMeasurement*" --explicit only`) seeds one day of jobs with set-based SQL in the Testcontainers databases (`postgres:latest`, `mssql/server:2022-latest`, OrbStack on an Apple-silicon laptop, `net10.0`): 10 % messages with 3 routed handlers each, 30 % published by a handler, the rest roots; 5 % failed, 5 % enqueued; a terminal `JobLog` per finished job (so ~1.9 M rows in total at 1 M jobs). Each range runs twice with an empty cache; run 1 is the first read after seeding, run 2 has the database buffers warm. Ranges are min–max over two full runs. Jobs loaded is always ≤ 20,000 (the cap); at 100k/24h and every 1M case the cap bites and the graph covers the newest 288 min (100k) or 29 min (1M) of the window.

| Jobs | Provider | Range | Run 1 ms | Run 2 ms | Jobs loaded | Truncated (covered) | Allocated |
|---|---|---|---|---|---|---|---|
| 100k | PostgreSQL | 1h | 290 | 50 | 4,166 | no | 13 MB |
| 100k | PostgreSQL | 24h | 665 | 471 | 20,000 | yes (288 min) | 46 MB |
| 1M | PostgreSQL | 1h | 541 | 271 | 20,000 | yes (29 min) | 37 MB |
| 1M | PostgreSQL | 24h | 453 | 345 | 20,000 | yes (29 min) | 63 MB |
| 100k | SQL Server | 1h | 567 | 134 | 4,167 | no | 14 MB |
| 100k | SQL Server | 24h | 559 | 684 | 20,000 | yes (288 min) | 62 MB |
| 1M | SQL Server | 1h | 753–1,447 | 431–555 | 20,000 | yes (29 min) | 53–59 MB |
| 1M | SQL Server | 24h | 700–910 | 666–942 | 20,000 | yes (29 min) | 94 MB |

  **Batch 2 re-measurement** (same seed plus one outbound call per finished root job: 30k calls at 100k, 300k at 1M, and the batch-2 reads: webhook runs/statuses, call rows, endpoint/adapter counters and sampling checks). Jobs loaded / calls loaded: 4.2k / 1.25k (100k, 1h), otherwise 20k / 6k.

| Jobs | Provider | Range | Run 1 ms | Run 2 ms | Allocated |
|---|---|---|---|---|---|
| 100k | PostgreSQL | 1h / 24h | 348 / 287 | 66 / 256 | 14 / 57 MB |
| 1M | PostgreSQL | 1h / 24h | 385–397 / 326–409 | 237–297 / 307–512 | 50 / 76–79 MB |
| 100k | SQL Server | 1h / 24h | 577–718 / 504–523 | 107–119 / 448–494 | 15 / 72 MB |
| 1M | SQL Server | 1h / 24h | 613–696 / 667–669 | 413–419 / 654–1,103 | 63 / 104 MB |

  **Final measurement (2026-11-30, after the second review's fixes and the merge of main; quiet machine, load average 2–3, two runs).** Same seed as the batch 2 re-measurement. This replaces the batch 3 numbers, which were taken under load. Range = min–max over the two runs.

| Jobs | Provider | Range | Run 1 ms | Run 2 ms | Allocated |
|---|---|---|---|---|---|
| 100k | PostgreSQL | 1h / 24h | 375–384 / 233–240 | 71 / 215–222 | 15 / 51 MB |
| 1M | PostgreSQL | 1h / 24h | 326–351 / 306–308 | 218–231 / 236–265 | 48–49 / 57 MB |
| 100k | SQL Server | 1h / 24h | 639–648 / 428–453 | 122–124 / 407–435 | 16 / 64–65 MB |
| 1M | SQL Server | 1h / 24h | 668–751 / 487–509 | 432–458 / 512–561 | 62 / 77 MB |

  All well under the 1.5 s budget, and within a few percent of the run before the second review (the grouped sampling counts replaced per-route queries; this seed has one adapter and no routes, so the difference does not show here). Allocation at 1M/24h fell from ~80 to 57 MB (PostgreSQL) and ~105 to 77 MB (SQL Server) with the early floor on the job-row queries.

  Before the single-parameter lists, SQL Server took 1,331–2,766 ms (1M) and 1,437–2,078 ms (100k, 24h); a per-step timing showed ~60 % of it in the terminal-`JobLog` lookup (10 × 2,000-parameter `IN` lists), the rest in the `RecurringJobLog` lookup. PostgreSQL was somewhat faster with per-id parameters (100k/24h: 202–237 ms instead of 471–665 ms; 1M/24h: 267–295 ms instead of 345–453 ms; the 1h cases about the same). One code path for both providers is kept (Core does not branch on the provider, §1.6), since PostgreSQL stays well under budget either way. Every case is under the 1.5 s budget, so `MaxJobRows` stays at 20,000 and no index is added. The cost is bounded by the cap, not by table size: 1M is no slower than 100k once both are capped. With 30 s caching, a page refreshing every 30 s costs one such read per process every 30 s.

## UI

- **Route** `/topology`, nav entry "Topology" in the observe group next to Trace/Endpoints/Adapters.
- **Controls:** range picker (presets, capped at retention: presets past it are disabled with a tooltip), application select, "compare to previous window" toggle (disabled with the reason when it would leave retention), "hide edges below N/min" slider, refresh indicator.
- **Canvas:** React Flow, read-only (no dragging persisted), fit-to-view, minimap. Lanes as labelled horizontal bands. Node card: icon per kind, short name, count, error rate, p95, badges. Edge: thickness/colour per decision 12, dashed when approximate, label on hover (count, error rate, p50/p95, queue wait, `≈`/`≥` markers).
- **Side panel** on select: full name, stats, the limits that apply to that node/edge, and the links of decision 18.
- **Compare mode:** edges and nodes tinted by delta (error-rate up = red outline), new edges marked "new", vanished ones drawn faint.
- **Empty state:** "No traffic in this window" plus what is not recorded (decision "Recording off").
- **Demo:** the demo data adapter (`src/ui/src/demo`) serves a fixed topology for the shop demo (two apps, an endpoint → message → three handlers → adapters + a webhook, a recurring job, one approximate and one estimated edge, one sampled node).

## Tests

- **Both providers (`[GenerateDatabaseTests]`)**, one test per edge kind: job → job, job → message, message → handler, batch, recurring → job, endpoint → root job, external root, job → adapter by overlap (incl. the innermost tie-break and the endpoint fallback); node stats and percentiles from terminal logs; queue wait; row-cap truncation (`MaxJobRows` lowered via an internal constructor parameter so the test seeds a handful of rows, not 20k) with `coveredFrom`; retention clamp; sampled endpoint/adapter scaling from counters; trimmed call log ⇒ `lowerBound`; empty window; application lanes from `jobstat-app` and the one-hop filter; compare rejected outside retention; the job list pair filters; cache hit within 30 s (fake `TimeProvider`).
- **NoDb:** pure graph builder (rows → nodes/edges) for attribution, scaling and folding; range/compare validation; cache key rounding.
- **vitest:** layout input (lane assignment, rank pinning, lane stacking), thickness and colour mapping, approximate/estimated/lower-bound rendering, limits banner, demo fixture shape.
- `WarpContextSelectionTests` gains `ITopologyQueryService`.

## Docs

- `website/docs/features/topology.md`: what the graph shows, how each edge is derived, the limits and what to configure (`ApplicationName`, `AddAdapters`, endpoint observability, `SampleRate`, `JobExpirationTimeout`).
- Screenshot via the existing Playwright screenshots script (`npm run screenshots`, `src/ui/e2e/screenshots.spec.ts`) against the demo adapter.
- §8.35 in `.claude/rules/observability.md` (topology is an aggregate read of existing rows: no span table, no write path, no index in phase 1).
- Release note as described under Delivery.

## Batches

1. **Service + API:** `TopologyQueryService` steps 1–3, job-to-job/message/batch/recurring/endpoint edges, retention clamp, truncation, cache; tests on both providers. Measurement table filled in.
2. **Adapters and sampling:** adapter attribution, counter-backed endpoint/adapter nodes, sampling scale, lower bounds; tests.
3. **Lanes, badges, compare, job-list filters;** tests.
4. **UI:** page, layout, side panel, limits banner, demo data, vitest.
5. **Docs, screenshot, rules entry,** then a full review round.

## Phase 2 outline (not in this work)

Record edges at write time into the metrics pipeline so the graph is exact, cheap and retention-independent:

- At existing finalization/flush sites only (§0.2/§6.1: an in-memory staged increment, no row and no query on the worker path), increment `topo:{sourceKind}:{sourceId}→{targetKind}:{targetId}:{outcome}` counters with tiered history (§8.30) and a duration `pcth`. The parent's identity must travel with the child (a `SpawnedByType` stamped at publish), which is a schema change, hence phase 2.
- Adapter calls attributed exactly via the ambient job context at call time (the adapter scope can read the executing job's type), removing the overlap heuristic.
- The graph then reads counters only: any window within statistics retention (7 d hourly / longer daily), compare across deploys freely, no row cap.
- Compare to the previous deploy (`ApplicationDeploy`): needs counter-backed edges, since a deploy window usually falls outside job retention.
- Optional: an index on `SpawnedByJobId` for the "children of this job" drill-down if the job detail page needs it.

## Second review (2026-11-30)

An independent review after the merge of main found ten issues; all were real and are fixed (decisions 3 and 8 above):
compare windows ending mid-hour inflated the keep ratio and borrowed the next window's endpoint counters; endpoint nodes
for routes that start nothing had no lane and could not be folded (they now take the application from their rows and fold
first, one `endpoint:{other}:{app}` per lane); node ids carried the assembly version; an executor job whose delivery was
gone was drawn as a job; an adapter name with dots opened the wrong adapter page (nodes carry `adapter`); unnamed batch
edges filtered on a placeholder name; concurrent cache misses each ran the read (now one `Lazy` per key through
`AddOrUpdate`); per-route/per-adapter queries became grouped counts; folded nodes read "new" in a compare (the previous
window is folded with the same plan); and style (§3.1, §3.5, §3.7).

## Resolved questions (2026-11-29)

1. **Job node lane:** the executing application (`jobstat-app`), decision 10.
2. **Webhooks:** the executor job is collapsed; sender → webhook node, with queue wait, attempts/retries and backlog on the webhook node and edge (decision 21).
3. **`compare=deploy`:** dropped from phase 1; previous-window compare only. Deploy comparison moved to the phase-2 outline.
4. **Row cap:** a constant, 20,000 job rows.
5. **Browser (`ClientEventLog`) entry points:** out of phase 1.
