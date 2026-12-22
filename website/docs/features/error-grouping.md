---
sidebar_position: 19
---

import Screenshot from '@site/src/components/Screenshot';

# Error grouping / Issues

Warp already persists every error signal it produces — a failed job's exception in `JobLog`, a 5xx in `EndpointCallLog`, a failed outbound call in `AdapterCallLog`, a browser error in `ClientEventLog`. Individually they're a firehose of rows. **Error grouping** folds that firehose into **issues**: one durable row per *real problem*, not per occurrence, with a count, first/last-seen, a trend, a sample, and an `Unresolved / Resolved / Ignored` lifecycle. It's Sentry-lite for everything Warp can already see, built on the same lossy-fold → durable-`Counter` pipeline as the rest of the observability stack — so the trends **survive raw-row cleanup**.

It's an **always-on Core feature** — no addon to enable, like [queue metrics](./queue-metrics.md). Set `ErrorGroupingInterval = null` to turn it off.

<Screenshot light="/img/screenshots/31-issues.png" dark="/img/screenshots/31-issues-dark.png" alt="Issues page grouping errors across jobs, endpoints, adapters and client by fingerprint" />

## What it groups

Five sources feed one issue list. Each contributes an occurrence when it sees a real error signal:

| Source | Counts as an occurrence | Grouped by | Sample / trace |
|---|---|---|---|
| **Job** | **every** caught exception — retry attempts *and* the terminal failure, so flaky handlers stay visible | exception type + **top in-app stack frame** | `Job.TraceId` |
| **Endpoint** | `Failed` (5xx / unhandled) **and** any **4xx** | 5xx: type + route · 4xx: **status + route** | `TraceId` |
| **Adapter** | `Failed` only (Throttled / CircuitOpen are expected backpressure, excluded) | exception type + `adapter.operation` | `TraceId` |
| **Client** | browser `Error` events only | type + **top stack frame** | `TraceId` |
| **Bridge** | a message a [bridge listener](./bridges.md) could not map (unknown type, a body that won't parse, a mapper or staging that threw); it stays at the broker for its redrive | a mapper or staging that threw: its exception type + top in-app frame; otherwise the queue + error type (an unknown type name is not part of the identity: the title reads `unknown type <str>`, and the name is in each sample); never the body | the message's `traceparent` |

**Endpoint 4xx** become `status + route` groups (no exception). They're **default-filtered** in the UI (the list shows real errors first; toggle to include them) and **kept off the reliability SLI** — [endpoint observability](./endpoint-observability.md) stays 5xx-only, because "is a member of an issue" is not the same as "counts against the error rate". A `404 /orders/{id}` group is a diagnostic, not an outage.

The endpoint source covers **every observed endpoint** — Warp HTTP endpoints, and your own MVC controllers and minimal APIs once you opt them in with `WithWarpObservability()` or `[WarpObserved]` (see [Observing your own endpoints](./endpoint-observability.md#observing-your-own-endpoints)). An unhandled exception in an opted-in controller action groups exactly like one in a Warp handler: exception type + `METHOD /route/template`. Endpoints you did not opt in produce no issues. Like every endpoint issue, they need the `Database` or `Both` sink — an `Otel`-only sink writes no rows and therefore no issues.

Because the five sources share one list, an issue's **source badge** is part of its identity: a browser `TypeError` and a server-side exception are never the same issue, and you can slice the list by source.

## How it works

The obvious way to build this — scan the log tables for errors — would need new indexes on the hottest tables in the system, write-amplifying every `JobLog` and `*CallLog` insert. Warp doesn't do that. Instead it uses an **inbox-drain** write path that adds **zero cost to the worker hot path**:

- **Each source appends one `ErrorOccurrence` inbox row** — a transient, write-optimized, self-clearing row (the same pattern as `Counter`). A **job** appends its row inside the finalization `SaveChanges` it was already doing — no fingerprint computed on the worker, no extra round-trip. The **endpoint** middleware appends for 4xx and 5xx (so a 4xx group exists even under `RecordCalls=FailuresOnly`, since the middleware sees every request while the call-log flusher may not). **Adapters and client** append in their existing flushers.
- **A server task drains it.** `ErrorGroupAggregator` runs off the hot path (like `CounterAggregator`), **drains-and-deletes** the inbox each tick (exactly-once by construction — no cursor to get wrong), computes the fingerprint, and **upserts** the `ErrorGroup` (bump `Count`, `LastSeenAt`, latest sample) while folding an hourly trend `Counter`. Because the trend lives in `Counter → Statistic`, the sparkline and totals **outlive** the raw rows once retention sweeps them.

### The fingerprint

An issue's identity is `hash(source + exception-type + locus)`. The **message is normalized out of the identity** — digits, GUIDs, hex, and quoted literals are replaced with placeholders (`<num>`, `<guid>`, `<hex>`, `<str>`) — so `Order 4021 not found` and `Order 5535 not found` are the *same* issue, and the normalized message becomes the issue's **Title** (which is also why the Title is PII-safe).

Grouping is **fine-grained**: for stack-bearing sources (jobs, client) the *locus* is the **top in-app stack frame** — the first frame that isn't framework code (`Warp.*` / `System.*` / `Microsoft.*` / `Npgsql.*` by default, editable via `InAppNamespaceDenylist`). Two different bugs in the same handler are two issues, not one. Stackless sources (endpoint, adapter) use the route/operation as the locus; 4xx uses `status + route`.

## Lifecycle

Sentry-lite, deliberately minimal:

- **New** — an issue first seen within a recent window gets a **"new" badge** in the UI. That's it: no alert. A fresh deploy mints many never-before-seen error types, and paging on each one is noise.
- **Resolve / Ignore** — `IErrorGroupCommandService.SetStatus(fingerprint, status)` flips the status under a mutex with a structured audit log. An **Ignored** issue still counts occurrences but stays hidden from the default view.
- **Regression** — a **Resolved** issue re-opens (→ Unresolved, "regressed" badge) **only** when a *new* occurrence arrives with a timestamp later than when you resolved it — so a backlog of pre-resolution occurrences can't falsely re-open it. That regression fires a `WarpEventType.IssueRegressed` [operational event](./operational-notifications.md), dispatched post-commit through the notifier seam (opt-in; inert if you've registered no notifier). **Ignored** issues never auto-re-open.

## Diagnosing an issue

The detail page is built to answer "what is this, is it new, and where do I look" at a glance:

- **The real exception, not the wrapper.** Handlers run through a reflection-invoking mediator, so the raw exception is a `TargetInvocationException`. The fingerprint **unwraps** `TargetInvocationException`/`AggregateException` to the true inner cause, so the title reads `TimeoutException: payment gateway timed out`, not the plumbing — and the culprit is the **short** type name (`ChargeOrderHandler`), not an assembly-qualified string.
- **First-seen / last-seen version + environment.** Occurrences are stamped with the executor's `ApplicationVersion` / `ApplicationEnvironment`, and a browser error with the frontend's own release (`data-release`), not the version of the server that received it; the group records the version it was **first** seen in and the **latest** version still producing it — the fastest way to tie an issue to a deploy.
- **First seen per release.** When each release first produced the issue, with its application. At most 50 releases are kept per issue, the earliest ones, because a browser sends its own release.
- **A recent-occurrences timeline.** The group keeps a rolling set of its last ~10 occurrences (message + version + trace id, and for a job issue the job id), so instead of one sample you get a walkable list — each with a **trace →** link into the [unified trace view](./tracing.md).
- **Jump to the failing work.** On a job issue, each recent occurrence has a **job →** link to the job whose attempt threw, beside its trace link. Only the occurrences in that timeline are linked: the last 10 at most (fewer when their messages are long), not every job the issue has ever counted, and a job deleted since then is no longer found. A retried job can appear more than once, since every failed attempt is an occurrence. Occurrences recorded before 10.1, or by a server older than 10.1 during a rolling upgrade, carry no job id and show no job link. The button **View jobs of this type** opens the list of the culprit's job type: every job of that type in any state and from any assembly version, newest first, not only the ones that failed with this error. The overflow issue (`{other}`) covers many types and has no such button. Every occurrence links to its trace, where the request → endpoint → jobs → outbound calls each open to their own detail.

## Navigation

- **Issue → trace → everywhere.** The issue detail stores the `SampleTraceId` of its most recent occurrence, so one click jumps into the [unified trace view](./tracing.md) — where the browser request, the endpoint call, the jobs, and the outbound calls of that trace each link to their own detail page. So an issue reaches all of its related surfaces through the trace.
- **Reverse (a source detail page → its issue)** — showing a "Part of issue" chip on a job/endpoint/adapter/client detail — is a planned follow-up. Because the fingerprint is a pure function of the row a detail page already loads, it can be recomputed on-read with no stored column and no hot-path cost; it is not part of the 3.9 slice.

## Config

All on `WarpConfiguration`:

| Setting | Default | Meaning |
|---|---|---|
| `ErrorGroupingInterval` | `60s` | Aggregator cadence. **`null` disables the feature.** |
| `ErrorGroupRetention` | `30d` | Age cap (by `LastSeenAt`) for `ErrorGroup` rows. |
| `ErrorGroupRetentionCount` | `null` | Row-count cap (keep newest N), off by default. |
| `MaxDistinctErrorGroups` | `2000` | Per-source cap; overflow collapses into a per-source `{other}` group. |
| `MaxNewClientIssuesPerMinute` | `10` | How many new browser (client) issues can open per minute, for all applications together, per server running the grouping. `0` = no limit. |
| `CaptureErrorSamples` | `true` | Store a raw (truncated) sample alongside the normalized Title. |
| `InAppNamespaceDenylist` | framework list | Namespaces skipped when picking the top in-app frame. Set the same list in every process: the one that receives a browser error and the server that groups it each work out its issue. |

Retention is enforced by `ExpirationCleanup` on **both** age and count (whichever trims first), plus a defensive orphan-occurrence sweep. The trend `Statistic`s outlive the groups.

The limits matter most for the **client** source, which is fed from a public ingest endpoint: a browser names its own errors and its own application, so neither is trusted to be bounded.

- **Issues.** Browser issues share one `MaxDistinctErrorGroups` cap, like every other source. Past it, new errors go to `{other}`.
- **New issues per minute.** At most `MaxNewClientIssuesPerMinute` new browser issues open in a minute, for all applications together. The rest of that minute's new errors go to `{other}` without taking a place, and the next occurrence after the minute opens its issue. A burst of new error names therefore fills the places slowly, not at once.

Neither limit is per application: the application name is whatever the page sends. Folding is not silent: `{other}` keeps the count and a sample, the aggregator logs a warning once per pass, and the folded occurrences are counted on the **System** counters page as `warpsys:records-dropped:issues`. An error named `{other}` takes a place like any other name.

**Multi-application** ([applications](./applications.md)): an issue's `Application` is the **executor** app for jobs (execution attribution) and the source app otherwise, under a disjoint `errorgroup` / `errorgroup-app` counter namespace; filter the list with `?application=`. For browser issues the filter also matches an application that has a stored error of the issue when another one had it first.

**Sinks** ([observability sinks](./observability-sinks.md)): an `Otel`-only source writes no rows, so it produces no inbox rows and no issues (consistent — `Otel`-only means no DB dashboards). Jobs always feed the inbox because they always persist `JobLog`; use `ErrorGroupingInterval = null` to disable grouping outright.

## API

- `GET {prefix}/api/issues` — the grouped issue list (filter by `source` / `status` / `application`, plus the 4xx toggle).
- `GET {prefix}/api/issues/{fingerprint}` — one issue: title, sample stack, trend, and recent occurrences.
- `POST {prefix}/api/issues/{fingerprint}/status` — Resolve / Ignore / re-open.

All resolve in any `AddWarp` process — the query service is registered by `AddWarp` itself, so a dashboard-only or publisher-only host serves Issues without running a server.
