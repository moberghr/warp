---
paths:
  - "src/core/Warp.Core/Notifications/**"
  - "src/core/Warp.Core/Locking/**"
  - "src/core/Warp.Core/IWarp{Lock,Semaphore}Provider.cs"
  - "src/core/Warp.Core/{DatabaseClock,ApplicationHeartbeatHost,WarpDatabaseConnection}.cs"
  - "src/core/Warp.Worker/{DatabasePushServiceConfiguration,DispatcherRegistry,WarpServerRegistration}.cs"
  - "src/core/Warp.Worker/Services/*{Heartbeat,ClockSkew,ServerCleanup,StaleJob}*.cs"
  - "src/core/providers/**"
  - "src/core/Warp.Dashboard/**"
  - "src/ui/src/lib/realtimeFeed*.ts"
  - "src/tests/Warp.Tests/{Notifications,DashboardPush}/**"
  - "src/tests/Warp.Tests/Features/Locking/**"
  - "src/tests/Warp.Tests/**/*{Clock,Heartbeat}*.cs"
---

# Architecture — push, lock pool, clock (§2.9, §2.10, §2.18, §2.20)

> Loaded only when touching the paths above. Rules only — rationale, history, measurements and full rot-guard lists live in `.claude/references/design-notes/<section>-*.md`; **read the note before changing a section's area**.

## DB Push

