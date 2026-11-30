# Alerts and per-job monitors

- **Date:** 2026-11-30
- **Status:** draft for review. Design only; no production code on this branch.
- **Trigger:** a dashboard comparison with TickerQ (an integrations page with Slack/Teams/webhook destinations, alert rules, send test, a delivery log, and per-function monitors). TickerQ is source-available and commercial: **ideas only — no code, text, screen layout or naming is taken from it** (§6 of this spec is designed from Warp's own SLO and Webhooks pages).
- **Scope classification:** a new opt-in Core feature, `opt.AddAlerting(...)`. Without it, behaviour is byte-for-byte today's: `IWarpNotifier` is unchanged and still best-effort.
- **Reverses two stated positions, deliberately:** §8.25 "Warp ships no channel integrations" (D2) and "events are not persisted" (D4), both **only for alerts routed through `AddAlerting`**. The `IWarpNotifier` seam and its contract stay exactly as documented.
- **Worker hot path:** untouched (§0.2/§6.1). Every detection runs in a server task and reads data the worker already writes.
- **Security impact:** destination URLs are bearer secrets (a Slack incoming-webhook URL *is* the credential). Phase 1 keeps them out of the database entirely (D3).
- **Schema impact:** seven new always-in-schema entities (§2.11), one additive migration, no change to existing tables.

## Decisions for the engineer

Each has a recommendation; the sections below give the trade-offs.

| # | Decision | Recommendation |
|---|---|---|
| D1 | Monitors: new `SloKind`s or their own mechanism? | **Own mechanism**: a `JobMonitor` entity evaluated by a new `JobMonitorEvaluator` server task. None of the four becomes an `SloKind`. The SLO page stays about budgets. |
| D2 | Ship channel integrations? Where? | **Yes, in Core**, behind `AddAlerting`: Slack incoming webhook, Teams workflow webhook, generic HTTP JSON. Email through a host-implemented `IWarpAlertEmailSender` seam (Warp ships no SMTP). Not a separate package. |
| D3 | Configuration and secrets | **Hybrid.** Destinations **code-first** in phase 1, URL read from host configuration and never stored, returned or logged. Rules and monitors **dashboard-editable with a config seeder** (the SLO pattern: insert-if-absent, DB wins). Dashboard-created destinations wait for phase 3 and a mutation-authorization split. |
| D4 | Delivery guarantees | **Persist** fired alerts and per-destination deliveries with retry, drained by a server task (not a job). **Do not reuse** `IWebhookDispatcher`/`WebhookDelivery`; reuse only the internal pieces (guarded `HttpClient`, retry-schedule converter). |
| D5 | Quiet hours | **No** in phase 1 or 2. Severity routing plus ack covers it; paging tools do schedules better. Revisit on request. |
| D6 | Dashboard placement | One **Alerts** page (tabs: Activity, Rules, Monitors, Destinations) next to SLOs in the nav, gated on an `alerting` addon flag. |
| D7 | Read-only dashboards | Phase 1 rides today's all-or-nothing gate (no new mutation surface for destinations). Phase 3 adds an optional `RequireWarpDashboardMutationPolicy(policy)` before destinations become editable. |
| D8 | Phase 1 scope | Monitors (all four kinds) + persisted alerts + Slack/Teams/HTTP destinations from config + rules + Alerts page (Activity, Rules, Monitors) + send test. See *Phasing*. |

## 1. Monitors (D1)

### What each monitor reads

| Monitor kind | Fires when | Data read | Cost per tick |
|---|---|---|---|
| `LongRunning=1` | a run of type T has been executing longer than N seconds | `Job` rows `Kind = Job, CurrentState = Processing` (literals, §6.15) by the whole `(Kind, CurrentState, CreateTime)` index, then their latest `"Processing"` `JobLog` row by the `(JobId, EventType, Timestamp)` index | O(running jobs), independent of table size: Processing rows are bounded by the cluster's worker slots plus prefetch. Capped at 2,000 rows per tick (Warning when the cap is hit), ids looked up in chunks of 500 |
| `FailureStreak=2` | N terminal failures of type T with no success between them | lifetime `jobstat:type:{T}:succeeded` / `:failed` `Statistic` rows (append-only, §8.33), diffed against the previous tick's values stored on `JobMonitorState` | 2 point reads by the unique `Statistic.Key` index per monitor |
| `CompletionDeadline=3` | no success of type T (or recurring definition R) inside the current period by the deadline + grace, in an IANA time zone | the same lifetime `succeeded` counter (success time = the tick that observed it grow), or `RecurringJobLog` + `Job.CurrentState`/`FinalState` for a recurring definition | 1 point read per monitor; period boundaries computed in memory |
| `MissedFire=4` | an enabled recurring definition's `NextExecution` is more than *grace* in the past (the scheduler did not fire it) | `RecurringJob` (definitions, a small table) | 1 query for all MissedFire monitors |

Notes that decide the design:

- **There is no "started at" column.** The claim stamps `LastKeepAlive`, which the running-job monitor keeps renewing, so it cannot be used. The `"Processing"` `JobLog` row is the start time; it is deferred (§6.12) and written by the job monitor's first flush. A job with no `Processing` row yet has run less than one flush interval (≈1 s), so the monitor treats it as not started. Validation enforces N ≥ 60 s. A dispatcher-prefetched job that has not started its handler has no row either, which is the right answer ("running" means the handler runs). A requeued job takes the newest row. **Rejected:** a `StartedAt` column set at claim (a new write on the claim, §0.2) and the `ErrorOccurrence` inbox (failures only).
- **Streaks are exact except inside one tick.** If one tick sees both new successes and new failures, the order is unknown, so the streak resets to zero (conservative: failures after that success are not counted, so the alert can fire up to one tick late, never falsely). With the default 1-minute evaluation and counter-fold cadence this only matters for types finishing several times a minute, where a `SuccessRate` SLO is the better tool anyway; the docs say so. "Failure" means terminal `Failed` (retry exhaustion or `NonRetryable`), not each attempt. **Rejected:** per-type streak state updated at finalization (worker path, §0.2) and ordering `Job` rows by type (no index; `Completed` rows expire after a day).
- **The `jobstat` family is written only when `JobMetricsSink` is `Database` or `Both`.** Under an `Otel`-only sink, `FailureStreak` and type-based `CompletionDeadline` monitors report `NoData` (never a false Healthy, the §8.31 rule) and the Monitors tab says why. Recurring-based deadlines do not depend on the sink.
- **Time zones** are IANA ids resolved by `TimeZoneInfo.FindSystemTimeZoneById` and validated at upsert (400 on an unknown id). A deadline such as "06:00" that falls in a spring-forward gap moves to the first valid instant; in a fall-back overlap the first occurrence is used. `CompletionDeadline` takes either a daily time (`DeadlineLocalTime`) or a cron expression (`Cron`, parsed by the Cronos library Warp already uses) whose occurrences open each period; the deadline is the occurrence + `GraceSeconds`. **`RecurringJob` gets no time-zone column here**: firing in a time zone is a separate change to the scheduler, and the monitor only needs to know when to look.
- **`MissedFire` must run where a worker may be absent.** The evaluator is registered in `AddServerHostCore` (every server, `DisableWorker()` included), so a service-only server still reports a cluster whose schedulers stopped. A cluster with no server at all fires nothing; that dead-man's switch belongs to external health checks, and the docs say so.

### Why not `SloKind` 13–16

| | As `SloKind`s | As `JobMonitor` (recommended) |
|---|---|---|
| Reuse | editor, seeder, ack, `SloEvaluator`, SLO page | copies the seeder and ack patterns (≈ a few hundred lines) |
| Model fit | no window, no budget, no burn rate: attainment/budget columns would be meaningless or faked | state is a condition plus per-monitor cursors (last counter values, streak, current period, last fired run) |
| Schema | `SloDefinition` already carries 11 kind-specific nullable columns; adds time zone, cron, grace, local time, streak count | its own narrow table |
| Firing | once per Healthy→Breaching edge per objective | `LongRunning` fires once per *run* (each stuck job is its own incident); the others once per edge |
| UI | SLO list would show "attainment 0%" for a monitor | Monitors tab with plain-language status ("last success 05:12 Europe/Zagreb") |

The state vocabulary is shared on purpose: `JobMonitorState.State` reuses `SloState` (Healthy, Breaching, Acknowledged, NoData; Warning unused), so the dashboard chips and the ack semantics read the same on both pages.

### Evaluator

`JobMonitorEvaluator<TContext>`: `IServerTask`, `LockKey = "warp:job-monitors"`, cadence `WarpConfiguration.JobMonitorEvaluationInterval` (default 1 min, null disables), server context (§2.14). Registered only when `AddAlerting` is called. It reads, updates `JobMonitorState`, and **stages `FiredAlert` rows in its own transaction** (atomic with the state change, D4). Wakes for the delivery task are buffered and sent from `OnCommittedAsync` with `CancellationToken.None` (§8.25). Bounded per tick: at most 500 enabled monitors evaluated per run, `RerunImmediately` when more remain (§6.2.1 style).

## 2. Channels (D2)

| Option | For | Against |
|---|---|---|
| Keep the seam, add a dashboard for host notifiers only | no stance change | every user rewrites the same Slack/Teams POST; no send test, preview or delivery log, since Warp cannot see inside a host notifier |
| Separate package `Warp.Notifiers` | Core stays seam-only | the entities must be in Core's schema anyway (§2.11); the delivery task and staging must reach Core internals, and §0.5 forbids `InternalsVisibleTo`, so the package would force a public delivery API we do not want to freeze |
| **In Core, behind `AddAlerting` (recommended)** | one package; reuses Core's guarded `HttpClient` (`PublicAddressesOnly`, §8.20) | Core gains three small formatters; stance change needs a release note |

Destinations, all JSON over HTTPS:

- `Slack` (incoming webhook; Block Kit text with severity, title, job type, link to the dashboard if `DashboardBaseUrl` is set).
- `Teams` (Workflows webhook; Adaptive Card). The retired Office 365 connector format is not supported.
- `Http` (generic JSON: the alert envelope below, optional static headers, optional `StandardWebhooks` HMAC signature reusing the existing signer).
- `Email` through `IWarpAlertEmailSender { Task SendAsync(WarpAlertMessage msg, CancellationToken ct); }`, host-implemented. Warp ships no SMTP or provider SDK.

`IWarpNotifier` stays. Host notifiers still receive every operational event, best-effort, exactly as documented. Alerting is an additional built-in consumer, not a replacement.

## 3. Configuration and secrets (D3)

```csharp
opt.AddAlerting(a =>
{
    a.AddSlackDestination("ops-slack", urlConfigKey: "Warp:Alerts:OpsSlack");
    a.AddTeamsDestination("oncall-teams", urlConfigKey: "Warp:Alerts:OnCallTeams");
    a.AddRule("failures-to-slack", r => r
        .Events(WarpEventType.MonitorBreached, WarpEventType.SloBreached)
        .IncludeJobTypes("Billing.*")
        .MinSeverity(WarpEventSeverity.Warning)
        .Cooldown(TimeSpan.FromMinutes(30))
        .To("ops-slack", "oncall-teams"));
    a.AddCompletionDeadline("nightly-export", "Exports.NightlyExport", deadline: new TimeOnly(6, 0),
        timeZone: "Europe/Zagreb", grace: TimeSpan.FromMinutes(15));
    a.AddLongRunning("import-stuck", "Imports.*", TimeSpan.FromMinutes(20));
});
```

- **Destinations are code-first.** A destination is registered with a name and a configuration key; the URL is read from `IConfiguration` (user secrets, Key Vault, environment) by the process that delivers, at send time. The database row (`AlertDestination`) holds name, kind and a **display hint** (scheme + host only, e.g. `https://hooks.slack.com/…`), never the URL. API responses and the dashboard show the hint and `Configured: true/false` for the serving process. Log lines name the destination, never the URL or headers (§1.1/§1.2). A delivering server that lacks the key records `DestinationNotConfigured` on the attempt and retries on schedule (another server may hold it), logged at Warning once per destination per process.
- **Rules and monitors are DB-backed and seeded** by an insert-if-absent seeder under a transaction-scoped lock (`warp:alerting-seed`), matching names `OrdinalIgnoreCase` in memory, DB wins: a dashboard edit is never clobbered, exactly the §8.31 seeder contract.
- **Rejected for phase 1:** storing URLs in the database. Plaintext-redacted-on-read (the `WebhookDelivery.Secret` precedent) leaks through backups and any query tool; Data Protection encryption needs a shared key ring across every server process, a deployment burden Warp does not impose today. Phase 3 revisits this with Data Protection as an opt-in.

## 4. Delivery guarantees (D4)

**Recommendation: persist.** An alert that only exists in memory is lost on exactly the crash that makes it matter. Persistence is scoped to `AddAlerting`; `IWarpNotifier` keeps its contract.

| Source | How the `FiredAlert` row is written | Guarantee |
|---|---|---|
| `JobMonitorEvaluator`, `SloEvaluator` (when `AddAlerting` is on) | staged in the task's own transaction, atomic with the state change | at-least-once to the delivery table |
| existing events (`InstanceDown`, `WebhookDeliveryExhausted`, `WebhookEndpoint*`, `SagaForceCompleted`, `IssueRegressed`, `ClockSkewDetected`, `RecordsDropped`) | a built-in internal notifier (`AlertingNotifierBridge`) writes the row post-commit | best-effort, as today; documented per event. Moving each site to transactional staging is phase 2 and touches each site once |

Delivery:

- `FiredAlert` (one per alert after rule matching and dedup) fans out to one `AlertDelivery` per destination (`Pending=1, Delivered=2, Exhausted=3, Suppressed=4`, from 1 §8.11).
- **Drained by a server task, not a job.** `AlertDeliveryTask` (`LockKey = "warp:alert-delivery"`, every server, cadence 10 s plus a wake from `OnCommittedAsync` of the staging task). Alerts must not wait behind the queue backlog or dead workers they are reporting. `ExecuteAsync` claims at most 50 due rows by pushing `NextAttemptAt` forward by a lease (60 s) and commits; the HTTP calls run in `OnCommittedAsync` (no transaction is held across network I/O, §6.2.1), at most 4 in parallel, each bounded by `AlertAttemptTimeout` (10 s); outcomes are written in one short save. A crash between claim and outcome re-sends after the lease: **at-least-once**; the envelope carries `alertId` so receivers can dedup.
- Retry schedule fixed per destination kind, default `[30s, 2m, 10m, 1h]`, stored with the existing `RetryScheduleConverter`. `Exhausted` logs at Error and shows red in Activity. It does **not** raise a further alert (no alert-about-alert loop).
- **Why not reuse the webhook engine.** `IWebhookDispatcher.SendAsync` would stamp the URL (the secret) onto `WebhookDelivery`, show it on the Webhooks page, and run the attempt as a job on a queue, the very path that may be failing. That breaks §8.25's "alerting ≠ webhooks" in substance, not just in name. Internal reuse of the guarded `HttpClient` setup, `RetryScheduleConverter` and the `StandardWebhooks` signer does not: those are transport parts, not the subscriber abstraction.

Cooldown, dedup and ack:

- **Dedup key** = rule + source identity: monitor id (+ job run id for `LongRunning`), SLO id, instance id, delivery group, fingerprint. A `FiredAlert` with the same key inside the rule's cooldown is not created; the open alert's `SuppressedCount` increments and the next message says "+N suppressed".
- **Resolve:** monitors and SLOs emit a `Resolved` alert on the Breaching→Healthy edge if the rule enables `NotifyOnResolve` (default on). A resolve is never suppressed by cooldown.
- **Ack:** acknowledging a fired alert (Activity tab, or the existing SLO ack) sets `AcknowledgedUntil` (default until resolved). Re-fires of that key are recorded with `Suppressed` deliveries but not sent. Audit line at Information with the acting user (§1.2 permits it).
- **Send test:** `POST {prefix}/api/alerts/destinations/{name}/test` sends a fixed sample alert **synchronously from the serving process** so the user sees the HTTP status at once. It is recorded as an `AlertDelivery` with `IsTest = true`, rate-limited to 1 per destination per 10 s per process, and fails with a clear message when that process lacks the configuration key. A **preview** endpoint renders the exact JSON body for a sample alert without sending.

## 5. Rules

| Field | Shape | Notes |
|---|---|---|
| `Events` | set of `WarpEventType` | new members: `MonitorBreached = 13`, `MonitorResolved = 14`. `JobDeadLettered = 1` stays **reserved**: per-job dead-letter alerts still need the claim mechanism; `FailureStreak` with N = 1 covers "type T failed" in aggregate |
| `IncludeJobTypes` / `ExcludeJobTypes` | glob lists (`*` anywhere), matched `OrdinalIgnoreCase` against the short type name **and** the full name | applies only to events that carry a job type (monitors, SLOs on a job-type dimension, issues from jobs); other events pass the type filter |
| `MinSeverity` | `WarpEventSeverity` | monitors default Warning; per-monitor override |
| `Application` | optional | multi-app (§8.23) |
| `Cooldown` | `TimeSpan`, default 15 min, 0 allowed | per dedup key |
| `NotifyOnResolve` | bool, default true | |
| destinations | many-to-many (`AlertRuleDestination`) | one alert can match several rules; deliveries are deduplicated per destination so a destination gets it once |
| quiet hours | **not in this spec** (D5) | |

## 6. Dashboard (D6, D7)

- **Nav:** "Alerts" placed after "SLOs", shown when `GET {prefix}/api/addons` reports `alerting`. A badge counts unacknowledged Breaching alerts.
- **Tabs:**
  - **Activity:** fired alerts (newest first, filter by status/rule/event type), each expandable to its deliveries (destination, attempts, last HTTP status, next attempt), plus Ack and a link to the source (job, SLO, issue, instance).
  - **Rules:** list, edit, enable/disable.
  - **Monitors:** list with live state, last evaluation and a "why" line; edit form with a time-zone picker and a "next deadline" preview.
  - **Destinations:** read-only in phase 1 (name, kind, hint, configured-here), with Send test and Preview.
- **SLO page:** unchanged. A breached objective links to its alert in Activity, and the SLO detail shows "routed by rules: …".
- **Read-only:** dashboard authorization is all-or-nothing today (§1.5). Phase 1 adds no secret-bearing mutation (destinations are config), so editing rules and monitors is the same trust level as editing SLOs today. Phase 3, before destinations become editable, adds an optional mutation policy so a viewer-only role can read Alerts but not point Warp at a new URL.
- API: `GET/POST/DELETE {prefix}/api/alerts/rules(/{id})`, `.../monitors(/{id})`, `GET .../alerts` + `/{id}/ack`, `GET .../alerts/destinations`, `POST .../destinations/{name}/test`, `GET .../destinations/{name}/preview`. Query and command services are registered by `AddWarp` (dashboard-only hosts resolve them), reading on the Warp context (§2.14).

## 7. Cross-cutting

- **Providers and schema.** New entities, always in the schema (§2.11), in `Warp.Core.Data.Entities` (§8.13), mirrored by both Warp contexts (§2.14), enums pinned `HasConversion<int>()` (§5.12):
  `AlertDestination`, `AlertRule`, `AlertRuleDestination`, `JobMonitor`, `JobMonitorState` (1:1, PK = FK, `ValueGeneratedNever()` as `SloEvaluation`), `FiredAlert` (index `(DedupKey, FiredAt)`), `AlertDelivery` (index `(Status, NextAttemptAt)`). One additive migration; hosts regenerate theirs. No provider SQL: the cluster-task lease already makes the delivery task single-runner, so no new `LockX` method is needed.
- **Retention.** `ExpirationCleanup` deletes `FiredAlert` (with its deliveries) older than `AlertRetention` (30 d), bounded per tick.
- **Post-commit (§8.25).** Both new tasks stage rows in `ExecuteAsync` and do every side effect (wakes, HTTP) from `OnCommittedAsync` with `CancellationToken.None`. The HTTP in `OnCommittedAsync` is bounded by attempt timeout × batch / parallelism (≤ 130 s worst case); the lease renews as for any long run (§6.23).
- **Redaction.** Envelope and messages carry identity and metadata only: event type, severity, job **type** names, job id, monitor/rule names, counts, times. Never `Job.Message`, never exception messages or stacks (an issue alert carries the normalized `ErrorGroup.Title`, already PII-safe by §8.29), never concurrency/rate-limit keys, never destination URLs.
- **Workers untouched.** No new write or read on the fetch/execute/finalize path in either worker mode; `WorkerPathLockstepTests` unchanged.

## 8. Test plan

- **NoDb:** monitor maths as pure functions (streak with mixed deltas → conservative reset; deadline periods across DST gap/overlap in `Europe/Zagreb` and `America/New_York`; cron-relative periods; unknown IANA id rejected); rule matching (globs, include/exclude precedence, severity, events without a job type); dedup/cooldown/ack/resolve state machine; Slack/Teams/HTTP formatters (snapshot of the body; no URL, payload or exception text present); URL never in logs (`ILogger` capture), API models never carry a URL; options validation (N ≥ 60 s, unknown destination named in a rule throws at registration); send-test rate limit.
- **Both providers, `[GenerateDatabaseTests]`:** `JobMonitorEvaluatorTestsBase` (one public method per test, state by direct inserts): long-running via `Processing` rows + `JobLog`, cap respected, `NoData` under the Otel sink, missed-fire from `RecurringJob`, staging atomic with state (rollback leaves neither). `AlertDeliveryTaskTestsBase` against a stub receiver: claim lease, retry schedule, exhaustion, crash between claim and outcome re-sends once, nothing sent on rollback (no hook). Seeder tests mirroring the SLO seeder's (DB wins, concurrent replicas seed once). Retention sweep.
- **Integration (`IntegrationTestBase`, `SerializeInCollection = "HeavyIntegration"`):** a handler pinned with `BarrierSignal` past a 60 s `LongRunning` threshold driven by a fake `TimeProvider` (no sleeps, §0.4) → one alert, one delivery; two failures with `FailureStreak` N = 2 → alert; then a success → resolve. Dispatcher and single-worker modes both, to prove nothing on the worker path changed.
- **Dashboard (TestHost):** routes 404 without `AddAlerting`, the CSRF header on test/ack, responses carry no URL.

## Phasing

| Phase | Scope | Why this cut |
|---|---|---|
| **1 (useful alone)** | `AddAlerting`; the four monitor kinds + `JobMonitorEvaluator`; `FiredAlert`/`AlertDelivery` + `AlertDeliveryTask`; Slack, Teams, HTTP destinations from configuration; rules with include/exclude, severity, cooldown, resolve, multi-destination; SLO breaches routed through rules transactionally; existing events through the best-effort bridge; Alerts page (Activity, Rules, Monitors, read-only Destinations), send test, preview | answers the two TickerQ gaps (destinations, per-job monitors) without storing a secret or changing the auth model |
| 2 | transactional staging at each existing event site; email seam; per-monitor routing shortcuts; Activity export | turns "best-effort for legacy events" into at-least-once |
| 3 | dashboard-managed destinations (Data Protection-encrypted, write-only), optional dashboard mutation policy, revisit quiet hours | needs the auth split first |

## Release notes (when implemented)

- New: alerting with Slack, Teams and HTTP destinations, rules, and per-job monitors (`opt.AddAlerting`).
- Changed stance: Warp now ships channel integrations *for alerting*; `IWarpNotifier` is unchanged and still best-effort.
- Schema: seven new tables; regenerate your migration.
