---
paths:
  - "src/core/Warp.Core/{Sagas,BackgroundServices}/**"
  - "src/core/Warp.Core/Services/*Saga*.cs"
  - "src/core/Warp.Core/Data/Entities/{Saga*,BackgroundService*}.cs"
  - "src/core/Warp.Worker/BackgroundServices/**"
  - "src/core/Warp.Worker/{ServiceConfiguration,WarpServerBuilder}.cs"
  - "src/tests/Warp.Tests/BackgroundServices/**"
  - "src/tests/Warp.Tests/Features/Sagas/**"
  - "src/ui/src/pages/{sagas,BackgroundServices}/**"
  - "website/docs/features/{sagas,background-services}.md"
---

# Sagas and background services (§2.13, §8.17, §8.18)

> Rules only. Why, history, measurements and full guard lists: `.claude/references/design-notes/<section>-*.md`. Read the note, where there is one, before you change a section's area.

## Background services

- **§2.13** **`WarpBackgroundService` is base Warp** (no opt-in). `AddWarp` always contributes the four entities (`Definition`/`Instance`/`Lease`/`Log`) and `IBackgroundServiceQueryService`; `AddWarpServer` adds `BackgroundServiceHost<TContext>`, lease coordinator, state service, log store, plus (unless `opt.DisableWorker()`) the worker hosts and the six job-only tasks. **The worker is a component of the server**: `DisableWorker()` (`RunWorker = false`) gives a service-only server — shared host infra and the cluster-locked folds, no worker hosts, no `Worker`/`WorkerGroup` rows, never claims a job; a provider is still required. Both paths share `AddWarpServerCore<TContext>(services, runWorker)` → `AddServerHostCore<TContext>`. Register with `opt.AddBackgroundService<T>()`. `PerServer` runs on every server; `Singleton` coordinates via `BackgroundServiceLease` (30s TTL, renewed in `Heartbeat`). Worker hot path untouched (§0.2). See `website/docs/features/background-services.md`.
- **§8.18** **`WarpBackgroundService`** is base Warp (`Warp.Core.BackgroundServices`, no opt-in); topology is §2.13. Users register via `opt.AddBackgroundService<T>()`. `Scope`: `PerServer = 1` (default) or `Singleton = 2` (cluster lease, 30 s TTL renewed in `Heartbeat`; lease deleted in `StopAsync` before waiting on user code). **No log write runs beside the stop-time instance delete** (it cascades to the log rows; the two deadlock on SQL Server): `BackgroundServiceHost.StopAsync` closes the collectors (`MarkStopping`) and deletes the lease at once, the instance rows after the writes in flight. **At stop instance rows are deleted by `ServerId` only** (the host, then `WarpServerRegistration`), never by key from the supervisor: the opposite index order deadlocks with the host's delete and the heartbeat. Entities `BackgroundServiceDefinition`/`Instance`/`Lease`/`Log` in `Warp.Core.Data.Entities`; orphaned definitions removed by `ExpirationCleanup` after `BackgroundServiceDefinitionOrphanGrace` (2 min). **Captive dependency foot-gun:** subclasses are singletons — inject `IServiceScopeFactory`, not `DbContext`. Log capture is auto-wired (`MinLogLevel` Information, 100/s, 4 KB truncation, 1000-row/7-day retention); §1.2 applies to log output. `AddWarpWorker`/`WarpWorkerConfiguration`/`WarpWorkerBuilder` were removed in 2.0. See `website/docs/features/background-services.md`.

## Sagas

- **§8.17** **Sagas** (opt-in `opt.AddSagas()`, `Warp.Core.Sagas`): subclass `Saga`/`Saga<TKey>` (`string`/`Guid`/`int`/`long`), `[Correlate]` property, `[StartsSaga]` messages, `ISagaHandler<TSaga, TMessage>` registered via `services.AddSagaHandler<H>()`. Storage `SagaState` + `SagaJobLink` (FK cascade). **Delete-on-completion** (`MarkCompleted()` removes the row in the same save). No auto-expiry; `ITimeoutMessage` self-schedules, and timeout-after-completion drops (`Deleted`). The proxy serializes per key on `warp:saga:{TSaga.FullName}:{key}` via `IWarpSemaphoreProvider`; optimistic `Version` is defence in depth; busy/conflict requeues use 50–250 ms jitter. Keys trimmed, non-default, ≤ 200. `SagaPiiCheck` rejects PII-named `[Correlate]` properties (opt out with `IsAnonymized = true`). `ISagaCommandService.ForceComplete` takes the saga mutex and audits. See `website/docs/features/sagas.md`.