- **§2.9** **DB push** is opt-in: `opt.UseDatabasePush()` (Postgres LISTEN/NOTIFY, SQL Server Service Broker) via `IWarpNotificationTransportFactory` — **call the provider first, push second**.
  - **Every listening process receives every notification on both providers.** On SQL Server each listening process has its own queue and service (`{channel}/queue/{id}`, `{channel}/service/{id}`) and `PublishAsync` sends to every `{channel}/service/` service; dead processes' queues are swept; the listener ends each conversation it receives; setup is serialized with `sp_getapplock`. Do not go back to one shared queue.
  - **A SQL Server listener drains its queue in one round trip** (a bounded `RECEIVE` loop after the `WAITFOR`): `RECEIVE` returns one conversation per statement and every notification is its own conversation, so one per round trip falls behind several servers' `JobFinalized` traffic and the next enqueue wake waits behind it (#369). Guard: `SqlServerNotificationTransportTests.Listen_NotificationsQueuedWhileItWasBusy_TakesThemAllInOneRoundTrip`.
  - **A stopping SQL Server listener wakes its own queue** (`SendWakeAsync`, a body-less `{channel}/msg`): SQL Server 2025 ignores a cancel reaching a starting `WAITFOR (RECEIVE)`. The listener skips body-less messages.
  - **Never send to 7.7's shared `{channel}/service`** (the 7.7 bridge is gone, #367): an upgraded database can still hold it, nothing reads its queue, and a message sent there stays for good. Guard: `SqlServerNotificationTransportTests.Publish_SharedQueueLeftBehindBy77_SendsNothingThere`.
  - **Transports must not throw from `PublishAsync`** (log + `WarpTelemetry.NotificationPublishFailures`). Missed notifications are caught by drain-on-reconnect.
  - **RECEIVE:** `NotificationListenerTask<TContext>` lives in `Warp.Core.Notifications` and works in any `AddWarp` process; it takes no server-only deps. It wakes bare workers through `ServerTaskSignals.SignalJobEnqueued` and dispatchers through the Core `IDispatcherWake` seam (`IEnumerable<IDispatcherWake>`, empty without `AddWarpServer`). In-process, every `WarpWorker` and `WarpDispatcher` subscribes to `JobEnqueued` for its group's queues (§6.3, queue-scoped), independent of `UseDatabasePush`.
  - **SEND (#322):** every committed `TContext` save is announced by `EnqueueNotificationInterceptor<TContext>` (on `TContext` only; server tasks dispatch their own from `OnCommittedAsync`). It wakes this process inline and hands notifications to `EnqueueAnnouncements`; `EnqueueNotificationRelay` (a §2.19 `DrainService`) publishes them off the saving thread, one per (kind, queue) per batch. **The interceptor holds no transport** (that deadlocked startup) and **the worker sends nothing inline** — do not reintroduce either. Single-worker `JobFinalized` goes through `EnqueueAnnouncements` too, except after its relay has stopped with the host (`EnqueueAnnouncements.IsActive` false): a handler that outlived the host publishes its own (#446). Explicit call sites use `EnqueueNotifyingSave`.
  - **`JobFinalized` has a queue and relay of its own (`FinalizedNotificationRelay`), at most one FLUSH per `MinSpacing`** (100 ms), merged with `FinalizedParentsPayload.Merge`: one notification, more only when the ids exceed a payload (`MaxIds`, sent at once, not spaced); only a full queue skips the wait. The first after a quiet spell goes at once; later ones stay queued and go together, so a job finished after the last publish always causes another. A continuation hint (`EnqueueNotificationInterceptor`, a new continuation of a finished parent) is spaced in both modes; only the direct senders (`CompletionFlusher`, `StaleJobRecovery`, `JobCommandService`) are not. An unknown (null) payload is kept beside the known ids, never in place of them. They name jobs, so merge them, never drop one as "just a wake". **Never space or delay `JobEnqueued` / `MessageEnqueued`, and never put them behind `JobFinalized`.** The spacing runs on `TimeProvider.System`, not the registered clock. Guards: `EnqueueNotificationRelayTests.FinalizedRelay_*`, `Relays_*`, `DatabasePushIntegrationTests.BatchFinishedByAnotherHost_*`, `JobEnqueuedByAnotherHost_WhileFinishedJobsWaitForTheirSpacing_*`.
  - Guards: `SqlServerNotificationTransportTests`, `DatabasePushIntegrationTests`, `EnqueueNotificationRelayTests`.
- **§2.10** **Realtime dashboard push** is opt-in: `opt.AddDashboardPush()` registers `WarpDashboardHub` (SignalR, `${RoutePrefix}/api/hub`) and `DashboardBroadcaster<TContext>`, the third consumer of the signal pipe. Broadcasts are spaced `MinBroadcastInterval` apart (1s) and the `DashboardStatistics` snapshot is fetched once per broadcast and **only while this process's hub has a connected client** (`DashboardConnectionCounter`) — **do not drop either guard** (~20 stats queries per broadcast). Per-view data is not pushed. Multi-server fanout reuses §2.9. The frontend reads `${RoutePrefix}/api/addons` (`push` flag); without a connected hub `src/ui/src/lib/realtimeFeed.ts` polls `/status` every 1 s. A non-server dashboard host (`AddWarp` + provider + `UseDatabasePush()` + `AddDashboardPush()`) drives realtime push.

## Distributed Locking

- **§2.18** **On PostgreSQL the lock providers get their own Npgsql pool** (`ResolveLockConnectionString`: `Application Name` suffixed `:warp-locks`, `MinPoolSize` 0) — Medallion's prepared statements otherwise flip every EF connector to the seven-statement reset. The connection string is read from `TContext` through `WarpDatabaseConnection<TContext>` (never constructs Warp's interceptors, never `IWarpServerContext`; must resolve in `AddWarp`-only processes). The data-source path is not split — those hosts pass `UsePostgreSql(lockDataSource)`. Two pools RAISE peak connections (budget `peak(TContext) + peak(locks)`); ceilings are inherited, not capped. **`PostgresLockProvider` acquires with a timeout on a NON-multiplexed Medallion provider** (#383): the multiplexed one tries `pg_try_advisory_lock`, then reopens for `pg_advisory_lock` when the lock is busy (two lock calls, two resets: 17 statements per acquisition, now 9). Zero-timeout acquires stay multiplexed. **The connection reset stays on** — `pg_advisory_unlock_all()` in it is the only backstop for a lock left on a healthy returned connection. Guards: `LockConnectionPoolIsolationTests`, `LockConnectionPoolWiringTests`, `PostgresLockProviderAcquireTests`.

## Time

- **§2.20** **Cross-server times are the database's (#350).** Every DI-resolved `Warp.Worker` component takes its `TimeProvider` as `[FromKeyedServices(DatabaseClock.Key)]`; host-built pieces get it from their host. Only `GetUtcNow` is corrected (local clock + offset measured by the heartbeat, stored as `Server.ClockOffsetMs`); timers stay local. **Measured only while the periodic heartbeat is on** (`HealthCheckInterval != null`). Past `ClockSkewWarningThreshold` (1 s): Warning + `ClockSkewDetected` once per excursion.
  - **The corrected clock never goes back for measurement noise:** a re-measured offset smaller by at most `MaxGradualCorrection` (half of `MaxSampleRoundTrip`, 1 s) is caught up at half speed; a larger offset, or a bigger drop (a real skew), applies at once. Stepping straight to each noisy reading stamped a job's "Processing" row after its "Completed" row (both worker paths). Do not go back to a plain offset swap. Guards: `DatabaseClockTests.GetUtcNow_*Smaller*`, `WorkerExecutionIntegrationTests.GivenTheClockIsMeasuredSmallerWhileAJobRuns_*`.
  - A new server component taking a plain `TimeProvider` fails `DatabaseClockTests.Constructors_EveryDiResolvedServerComponent_TakesTheDatabaseClock`; add only host-built types to its allowlist.
  - `AddWarp`-only processes: `ApplicationHeartbeatHost` writes `LastHeartbeatAt` in ONE `ExecuteUpdate` (database time; local time without a provider).
  - **Tests** that compare a server-stamped time with their own `DateTime.UtcNow` run with `HealthCheckInterval = null` (correction off).
  - **SQLite:** every process is on one host, so the host clock is the database clock. The provider reads `TimeProvider.System` (never the DI `TimeProvider`, which tests fake) and passes it as a parameter; it never uses SQLite's own `now`, whose text form differs from what EF writes.
  - Guards: `ClockSkewIntegrationTests`, `DatabaseClockTests`, `HeartbeatSqlQueryTests`, `ApplicationRegistryTests`.
