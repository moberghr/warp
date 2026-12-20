---
sidebar_position: 5
---

# Preparing for 11.0

11.0 changes two kinds of API, and only the first gives a compiler warning on 10.x. Clearing the warnings is not enough on its own: an implementation of your own that relies on one of the default members below gets no warning today and stops compiling in 11.0.

1. **[Obsolete in this release](#obsolete-in-this-release): the compiler warns.** These members and types are removed or made internal in 11.0. They are marked `[Obsolete]` and work exactly as before until then. Clear the warnings on 10.x.
2. **[Default members that go in 11.0](#default-members-that-go-in-110): no warning.** Their default implementations are removed in 11.0. If you implement one of these interfaces yourself, implement each listed member now.

## Obsolete in this release

- **`WarpConfiguration.BackgroundServiceShutdownTimeout`** has never had an effect: nothing reads it. A stopping host waits for each `WarpBackgroundService` for as long as its own `HostOptions.ShutdownTimeout` allows. Remove the setting, and set `HostOptions.ShutdownTimeout` if you need a longer drain. Removed in 11.0.
- **`IServerTask.LockKey`** is read only as null or not null: no lock is taken, and the lease is keyed by `Name`, so two tasks with the same key never excluded each other. Override the new `IServerTask.ClusterWide` instead (`false` for a task every server runs for itself). Its default reads `LockKey`, so a task that does not override it behaves as before. Until 11.0 a task still has to implement `LockKey`: return `null` or any string. Removed in 11.0.
- **`IWarpSqlQueries<TContext>.RenewRunningJobsAsync`** (custom providers only) is not called by Warp: the worker calls `RenewRunningJobsWithModeAsync`. Implement that one. Removed in 11.0.
- **Background-service internals:** `IBackgroundServiceLogStore`, `IBackgroundServiceStateService`, `RegistrationOutcome`, `IBackgroundServiceLeaseCoordinator` and `IBackgroundServiceLogCollector` are Warp's own machinery. Register services with `opt.AddBackgroundService<T>()` and read their state through `IBackgroundServiceQueryService`. Internal in 11.0.
- **`IWarpWorkerService`** is the worker's own loop. Configure workers through `AddWarpServer` and `AddWorkerGroup`. Internal in 11.0.

## Default members that go in 11.0

These interfaces are implemented by Warp, and their newer members carry a default implementation for an implementation written before the member existed. **The compiler does not warn about these**: the members stay, so code that calls them is not affected and they are not marked obsolete. In 11.0 the defaults are removed, so if you implement one of these interfaces yourself, implement each member listed here on 10.x, or that implementation stops compiling in 11.0.

- `IJobCommandService.CancelJob` (the default throws `NotSupportedException`).
- `IJobQueryService.GetJobsByType(BaseListRequest, JobListFilter)` (throws).
- `IWebhookCommandService.Redeliver(Guid, WebhookRedeliveryOptions, CancellationToken)`, `Cancel`, `CancelGroup` and `ProbeEndpoint` (throw).
- `IWarpSqlQueries<TContext>.RenewRunningJobsWithModeAsync` (the default reports every cancel as a delete).
- `IDispatcherWake.Signal(string?)` (the default wakes every dispatcher).
