---
sidebar_position: 5
---

# Upgrading to 11.0

This page covers the public API that 11.0 removes, makes internal or stops giving a default implementation, and what to use instead. The migration and the behaviour changes of 11.0 are in the release notes: apply the [migration](../releases.md#migration-110) and read [Upgrading from 10.1](../releases.md#upgrading-from-101).

**No earlier release warned about these changes.** No 10.x release marked these members `[Obsolete]`: 11.0 removes them without a release that warned first, so a build against 11.0 is the first place they show up, as compiler errors. An application that only registers Warp (`AddWarp`, `AddWarpServer`, the provider's `Use*` method), publishes jobs, writes handlers and background services, and reads the dashboard and query services is not affected. Code that names one of the members below, or implements one of the interfaces below itself, is.

## Removed

- **`WarpConfiguration.BackgroundServiceShutdownTimeout`** never had an effect: nothing read it. A stopping host waits for each `WarpBackgroundService` for as long as its own `HostOptions.ShutdownTimeout` allows. Remove the setting, and set `HostOptions.ShutdownTimeout` if you need a longer drain.
- **`IServerTask.LockKey`** was read only as null or not null: no lock was taken, and the lease is keyed by `Name`, so two tasks with the same key never excluded each other. Delete it from your task. **`IServerTask.ClusterWide`** decides instead, and its default is `true`: a task that returned a non-null `LockKey` needs nothing more (one server at a time runs it for the cluster, as before); a task that returned `null` (every server runs it for itself) must override `ClusterWide` to return `false`, or it becomes cluster-wide.
- **`IWarpSqlQueries<TContext>.RenewRunningJobsAsync`** (a provider of your own only) was not called by Warp. Delete it; the worker calls `RenewRunningJobsAndReportAsync` (below).

## Made internal

These are Warp's own machinery. An application has no use for them, and code that names them stops compiling.

- **Background services:** `IBackgroundServiceLogStore`, `IBackgroundServiceStateService`, `RegistrationOutcome`, `IBackgroundServiceLeaseCoordinator` and `IBackgroundServiceLogCollector`. Register a service with `opt.AddBackgroundService<T>()` and read the state of every service through `IBackgroundServiceQueryService`. A replacement or decorator of one of them registered in DI is no longer possible.
- **`IWarpWorkerService`**, the worker's own loop. Configure workers through `AddWarpServer` and `AddWorkerGroup`.

## Members without a default implementation

In 10.x these interface members had a default body, so an implementation written before the member existed still compiled. In 11.0 the defaults are gone, and the two members new in 11.0 (marked below) have none. Code that calls these members is not affected. **If you implement one of these interfaces yourself (a decorator, a test double, a provider of your own), implement each member listed here**, or that implementation stops compiling:

- `IJobCommandService.CancelJob` (the default threw `NotSupportedException`).
- `IJobQueryService.GetJobsByType(BaseListRequest, JobListFilter)` (the default threw).
- `IWebhookCommandService.Redeliver(Guid, WebhookRedeliveryOptions, CancellationToken)` (the default forwarded to `Redeliver(Guid, CancellationToken)` without a secret and threw with one), `Cancel`, `CancelGroup` and `ProbeEndpoint` (the defaults threw).
- `IRecurringJobPublisher.AddOrUpdateRecurringJob<T>(T, string, string, RecurringJobOptions?)`, new in 11.0 (see [Recurring jobs: time zone, end, no catch-up](../releases.md#recurring-jobs-time-zone-end-no-catch-up)).
- `IDispatcherWake.Signal(string?)` (the default woke every dispatcher). Wake only the dispatchers that drain the queue named, every one for `null`.
- **A provider of your own:** `IWarpSqlQueries<TContext>.RenewRunningJobsWithModeAsync` (the default reported every cancel as a delete) and `RenewRunningJobsAndReportAsync`, new in 11.0, which the worker calls: the same statement, also naming in the `RunningJobRenewal` it returns the runs it did not renew because their row is no longer theirs. `RunningJobRenewal.NotRenewedRuns` is `required`: name each run you were given and did not renew; only its `JobId` and `RunId` are read. The running-job monitor stops the handler of each run named there.
