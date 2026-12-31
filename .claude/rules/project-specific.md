---
paths:
  - "src/core/**/*.cs"
---

# Project-wide conventions

> Rules only. Why, history, measurements and full guard lists: `.claude/references/design-notes/<section>-*.md`. Read the note, where there is one, before you change a section's area.
> Other §8.x sections load with their own area: job lifecycle, cancellation, recovery, outcome metrics (§8.2–§8.5, §8.15, §8.33, §8.36) `job-lifecycle.md`; concurrency, timeout, rate limit, circuit breaker (§8.6–§8.8.2) `addons.md`; recurring jobs §8.9 `recurring-jobs.md`; generators §8.10 `source-generators.md`; sagas and background services §8.17, §8.18 `sagas-and-background-services.md`; observability §8.19–§8.35 `observability.md` (it names the file per surface).

## Configuration

- **§8.1** `WarpConfiguration` via `IOptions<WarpConfiguration>`. All configurable values go through this pattern. The builder (`AddWarp<TContext>(opt => ...)`) inherits from `WarpConfiguration`, so config fields are set directly on `opt`.

## Conventions

- **§8.11** **Enums always start at 1, never 0.** `Skip = 1, Wait = 2`, never `Skip = 0`. Avoids `default(T)` collisions and forces explicit assignment. Applies to `JobKind`, `State`, `ConcurrencyMode`, `RateLimitMode`, `RateLimitStyle`, `TimeoutMode`, `TimeoutScope`, etc. Two stored enums do have a zero member: `CancellationMode.None` (§8.5) and `CircuitState.Closed`. Do not copy them, and do not renumber them: the values are in host databases.
- **§8.12** **Metadata properties are addon-prefixed**, not bare names. `IRateLimitMetadata.RateLimitKey` (not `Key`), `IRateLimitMetadata.RateLimitWindowSeconds` (not `WindowSeconds`), `IConcurrencyMetadata.ConcurrencyKey` / `ConcurrencyLimit` / `ConcurrencyMode`. Prevents dict-key collisions when a single job carries multiple metadata interfaces. Avoid `Dictionary<,>` names entirely — they're a red flag for collision-prone APIs.
- **§8.13** Entity namespaces are **split**: `Job` lives in `Warp.Core.Entities`; `JobLog`, `Server`, `Worker`, `ServerTask`, `ServerLog`, `RecurringJob`, `RecurringJobLog`, `RateLimitBucket`, `RateLimitOverride`, `ConcurrencyLimit` etc. live in `Warp.Core.Data.Entities`. Same folder, different namespaces — do not collapse them.
- **§8.14** **Routed `IMessage` jobs must keep `HandlerType` on requeue** — it IS the routing decision. Every requeue-outcome site sets `ClearHandlerType = request is not IMessage` (Concurrency, RateLimit ×2, Retry, RunAgain); a new behaviour that requeues MUST follow it (guard: `MessagePolicyTests.WaitModeHandlerMutex_RoutedChildKeepsHandlerTypeAndCompletes`). Addons that commit inside handler scope must capture-save-fire and clear-tracker-on-conflict.
- **§8.16** `MetadataConvert` was string-only until the DateTime branch added 2026-05-12 — non-primitive `IJobMetadata` properties need explicit roundtrip tests.

## Notifiers and the post-commit rule

- **§8.25** **Operational notifications** (`IWarpNotifier`, `Warp.Core.Notifiers`, `opt.AddNotifier<T>()`): a pure host seam — Warp ships no channel integrations; zero registered = inert. Not webhooks (webhooks = domain events to subscribers). Fan-out through the singleton `WarpNotifierDispatcher` (registered by `AddWarp`; dispatch sites take it as a required ctor param). **Contract: post-commit, and a throwing notifier is caught + logged at Warning, never propagated.** Events are not persisted — delivery is best-effort; do not build guaranteed-delivery accounting on them. Events are redaction-safe snapshots (identity/metadata, never payloads, §1.2). `WarpEventType`/`WarpEventSeverity` from 1. Notifiers are singletons — inject `IServiceScopeFactory`. **Server-task rule (applies to every server task, not just notifiers):** `ExecuteAsync` runs inside the task host's lock transaction, so anything that must happen after commit (notifier dispatch, enqueue wakes, post-commit meters) is buffered in a field and fired from `IServerTask.OnCommittedAsync` with `CancellationToken.None` — **never dispatch from `ExecuteAsync`**. Ordinary (non-task) sites dispatch inline after their save. See `website/docs/features/operational-notifications.md`.
