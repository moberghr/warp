---
sidebar_position: 6
---

# Releases

## 11.1.0

*2026-12-31*

**The dashboard's job lists can be filtered by queue. No migration and no configuration. `IJobQueryService` gains a method and optional parameters, which matters only to an implementation of your own or a library compiled against 11.0 (see [Upgrading from 11.0](#upgrading-from-110)).**

### Dashboard: filter job lists by queue

- **Enqueued, Scheduled, Processing, Awaiting and Failed can be filtered by queue**, one or several, kept in the URL (`?queue=a&queue=b`). **Filter by queue** opens it, with a count per queue, read when it is opened and not polled. Only the Enqueued filter can use an index; on the other states it reads every job in the state. See [Queue filter](./dashboard/jobs.md#queue-filter).
- **A Queue column** on those lists, when the page's jobs are on several queues or the list is filtered.
- **Links to a queue's enqueued jobs:** a queue's name on Counters › Queues, and **View jobs on these queues** on a worker group of the server page (not on a group that drains only `default`).
- **"Requeue All" and "Delete All" on the Failed list filtered by type** still act on every queue. While a queue filter is on, they say "(every queue)".

### API

- `IJobQueryService.GetQueueCounts(State)` with `QueueCountModel`, `JobModel.Queue`, and an optional `queues` parameter on `GetJobsList`, `GetScheduledJobs`, `GetJobStatesInProcess`, `GetAwaitingJobs` and `GetFailedJobsByType`.

### Upgrading from 11.0

1. **An `IJobQueryService` of your own** (a decorator, a test double) stops compiling until it adds `GetQueueCounts` and the `queues` parameters. Nothing to do for an application that only calls the interface.
2. **Recompile a library that calls `IJobQueryService`.** The new optional parameters change the signatures of the five methods above, so a library compiled against 11.0 fails with `MissingMethodException` when it calls one of them. Its source needs no change, except where a mock sets one of them up.

## 11.0.0

*2026-12-24*

**A major release: it removes public API that Warp no longer uses or that is its own machinery, without an earlier release that warned about it (see [Removed in 11.0](#removed-in-110)). One migration: on every database four additive columns on the recurring-job table, and on SQL Server also the job table's parent index, recreated to carry `Kind`. No configuration is required; the behaviour changes are listed under [Upgrading from 10.1](#upgrading-from-101) with what to do.** Recurring jobs take **a time zone and an end** (a date or a run count), and **no longer catch up after downtime**. A continuation scheduled for later **waits for its time** after its parent releases it. Scheduled activation **works in batches** of `ServerTaskBatchSize`. Captured headers of adapter and endpoint calls are **hidden by name part**, as webhook reads already were. Both worker modes and stale recovery **end a job the same way**, and stale recovery **requeues one job at most three times** by default (`MaxJobRecoveries`) before it ends the job `Failed`. A Skip-mode mutex job requeued by stale recovery **waits for its key** instead of being deleted as a duplicate of its own lost run. Long finished lists in the dashboard are **ordered by creation time**. A webhook delivery that keeps losing its worker **ends `Exhausted`** after its schedule and one resend. The write that ends a job is **retried while the job's lease holds**, a claim that a stopping host interrupts **hands its jobs back**, and a run that stale recovery took over **is cancelled and ends without a write**. On SQL Server, Warp's own contexts **open on a pool of their own**. A handler can ask to **run again after a delay** (`AddRunAgain`), each server **reports unfinished jobs whose type it cannot run**, and cleanup **keeps the finished jobs of a batch or message until it has ended**. `BackgroundServiceShutdownTimeout`, `IServerTask.LockKey` and `IWarpSqlQueries.RenewRunningJobsAsync` are **removed**, the background-service machinery and `IWarpWorkerService` are **internal**, and interface members that had a default implementation **must be implemented** by an implementation of your own; [Upgrading to 11.0](./operations/upgrading-to-11.md) lists them with what to use instead.

**About the migration.** The recurring-job columns are read by every process that registers or schedules a recurring job, so apply the migration before any process of this release starts. The SQL Server index part fails nothing when missing: the dashboard's batch list stays slow on a large table until it is applied.

### The mediator as its own package

- **`Moberg.Warp.Mediator`** holds the in-memory mediator: requests, streams, pipeline behaviors and a scope per send. It depends on the service container's abstractions only, not on Warp.Core or EF Core. Register it with the new public `AddWarpMediator()`. See [Requests](./patterns/requests.md#install).
- **`Moberg.Warp.Core` depends on it**, and `AddWarp` registers the mediator as before. The types keep their namespace, `Warp.Core.Handlers`, and Warp.Core forwards them, so source code needs no change and a library compiled against 10.1 keeps working.
- **The source generator ships in `Moberg.Warp.Mediator`** instead of `Moberg.Warp.Core`. A project that references Warp.Core still gets it, once.
- **`AddWarpMediator(null, typeof(SomeType).Assembly)`** registers the handlers of a library that nothing has used yet. The documentation used to say that the handlers of every referenced assembly are found; only those of assemblies whose code has run are. See [When a library's handlers are found](./operations/multi-project-source-gen.md#when-a-librarys-handlers-are-found).
- **"No handler registered" for a request or stream says what to check**: whether the handler's assembly had been used when `AddWarp` or `AddWarpMediator` ran.
- **Fixed: behaviors ran twice** on a host that calls both `AddWarp` and `AddWarpServer`. Each call added your public pipeline behaviors and message handlers again. They are now added once (see [Upgrading from 10.1](#upgrading-from-101), item 25).
- **Fixed: CS0436** when a host and a library it references both have request handlers. All generated types are now internal.

### Dashboard: large-table reads

- **SQL Server: the batch list and a batch's children read the parent index alone.** It now carries each child's `Kind`. Before, SQL Server joined it to another job index to find each child's kind, so the batch reads grew with the job table, also for a small batch; now they grow with the batch. The gain is largest for the batch list and for small batches on a large job table.
- **PostgreSQL: no change.** The same index with `Kind` included was tried there and left out: the gain was small, some reads were slower, and the index was several times larger.
- **Finished lists longer than 10,000 jobs are ordered by creation time.** Completed, Failed and Deleted, and the Failed list filtered by type, still show the job that finished last first while the list holds up to 10,000 jobs. A longer list shows the newest job first, by creation time, like the other lists, and reads no job history to sort (see [Upgrading from 10.1](#upgrading-from-101), item 22). A list's order therefore changes when it grows past 10,000 jobs and changes back when it shrinks below. Jobs with the same time are ordered by id, so paging through a list that is not changing shows every job once. See [Order of the lists](./dashboard/jobs.md#order-of-the-lists).
- **Other reads of the job table.** A job's spawned jobs on its detail page are looked up within its trace first; a worker's current job is read by kind and state; the home page counts jobs with one grouped count by kind and state; and a state chosen at run time goes to the database as a literal, so SQL Server can use its filtered job indexes for the state lists and counts. The results are the same, with one exception: the `Pending` field of the dashboard's status API is no longer counted on its own and repeats `Created` (see [Upgrading from 10.1](#upgrading-from-101), item 20).

### Migration (11.0)

Generate it with `dotnet ef migrations add <Name>`.

- **Every database:** four columns added to the recurring-job table: `TimeZoneId` (nullable text, up to 100 characters), `EndAt` (nullable time), `MaxRuns` (nullable integer) and `RunCount` (integer, default `0`). Existing definitions read as UTC with no end.
- **SQL Server:** two operations on the job table's parent index (`ParentJobId`, `CurrentState`): `DropIndex`, then `CreateIndex` under the same name, still filtered on `ParentJobId IS NOT NULL`, now with `INCLUDE (Kind)` (the `SqlServer:Include` annotation). The index is somewhat larger; the log written per job barely changes.
- **PostgreSQL and SQLite:** the index part is empty. Their model snapshot gains a `SqlServer:Include` annotation on the parent index, which their providers ignore.

**On a large job table, rebuild it without blocking writes.** EF runs both operations inside the migration's transaction, so the job table stays locked from the drop until the build commits, and the batch reads have no index in between. Either apply the migration in a quiet window, or replace the two operations in the generated migration with:

```csharp
migrationBuilder.RecreateWarpJobIndexesOnline(TargetModel);
```

from `Warp.Provider.SqlServer`. It rebuilds the four partial job indexes from `TargetModel` (names, columns, included columns and filters, so they match your schema and naming convention) in place with `DROP_EXISTING = ON, ONLINE = ON` (Enterprise and Developer editions, Azure SQL Database and Managed Instance; other editions rebuild offline, so use a quiet window there). The parent index gains its `INCLUDE`; the other three are rebuilt unchanged, which costs build time only.

To run it by hand instead, with the default names and no naming convention:

```sql
-- SQL Server
CREATE INDEX [IX_Job_ParentJobId_CurrentState] ON [warp].[Job] ([ParentJobId], [CurrentState]) INCLUDE ([Kind]) WHERE "ParentJobId" IS NOT NULL WITH (DROP_EXISTING = ON, ONLINE = ON);
```

`ONLINE = ON` needs Enterprise or Developer edition, Azure SQL Database or Managed Instance. On other editions remove it (`WITH (DROP_EXISTING = ON)`) and run the statement in a quiet window: writes to the job table wait for the build.

Then keep the generated migration (so the model snapshot matches), but remove from its `Up` only the parent index's two operations (`DropIndex` and `CreateIndex`), and apply it: the four `AddColumn` operations on the recurring-job table must still run, since every process that registers or schedules a recurring job reads those columns. Do not empty `Up` or mark the migration applied. The index build is one command under the migration's command timeout (30 seconds by default): raise it for the run on a large table. A filtered index needs `QUOTED_IDENTIFIER ON` (see the 8.0 upgrade).

### API (additive)

- `WarpJobIndex.IncludedColumns`: the columns Warp's definition of an index carries beside its key on SQL Server, as `WarpJobIndexes.FindPartial` gives them in the model's column names. The SQL Server `RecreateWarpJobIndexesOnline` builds them, whether it is handed a migration's `TargetModel` or `context.Model`.
- `IWarpSqlQueries.RenewRunningJobsAndReportAsync` and `RunningJobRenewal`: the keep-alive renewal, also naming the runs whose row is no longer theirs (#576) in `RunningJobRenewal.NotRenewedRuns`, so two runs of one job are told apart. A provider of your own implements the member (see [Upgrading to 11.0](./operations/upgrading-to-11.md#members-without-a-default-implementation)). Of a run named in `NotRenewedRuns` only `JobId` and `RunId` are read: it is matched to the runs the provider was given by that pair.
- `DashboardStatistics.RunningJobs` (`int?`): the jobs a worker is executing now, pipeline included, summed over the servers' last heartbeats; null while no server reports it.
- `JobGroupModel.DeletedJobs` and `UnifiedJobDetailModel.DeletedJobs` (`int`): a batch's or message's children that ended `Deleted`, beside `CompletedJobs` and `FailedJobs`, so progress can count them as done (see [Dashboard: pages and polling](#dashboard-pages-and-polling)).
- `DashboardStatistics.UnhandledJobTypes`, with `UnhandledJobTypeModel` and `UnhandledJobTypeServerModel`: the job and message types with unfinished jobs that a server cannot run, per server (see [Job types a server cannot run](#job-types-a-server-cannot-run)).
- `BatchPublisherExtensions.StartNew` / `ContinueBatchWith`: the `IBatchPublisher` methods for any sequence of jobs (an array, a LINQ query), so a batch no longer needs a `ToList()` first. The sequence is enumerated once. `IBatchPublisher` itself is unchanged, and a call with a `List<T>` binds to it as before. See [Batches and continuations](./features/batches-and-continuations.md#batches).
- **Run again later** (#561): `opt.AddRunAgain()`, then `IJobContext.RunAgainIn(delay)` in a handler puts the same job back to Scheduled for that time, with `RunAgainCount()` to read and `[RunAgainLimit(n)]` (default 20) to bound it. Not a failure and not a retry: counted as `stats:requeued-run-again`; past the limit the job ends Failed with the new reason `run-again-limit`. Past a `Total` timeout's deadline the job is not run again even when the handler ignores its token: it ends as a timed-out run in the timeout's mode. With a circuit breaker, register `AddCircuitBreaker()` before `AddRunAgain()`: a run that asks to run again, below its limit or at it, then counts no failure and resets no count, and a half-open circuit's probe is handed to the next job (#606); in the other order the breaker reads such a run as a success. New `OutcomeReason` members `RunAgain` and `RunAgainLimitReached`. No migration. See [Run again later](./patterns/jobs.md#run-again-later-poll-until-done).
- `WarpServerConfiguration.MaxJobRecoveries` (`int?`, default 3) and `OutcomeReason.RecoveryLimitReached` (token `recovery-limit`): the limit on crash-recovery requeues of one job. A behaviour change: see [Upgrading from 10.1](#upgrading-from-101), item 13. No migration.
- `IWarpJobRunner` and `JobRunOutcome` (`Warp.Worker.Testing`): run one waiting job from an application's test, through the real worker and pipeline, and get the state its attempt left it in. Registered by `AddWarpServer`; used with `RemoveWarpHostedServices()`; works on SQLite with no container. See [Tests that run one job](./operations/testing-apps.md#tests-that-run-one-job-iwarpjobrunner).
- Documented and now covered by tests on every provider: a batch can continue a **message**, and runs once every handler job of its fan-out has ended. See [When a message's handlers are done](./features/batches-and-continuations.md#when-a-messages-handlers-are-done).

### Recurring jobs: time zone, end, no catch-up

A new `AddOrUpdateRecurringJob` overload takes `RecurringJobOptions`; the three-argument one is unchanged. See [Recurring Jobs](./features/recurring-jobs.md#time-zone-and-an-end).

- **`TimeZone`:** the cron is read in that zone instead of UTC. A time in the hour skipped when the clocks go forward runs at the end of the gap; a time in the hour repeated when they go back runs once.
- **One run at a time.** A recurring job never has two runs alive (`Enqueued`, `Scheduled` or `Processing`). The scheduler now also waits for a run in `Scheduled` (a delayed retry or a limit) and checks every run of the definition, not only the newest; a manual trigger while a run is alive is refused (`RecurringJobRunInProgressException`; the dashboard API answers 409 with the reason), and so is a requeue of one of its runs while another is alive (a bulk requeue skips it and counts it as skipped), also of an old run whose history entry the cleanup removed (a run is known by its job's creation log entry; a run requeued without a history entry gets one again, so the scheduler sees it alive). A run waiting for a delayed retry holds the job, so occurrences that pass the on-time window meanwhile are skipped.
- **Missed runs do not run** (one behaviour, no option). An occurrence the scheduler finds more than twice `RecurringJobSchedulerInterval` late, and never less than one minute, is skipped: one Skipped history entry and one Warning (the recurring job's name and how many runs) stand for the skipped runs of a pass, and the definition runs at its next occurrence. That covers a restart whose first scheduler pass comes later than that, an outage, and an occurrence held back that long behind its still-running previous run. An occurrence picked up on the scheduler's normal cadence, or after the lease moved to another server, still runs. See [After downtime](./features/recurring-jobs.md#after-downtime).
- **At most one run per scheduler pass.** A cron tighter than `RecurringJobSchedulerInterval` (every 5 seconds under the default 15-second pass, say) runs at that interval; the occurrences between passes are not recorded or reported as skipped.
- **`EndAt` and `MaxRuns`:** after the last occurrence before `EndAt`, or after `MaxRuns` scheduled runs, the definition stops by itself: its next execution is cleared. Manual triggers still run it and do not count.
- **Re-registering keeps the schedule's state.** With the same cron and time zone, a pending occurrence stays as it is, so a restart just after a due time still runs it if the first scheduler pass is on time; and the run count is kept, so a definition that reached `MaxRuns` stays ended.
- **`RecurringJobModel`** reports `TimeZone`, `EndAt`, `MaxRuns` and `RunCount`. The list shows ended definitions last on every database.
- **The recurring scheduler does not wait for a timer-task slot**: a pass held behind two long server tasks no longer finds occurrences late.
- **Disabling, enabling or deleting a recurring job while the scheduler fires it is retried.** When a scheduler pass (or a trigger, a requeue of one of its runs, or a registration) changes the definition between the command's read and its save, the command reads the definition again and applies itself once more, up to 3 attempts in all, as a manual trigger already did; it used to end with `DbUpdateConcurrencyException`. The command wins: a disable that overlaps a firing leaves the definition disabled (the run already started still runs). A definition that keeps changing on every attempt still raises the conflict after the third.
- **Requeueing a continuation leaves a finished parent job as it is.** Requeueing a failed continuation (single, bulk or all failed of a type) used to set a parent of kind `Job` back to `Processing`, where nothing ended it again (for a run of a recurring job, that held its definition). Such a parent now keeps its state. A message or batch parent is still reopened, as before, and the Orchestrator ends it again.
- **Dashboard:** the schedule's reading names the zone when it is not UTC; the detail page shows the time zone, the end and the run count; an ended definition reads **Ended**, with the reason.

### Scheduling

- **A continuation scheduled for later waits for its time.** A job scheduled under a parent with `Schedule(job, time, parentJobId)` used to run as soon as the parent released it, whatever its time. Now, when the parent releases it (on completion, or on failure where `ContinuationOptions` allow), a continuation whose time is still ahead (by the database's clock) moves to Scheduled, and scheduled activation enqueues it at its time; one that is already due is enqueued at once, as before. Batch children, routed message children and requeued jobs are unchanged. See [Continuations](./patterns/jobs.md#continuations).
- **Scheduled activation works in batches.** One activation pass enqueues at most `ServerTaskBatchSize` due jobs (default 1,000), the oldest `ScheduleTime` first, on PostgreSQL, SQL Server and SQLite. A pass that activated anything runs again at once, until a pass finds nothing due, so a backlog that falls due together is enqueued as a run of short transactions, each writing its own log rows and waking the workers of its own queues after it commits. A due job that another transaction holds locked is left to a later pass instead of being waited for.
- **`ServerTaskBatchSize` must be at least 1.** `AddWarpServer` refuses a smaller value at startup with a message naming the setting. The same value bounds the message router and the orchestrator.
- **Custom providers:** `IWarpSqlQueries<TContext>.ActivateScheduledJobsAsync` takes a `limit`. The PostgreSQL, SQL Server and SQLite providers implement it; a provider of your own adds the parameter and activates at most that many rows, oldest first.

### Workers: one way to end a job

- **Stale recovery ends a cancelled or deleted job as the worker does.** A job whose worker stopped while a cancel or delete was pending gets the same state, counters and log row the worker writes when its handler is stopped. A deleted one now expires after `JobExpirationTimeout`, like any deleted job, instead of after a fixed day, and its log row is the worker's `Cancelled` row, without a worker id; it used to be a `Deleted` row that named recovery.
- **A failed attempt logs one Warning** with the job id, the exception type and its message, in both worker modes. The dispatcher logged an Error with the stack trace, the single worker an Information line. The stack trace stays on the job's stored log row.
- **Dispatcher mode: an `ObjectDisposedException` before the handler runs on a running host fails the job**, as in single-worker mode. It used to leave the job in Processing until stale recovery. While the host is stopping, a job whose handler never started still goes back to the queue.
- **Dispatcher mode: a failed or requeued job keeps no expiry** from the row it was claimed from.
- **The write that ends a job is retried while the job's lease holds, in both worker modes.** A transient failure of that write (a dropped connection, a command timeout, a deadlock) is retried with a backoff that grows from 50 ms to 2 s, at least three times and then until half of `InvisibilityTimeout` after the job's last keep-alive the worker knows (2.5 minutes by default), so a database outage of up to that length ends the job as its handler did instead of leaving it to crash recovery. Earlier releases retried such a write three times within 350 ms in dispatcher mode, and not at all in single-worker mode. While the server stops, the retries past the third end 5 seconds after the stop. In dispatcher mode, while a write is retrying the group's workers keep finishing jobs until it holds `4 × CompletionBatchSize` unwritten completions (at least 200), then wait for the write, so the group claims no new jobs; a write still failing at its bound is left to crash recovery instead of being split into smaller ones. A failure that is not transient ends the job `Failed` in both modes: in dispatcher mode this is new, since such a completion, once the batch had been split down to it, used to be left `Processing` for crash recovery; it is now written `Failed` with one log row naming the exception type. In dispatcher mode, two runs of one job finished in the same flush (after stale recovery) are written by separate statements, so only the run that holds the row writes log rows and is counted. See [Crash recovery](./operations/crash-recovery.md).
- **A claim that the host's stop interrupts hands back the jobs it took.** A stop ends a claim only while it connects or between two queues' statements, and the claim then returns the jobs it has taken so far; a claim statement that has started, and the read of its rows, runs to its end, so a stop waits for at most one claim statement. Earlier releases could cancel the claim after a statement had committed, and those jobs then waited `InvisibilityTimeout` for crash recovery. In dispatcher mode, jobs not yet handed to a worker go back to `Enqueued`, unless another run already holds them, and the workers of their queues are woken (#613), on this server and, with database push, on the others, so they do not wait out a polling backoff. In single-worker mode the claimed job runs, as one claimed a moment earlier does. On SQLite the claim waits for the write gate under the stop, per queue. For provider authors: `IWarpSqlQueries.ClaimEnqueuedJobsAsync` now documents that a cancelled claim returns the rows it committed and throws `OperationCanceledException` only before its first statement (see [Upgrading from 10.1](#upgrading-from-101), item 17).
- **SQL Server: more lost connections are retried** (#607). The finalizing write's retry, and the startup check that tells an unreachable database from other errors ([Starting without the database](./operations/configuration.md#starting-without-the-database)), now also treat as a lost connection: a server that closes the connection before it answers the login handshake (as a restarting server does), a connect timeout, a session the server ended, and a connection lost under a running statement. A job that ended in such a moment used to be written `Failed`. An untrusted TLS certificate and other configuration errors are still not retried.
- **A retried finalizing write whose earlier commit reached the database is discarded** (#609). When the reply to the write's commit is lost, the retry finds the job already written: the job ends once, as the first write left it, and the retry adds no failed execution, Error log line or error occurrence (in dispatcher mode the flush is not split and its jobs are not written `Failed`). The worker still sends the job's finalized wake, so its parent or continuation does not wait for the Orchestrator's sweep. A dispatcher flush now saves an error occurrence only for a job its statement wrote.
- **A run that stale recovery took over is cancelled and ends without a write (#576).** When stale recovery requeues a job whose worker missed its keep-alives for longer than `InvisibilityTimeout`, and another worker may already run it again, the old worker cancels its handler's `CancellationToken` at its next keep-alive (`CancellationCheckInterval`). It learns this from the keep-alive statement it already sends, so nothing is added to a job's path. The attempt then ends with no write: no state change, no log row, no counter, no error occurrence, no circuit-breaker failure, no retry. A handler that ignores its token runs to its end and then writes nothing either. This early end is best effort: a takeover the worker notices only after its check ends as before, with its write refused because the row belongs to the new run. The log lines and progress the old run's handler wrote since the worker's last log flush are not saved.
- **The running-job monitor watches each run of a job on its own** (#595). A worker group keeps one watch per run (job id and run id), so when the same group claims a job again after stale recovery, the old run is cancelled as above and the new run is renewed as usual. The keep-alive statement returns each renewed row's run id (still one statement, no new column), and the providers report the runs they did not renew in `RunningJobRenewal.NotRenewedRuns`.
- **A handler is built once per attempt.** An attempt whose job row names no handler type (a plain job's first attempt, and a requeue that clears it) resolved its transient handler twice, once to learn its type; a server now remembers each job type's handler class after the first, so only the first attempt of a type in a host builds the extra instance. A handler registered through a factory must therefore always return the same class (see [Upgrading from 10.1](#upgrading-from-101), item 18).
- **A scoped service that throws from `Dispose` no longer skips the worker's bookkeeping.** The meters, the active-job count, the job's trace span and its context are now cleared in a `finally` of their own; the exception still leaves the attempt as before.
- **SQL Server: Warp's own contexts open with `Pool Blocking Period=NeverBlock`** (#588), unless your connection string sets that keyword itself. With SqlClient's default outside Azure SQL, a failed open makes every open on the pool fail at once for a few seconds, also after the database is back, which would end the retried write above early. The server context and the Warp context (the worker, the server tasks, the dashboard's services and Warp's background writers) therefore use a pool of their own beside your DbContext's, so a host can hold more connections to the database than before (see [Upgrading from 10.1](#upgrading-from-101), item 16). A named string (`Name=ConnectionStrings:Warp`) gets the keyword on the string it names; a string Warp cannot read is used as it is. Warp's distributed locks keep your string. See [Connection pooling](./operations/connection-pooling.md).

### Job types a server cannot run

- **Each server with a worker reports unfinished jobs whose type it cannot run** (#571), for example after a job class was renamed or removed. Once after it registers, the server reads the oldest unfinished jobs of each kind and state (at most 5,000 per state, through an index, so the check does not grow with the job table), on its own queues for jobs and on any queue for unrouted messages, and checks their types as the worker does, without creating a handler. It logs one Warning, and a line at the top of the Dashboard page names each type, with the number of jobs ("at least" when a read hit its bound) and the servers that cannot run it. No job is changed and nothing runs on the worker's path. A handler class that still exists but is no longer registered is not reported. A slow or failed read gives up with one Debug line. The report is made at the server's start and stays until that server stops. See [Renamed or removed job types](./operations/crash-recovery.md#renamed-or-removed-job-types).

### Retention

- **Cleanup keeps the finished jobs of a batch or message until it has ended** (#578). A job of a batch or message gets its expiry when it finishes, which can be long before its batch or message ends. Expiration cleanup now keeps such a job while its batch or message is `Awaiting` or `Processing`, both when it expires after `JobExpirationTimeout` and in the `MaxExpirableJobCount` trim; once the batch or message has ended, its jobs expire as before. The trim neither deletes nor counts the jobs it keeps, so a large running batch can keep more rows than the cap. A job whose parent row no longer exists is handled as before. See [Upgrading from 10.1](#upgrading-from-101), item 19.

### Server tasks

- **Counter and error-grouping aggregation delete each drained batch in one statement** (#602). `CounterAggregator` and `ErrorGroupAggregator` sent one delete per row they had folded; now one statement deletes the batch. As before, a pass fails and rolls back if another pass removed a row of its batch, so nothing is counted twice.

### Captured headers and dashboard inputs

- **Captured headers are hidden by name part.** Outbound adapter calls and inbound endpoint calls store a header as `***` when its name is in `RedactedHeaders` or contains one of the new `RedactedHeaderNameParts`, ignoring case, on `WarpAdapterOptions` and `WarpEndpointObservabilityOptions`. The default parts are those webhooks already use: `authorization`, `token`, `secret`, `key`, `password`, `signature`, `cookie` and `credential`. Remove a part to see the headers only it hid (`key`, to see `Idempotency-Key`), or clear the set to hide the listed names only. Rows captured before the upgrade keep what they stored. See [Adapters](./features/adapters.md) and [Endpoint observability](./features/endpoint-observability.md).
- **A webhook attempt's captured response headers** follow the webhook options' `RedactedHeaderNameParts`. Set it in every process that runs webhook attempts as well as where the dashboard runs.
- **An outbound adapter call's request summary** keeps the method, scheme, host, port and path only.
- **Bounds on dashboard API inputs:** a background service's log read returns 1 to 500 rows; bulk delete and bulk requeue take at most 10,000 job ids and answer `400` for more (the dashboard sends one page's selection); a concurrency limit name over 200 characters (the column's length) answers `400`.
- **A message's or batch's child list filters by any job state**, by name, ignoring case, so the Scheduled and Deleted children can be listed too. An unknown state name answers `400`; it used to list every state.
- **The dashboard encodes every id it puts in an API path.**
- **Bridges:** a message whose type the mapper does not know is recorded as one issue per queue, no longer one per type name, the issue's title reads `unknown type <str>`, and the type name, kept in each of the issue's samples, is cut to 128 characters with control characters replaced by `?`. See [Bridges](./features/bridges.md) and [Upgrading from 10.1](#upgrading-from-101), item 21.

### Dashboard: pages and polling

- **Running jobs beside the Processing total** (#560). The Processing total counts the jobs in that state, which includes, for a moment, finished jobs waiting for their worker group's completion batch and jobs prefetched ahead of the workers, so it can be higher than the number of workers. Now each server also reports how many jobs its workers are executing (pipeline included: a job held by a rate limit or semaphore before its handler counts), with its heartbeat, and the Processing page shows their sum as "N running" (`runningJobs` in the status API; null while no server reports it). The delays add up: a change is stored at the next heartbeat (5 seconds by default) and shown at the page's next read (about a second, or 5 seconds with realtime push connected), so up to about 10 seconds at the defaults under push. Nothing is written on the job's path for it: the heartbeat writes one `Statistic` row per server at every beat (one small statement per server per beat, beside the heartbeat's own), and removes it with the server; a failed write never fails the heartbeat and is tried again at the next beat. No migration. See [Jobs](./dashboard/jobs.md).
- **The dashboard keeps the newest status when reads overlap.** A `/status` answer to a request older than the status on screen (a pushed snapshot included) is dropped, so the totals and the running count no longer step back until the next read.
- **A job list page visited before loads like a new one.** Paging back to a page seen in the last few minutes used to show its old rows as current, then replace them; on a list being worked through, those could be jobs that had already run. Now the rows on screen stay dimmed until the page's own answer arrives, and a list opened again starts from placeholder rows. Updates to the page on screen (push, the countdown poll) still replace it in place.
- **One duration format on every page:** `850ms`, `3.4s`, `2m 5s`, `1h 3m`. The deploy verdict's reason in the API uses it too: `observed 2.5s vs target 2.0s` where it read `observed 2500 ms vs target 2000 ms`. Its numeric fields are unchanged.
- **Polling only what is live.** A job's page follows handler output and progress only while the job runs, and re-reads every 5 seconds while it is queued, to see it start. A finished batch or message refreshes its child counts every 30 seconds instead of on every finished job. The services pages refresh every 5 seconds; the Failed list's counts by type and the webhook figures every 30 seconds instead of on every push. The realtime client loads only when realtime push is on.
- **A browser that has signed in keeps its own attempt count** at the built-in login. A successful sign-in sets a second cookie, `.Warp.Login` (30 days, renewed at every sign-in, kept when signing out); attempts from browsers that signed in as a username within 30 days are counted together, with the same limits, apart from everyone else's and not by address. A browser that has never signed in is counted as before. Nothing to configure. Instances that do not share their Data Protection key ring do not recognise each other's cookie. See [Login throttling](./operations/dashboard-auth.md#login-throttling).
- **Batch and message progress counts deleted children as done.** A child that ended `Deleted` (a cancelled one, say) is settled, as the Orchestrator counts it, so the batch list and a batch's or message's page count it with the completed and failed ones, and an ended batch reads 100%. Deleted children have a grey segment of their own beside the green and red ones. On the detail page, once the child counts have loaded (an empty answer meaning no children), a state missing from them counts as 0, so the done count no longer mixes the two reads and never exceeds the total.
- **Display:** an SLO's window and fast-burn window and a worker group's polling interval read as configured intervals (`6h`, `30m`, `1s`); a recurring job link whose id is not valid URL-safe base64, or decodes to an empty name, shows "Unable to load recurring job", like one that names no definition; the background service detail labels the definition's time "Last registered" (it read "Last seen"); background-service log times are shown in local time; SLO, jobs-by-type and application dates use the dashboard's date format; generic type names on the sagas and background-services pages show their type arguments; an acknowledged SLO's budget bar is grey; Enable, Disable and Delete on a recurring job's page show an error when they fail, and are disabled while one of them runs (#606); acknowledging an SLO on its page refreshes the SLO list and the health card; the Counters page files adapter operations and groups whose names contain `:` under their adapter instead of under "other"; a background service's log shows each row once when two reads overlap; configured intervals (a server task's interval, Retry delays, a webhook's retry schedule) share one format, which extensions can use through `window.Warp.format`.

### Documentation

- **[Batches and continuations](./features/batches-and-continuations.md)** is a page of its own, including a batch that continues a message.
- **`ScheduledActivationInterval`** is described as the bound on when scheduled work becomes eligible, not when it starts. See [Configuration](./operations/configuration.md#server-configuration-warpserverconfiguration).
- **`PrefetchCount`** is described as an opt-in throughput setting for many short jobs, with its costs: a prefetched job is `Processing` on the server that claimed it, waits behind that server's running jobs while another server may be idle, and waits for crash recovery if that server stops. It stays off by default. See [Dispatcher Mode](./operations/configuration.md#dispatcher-mode).

### Packaging and CI

- **Docs website (contributors only):** `website/package.json` requires Node `^20.19.0 || >=22.12.0` (it was `>=20.19`): the search plugin loads ES-module-only packages through `require()`, which Node 21 and 22.0 to 22.11 refuse. `parse5` is overridden to 8.1.1; the built site is unchanged.
- **Demo AppHost:** the transitive `YamlDotNet` is pinned to 18.1.2.
- **Tests and CI only:** a fault suite that stops real worker processes (PostgreSQL and SQL Server), a one-process run of the whole suite kept under EF's provider cap, the mutation test project on every run, a command allowance for the long-running jobs performance gate, and steadier timing tests. No package changes.

### Removed in 11.0

No 10.x release marked these `[Obsolete]`: 11.0 removes them without a release that warned first. [Upgrading to 11.0](./operations/upgrading-to-11.md) says what to use instead.

- **Removed:** `WarpConfiguration.BackgroundServiceShutdownTimeout` (it never had an effect: a stopping host waits for a background service as long as `HostOptions.ShutdownTimeout` allows), `IServerTask.LockKey` (only null or not null was read), `IWarpSqlQueries<TContext>.RenewRunningJobsAsync` and `RenewRunningJobsWithModeAsync` (Warp no longer called them; `RenewRunningJobsAndReportAsync` is the same statement).
- **New: `IServerTask.ClusterWide`**, which takes `LockKey`'s place, with no default: `true` for a task one server at a time runs for the cluster, `false` for one every server runs for itself.
- **Internal:** `IBackgroundServiceLogStore`, `IBackgroundServiceStateService`, `RegistrationOutcome`, `IBackgroundServiceLeaseCoordinator`, `IBackgroundServiceLogCollector` and `IWarpWorkerService`.
- **No default implementation any more** (an implementation of your own must implement them): `IJobCommandService.CancelJob`, `IJobQueryService.GetJobsByType(BaseListRequest, JobListFilter)`, `IWebhookCommandService.Redeliver(Guid, WebhookRedeliveryOptions, CancellationToken)`, `Cancel`, `CancelGroup` and `ProbeEndpoint`, and `IDispatcherWake.Signal(string?)`. The members new in this release, `IServerTask.ClusterWide`, `IRecurringJobPublisher`'s overload with `RecurringJobOptions` and `IWarpSqlQueries<TContext>.RenewRunningJobsAndReportAsync`, have none either.

### Upgrading from 10.1

Apply the [migration](#migration-110) before any process of 11.0 starts. Then check these:

1. **`ServerTaskBatchSize` below 1** now stops `AddWarpServer` at startup. Set it to 1 or more, or remove it for the default.
2. **A provider of your own: `ActivateScheduledJobsAsync` takes a `limit`.** This is a source break for a provider written outside Warp, and nothing for an application that uses the PostgreSQL, SQL Server or SQLite provider. Such a provider implementing `IWarpSqlQueries<TContext>` adds the parameter and activates at most that many rows, oldest `ScheduleTime` first.
3. **A continuation scheduled for later under a parent** now runs at its time, not when the parent releases it. If it relied on running at once, schedule it for now or enqueue it as a plain continuation.
4. **Captured headers:** removing a name from `RedactedHeaders` no longer shows a header whose name contains a default part. To show it, remove that part from `RedactedHeaderNameParts` too.
5. **Code that reads the deploy verdict's reason text** sees the new duration format; read the numeric fields instead of parsing the text.
6. **Log filters or alerts on failed attempts** see one Warning in both worker modes, without the stack trace.
7. **Handlers of a job that stale recovery took back are cancelled** (#576). A handler that used to run to its end beside the job's new attempt now sees its `CancellationToken` cancelled, as for a user's cancel, while the job itself is the new attempt's. A handler that must finish what it started once begun should ignore its token or make its work idempotent, as for any requeued job. A provider of your own implementing `IWarpSqlQueries<TContext>` implements the new `RenewRunningJobsAndReportAsync` (item 23).
8. **Code that names a removed or internal member stops compiling** (see [Removed in 11.0](#removed-in-110)). `BackgroundServiceShutdownTimeout`: delete the setting, it never had an effect; set `HostOptions.ShutdownTimeout` for a longer drain. Background-service internals and `IWarpWorkerService`: register services with `opt.AddBackgroundService<T>()`, read their state through `IBackgroundServiceQueryService`, configure workers through `AddWarpServer` and `AddWorkerGroup`. There was no warning release before this one.
9. **A recurring job no longer catches up after downtime.** A recurring job that was not registered again at startup used to run once, when a server came back, for the occurrences it missed; it now waits for its next time. This applies to existing definitions, and there is no option to bring the catch-up back. An occurrence found up to twice `RecurringJobSchedulerInterval` late, and never less than one minute, still runs; a single-server deploy that brings the first scheduler pass later than that past a daily job's time means it does not run that day. A recurring job that must run after an outage can check what it missed when it next runs.
10. **Triggering a recurring job while a run of it is alive is refused.** `IRecurringJobService.TriggerRecurringJob` throws `RecurringJobRunInProgressException` and creates no job, and `POST {prefix}/api/recurring/{id}/trigger` answers **409** with the reason instead of 200. Code that triggers on a timer of its own catches the exception, and a client of the API handles the 409. A run waiting for a delayed retry now also holds the definition, so the scheduler starts no next run until it ends.
11. **Recurring jobs with a time zone, an end date or a run limit wait for every server.** During a rolling upgrade a server still on the earlier version can take the recurring scheduler, and it does not know `TimeZone`, `EndAt` or `MaxRuns` (nor the one-run-at-a-time check): it would compute such a definition's next run in UTC and keep running it past its end. Register definitions with `RecurringJobOptions` only once every server runs this release. The rest of this release's recurring-job behaviour needs every server on it too, with or without options: a server on the earlier version that takes the scheduler still catches up after downtime and starts a run while the previous one waits in `Scheduled`, so missed runs are skipped and one run at a time holds only once every server that can run the scheduler is upgraded. An implementation of `IRecurringJobPublisher` of your own implements the new overload (item 23).
12. **Requeueing a run of a recurring job while another run of it is alive is refused.** `IJobCommandService.RequeueJob` throws `RecurringJobRunInProgressException` and leaves the job as it was, and `POST {prefix}/api/jobs/{jobId}/requeue` answers **409** with the reason instead of 200. `BulkRequeueJobs` and `RequeueFailedJobsByType` skip such runs and count them in `Skipped` (they never leave two runs of one recurring job alive at once), so a bulk result can report skipped jobs that are still `Failed`. A client of the API handles the 409. During a rolling upgrade a dashboard process still on the earlier version requeues without the check.
13. **Crash recovery requeues one job at most `MaxJobRecoveries` times (default 3)** (#577). A job whose worker stopped renewing its keep-alive was requeued by recovery without limit; now, with the default, recovery requeues it three times and the fourth lost run ends it `Failed` with the new reason `recovery-limit` (`stats:failed-recovery-limit`), kept until you requeue or delete it. A manual requeue starts the count again; retries and hand-backs at shutdown do not count. To keep the earlier behaviour set `MaxJobRecoveries = null`; a value below 1 stops `AddWarpServer` at startup. While servers of 10.1 run beside this release, a pass run by a 10.1 server still requeues without limit. See [Recovery limit](./operations/crash-recovery.md#recovery-limit).
14. **A webhook delivery whose attempts keep losing their worker now ends `Exhausted`.** Once a delivery has started its schedule's attempts plus one resend, the next run of its executor sends nothing and ends it `Exhausted`, with the exhaustion callback and notification; before, such a delivery was sent again each time its executor was recovered. With the default schedule that is at most six sends. It is never parked and leaves the endpoint's health as it was. Nothing to configure; redeliver such a delivery once its cause is fixed. During a rolling upgrade an executor on a server still on the earlier version sends it again.
15. **A Skip-mode `[Mutex]` or `[Semaphore]` job requeued by crash recovery is no longer deleted when its key is still held** (#585). A worker that stops responding without closing its database session (frozen, or cut off from the database) keeps the job's key, and the recovered attempt was deleted as a duplicate of its own earlier run. Now such an attempt is rescheduled 30 seconds later (never past the end of its wait), again and again, until it gets the key and runs, or until `InvisibilityTimeout × MaxJobRecoveries` after the recovery (15 minutes with the defaults), when it ends `Failed` with the reason `recovery-limit`. With `MaxJobRecoveries = null` it waits as long as the key is held. Each reschedule writes one `Scheduled` log row, as each Wait-mode refusal writes one row, and counts under `stats:requeued-concurrency`; it does not count as a recovery. A recovered job refused because another job holds the key waits too, where it was deleted before: the two cases cannot be told apart. Recovery records this in the job's metadata (`WarpRecoveredAt`, `WarpRecoveryWaitUntil`); an attempt that gets the key, or a manual requeue, removes it. While servers of 10.1 run beside this release, a job recovered by a 10.1 server is deleted as before. See [After crash recovery](./features/mutex.md#after-crash-recovery).
16. **SQL Server: Warp's own contexts use a connection pool of their own** (#588). They open on your DbContext's connection string with `Pool Blocking Period=NeverBlock` added, which SqlClient keeps as a separate pool, so a process can hold up to twice `Max Pool Size` connections (your DbContext's pool and Warp's), where both shared one before. Check the database's connection limit (and any limit per login) against the number of processes times both pools; lower `Max Pool Size` in the string if needed. To keep the single pool, set `Pool Blocking Period` in your connection string yourself (any value): Warp then uses the string as it is.
17. **A provider of your own: a cancelled claim returns what it committed** (#589). This is a contract change for a provider written outside Warp (its code compiles unchanged), and nothing for an application that uses the PostgreSQL, SQL Server or SQLite provider. The workers pass the host's stopping token to `IWarpSqlQueries<TContext>.ClaimEnqueuedJobsAsync`. Check the token only while connecting and between two queues' statements, run each statement and the read of its rows without it, and on a stop return the rows claimed so far; throw `OperationCanceledException` only before the first statement. A claim that throws after rows were committed leaves those jobs `Processing` until crash recovery, as before. `RenewRunningJobsAndReportAsync` sets `RunningJobRenewal.NotRenewedRuns` (`required`), naming each run you were given and did not renew, so the running-job monitor tells two runs of one job apart (#595); only its `JobId` and `RunId` are read.
18. **A handler registered through a factory must always return the same class for a job type** (#579). A server learns which class handles a job type from the first handler it resolves for that type and keeps it for the life of the host. A factory that returns different classes for one job type is not supported.
19. **A batch or message that lost every one of its jobs to cleanup before the upgrade stays `Processing`** (#578): cleanup keeps such jobs from now on, but Warp does not end a parent whose jobs are already gone. If a continuation of kind job waits on it, deleting that continuation (`DeleteJob`, or `CancelBatch` on the batch) lets the Orchestrator end it at its next pass, `Deleted`, or `Completed` under `OnAnyFinishedState`; the continuation itself does not run. With a continuation batch, or none, nothing ends it, and it holds nothing but its own row.
20. **The `Pending` field of the dashboard's status API repeats `Created`**: the jobs enqueued and due. Through 10.1 it counted every job whose schedule time had passed, in any state, a number no page showed. That number is no longer given; a client that read `Pending` reads the per-state fields (`Created`, `Scheduled`, `Processing` and the others) instead.
21. **Bridge messages of an unknown type are one issue per queue.** An issue for such a message used to be opened per queue and type name; now every unknown type on a queue folds into one issue, its title reads `unknown type <str>`, and each sample keeps the type name. An existing per-type issue stops growing, and the first unknown-type message after the upgrade opens the queue's issue. Resolve or ignore the old per-type issues by hand. While servers of 10.1 run beside this release, a message they receive still goes to its per-type issue.
22. **Finished lists longer than 10,000 jobs are ordered by creation time.** The Completed, Failed and Deleted lists, and the Failed list filtered by type, show the job that finished last first only while the list holds up to 10,000 jobs; a longer list shows the newest job first by creation time, and switches back when it shrinks below. Code that reads these lists through the dashboard API and relied on finish order sees the same switch. See [Order of the lists](./dashboard/jobs.md#order-of-the-lists).
23. **An implementation of your own of a Warp interface must implement the members listed below** (a decorator, a test double, a provider of your own). They no longer have a default implementation: `IJobCommandService.CancelJob`, `IJobQueryService.GetJobsByType(BaseListRequest, JobListFilter)`, `IWebhookCommandService.Redeliver(Guid, WebhookRedeliveryOptions, CancellationToken)`, `Cancel`, `CancelGroup`, `ProbeEndpoint` and `IDispatcherWake.Signal(string?)`; nor do the new `IRecurringJobPublisher` overload with `RecurringJobOptions` and `IWarpSqlQueries<TContext>.RenewRunningJobsAndReportAsync`. Such an implementation stops compiling until it implements them; an application that only calls these members is not affected. A provider of your own also deletes `RenewRunningJobsAsync` and `RenewRunningJobsWithModeAsync`, and builds `RunningJobRenewal(Cancellations, NotRenewedRuns)`. See [Upgrading to 11.0](./operations/upgrading-to-11.md#members-without-a-default-implementation).
24. **A server task of your own: `LockKey` is gone and `ClusterWide` decides, with no default.** The task stops compiling until it states it: `true` where `LockKey` returned a key (one server at a time runs it for the cluster, as before), `false` where it returned `null` (every server runs it for itself).
25. **Your pipeline behaviors now run once** on a host that calls both `AddWarp` and `AddWarpServer`; they ran twice. Check anything that counted on it, such as a behavior that counts or measures: its numbers halve on such a host.
26. **Code that calls the generated `AddWarpMediator()`** (usually a test that builds its own `ServiceCollection`) now needs `using Warp.Core.Handlers;` and calls the public method, which registers the handlers of every assembly whose code has run, not only its own. See [Upgrading to 11.0](./operations/upgrading-to-11.md#generated-code).
27. **Rolling upgrade, rare: a generic job closed over a mediator type**, such as `Envelope<Unit>`. An 11.0 server stores its type name with the new assembly name, which a 10.x server cannot find, so that job fails if a 10.x server claims it. Jobs stored by 10.x run on 11.0. If you have such a job type, upgrade every server before publishing it from 11.0.
28. **`IMediator` is registered once.** An `IMediator` of your own, such as a decorator, registered between `AddWarp` and `AddWarpServer` now stays the one that is resolved; the second call used to replace it.

## 10.1.0

*2026-12-19*

**Tighter defaults for the dashboard, webhooks and browser ingest. One migration, additive (a nullable column), to apply before any process of this release starts; no API removed; six behaviour changes are listed under [Upgrading](#upgrading) with what to do.** A dashboard mapped without a gate now **warns once and checks the host name on loopback connections**. Webhook reads **hide more headers and the URL's query string**, and the header lists are configurable. The browser ingest **counts a caller by network block** and **limits how many new browser issues open per minute**. Every recorded value is **cut to the length its column holds**. A job row is checked to **name a job or message type before its payload is read**. A job issue's **recent occurrences link to the jobs that hit it**.

### Dashboard: an open dashboard says so

`app.MapWarpDashboard("/warp")` with no gate is still open, as before. What changes is what an open dashboard does. See [Dashboard Auth](./operations/dashboard-auth.md).

- **One warning.** Outside the Development environment, a dashboard with no authorization policy, no built-in login and no fallback policy logs one warning that names the ways to gate it. It appears at the application's first request. A dashboard that is open on purpose says so and the warning stops: `app.MapWarpDashboard("/warp").AllowAnonymous();`
- **Host names on loopback.** A dashboard without a gate answers a request that arrives over loopback only when it names `localhost`, an address in `127.0.0.0/8` or `[::1]`; any other host name gets `403`. Names listed in ASP.NET Core's `AllowedHosts` setting pass too. A gated dashboard is not checked, and neither are requests from other machines.
- **`RequireLocalRequests()` and the built-in login both apply.** Together they used to leave only the loopback check. A local caller now signs in, and a remote caller gets `403`, on the login endpoints too.
- **`RequireLocalRequests()` behind forwarded headers.** When `UseForwardedHeaders()` replaces the remote address, the request counts as local only if the connection it arrived on was loopback as well.
- **Response headers.** Every response under the dashboard's prefix carries `X-Content-Type-Options: nosniff`, and the shell carries `X-Frame-Options: SAMEORIGIN`. Both are added only when the application has not set the header itself.
- **The live connection closes when the login expires**, instead of staying open until the page reloads.
- **Docs** now say plainly that the default is open and that the dashboard has no roles: whoever can open it can do everything it offers.

### Webhooks: what a read shows

See [What a read hides](./features/webhooks.md#what-a-read-hides).

- **More headers are shown as `***`.** Besides the five fixed names (`Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`), a stored header is hidden when its name contains `authorization`, `token`, `secret`, `key`, `password`, `signature`, `cookie` or `credential`, ignoring case. `X-Auth-Token`, `Api-Key` and `Ocp-Apim-Subscription-Key` are hidden without being listed.
- **Both lists are configurable:** `w.RedactedHeaders` (exact names) and `w.RedactedHeaderNameParts` (name fragments) in `AddWebhooks`. Set them in the process that serves the dashboard.
- **URLs keep scheme, host, port and path.** User-info, the query string and the fragment are shown as `***` in the deliveries list, the delivery detail, the endpoint groups and the attempts' call records. A token in the path itself stays visible; give such a receiver a `GroupName`.
- **A delivery without a `GroupName` is grouped by its masked URL**, so URLs that differ only in the query string are one endpoint. Filtering by that key and **Cancel all** act on every delivery of the endpoint. The stored URL is still accepted as a key.
- **Only reads change.** Every attempt sends the stored URL and header values unchanged.
- **`SendAsync` checks header text.** An `EventId` or a header value with a control character (a tab is allowed), or a header name that is not an HTTP token, throws `ArgumentException`. The message names the header, never its value.
- **The "delivery exhausted" notification** names the receiver by its group or host, not by its full URL.
- **Docs:** the signing secret, headers, URL and payload are stored as plain text, and what to do if that matters; and a recommendation to give webhooks [their own queue and worker group](./features/webhooks.md) when the receivers are not yours.

### Client observability: limits on the ingest

See [Limits](./features/client-observability.md#limits).

- **A caller is a network block.** The per-minute request limit counted each exact IP address. An IPv4 address still counts whole; an IPv6 address now counts by its `/64`, and an IPv4 address written as IPv6 counts as the IPv4 address.
- **A full caller table refuses nobody.** Up to 100,000 callers are tracked. When the table was full, a new caller was refused; now the callers seen least recently are forgotten.
- **New browser issues per minute.** At most `MaxNewClientIssuesPerMinute` (default 10, `0` = no limit) new client issues open in a minute, for all frontend applications together, per server running the grouping. The rest of that minute's new errors fold into `{other}` without taking a place, and their next occurrence after the minute opens the issue. A burst of new error names therefore fills `MaxDistinctErrorGroups` slowly, not at once. Server-side issues are not limited.
- **Folded errors are counted.** Occurrences folded into `{other}` by either limit appear on the **System** counters page as `warpsys:records-dropped:issues`, and the aggregator logs one warning per pass.

### Issues: recent occurrences link to their jobs

- **Each recent occurrence of a job issue links to its job.** A failed attempt's error occurrence now records the job's id, and the issue keeps it with the occurrence in its recent-occurrences list, which shows a **job →** link beside the trace link. Only those occurrences are linked: the last 10 at most. Occurrences of other sources, and ones recorded before this release, have no job link. See [Error grouping](./features/error-grouping.md).
- **"View affected jobs" is now "View jobs of this type"**, which is what it always opened: every job of the issue's culprit type, in any state.
- Nothing is added to a job's execution: the id is one more column on the occurrence row the worker already writes when an attempt fails.

### Recorded values fit their columns

- **Browser ingest:** every stored field is cut to its column's length (the message to 4,096 characters). An over-long value used to fail the batch it was saved in.
- **Endpoint observability:** user agent, session, client address, user, group and exception type are cut to their columns. A request with an over-long `User-Agent` used to lose its row.
- **Job failure logs** keep at most 4,096 characters of the message and 16,384 of the exception text.
- **Per-name counter keys** keep the name to 400 characters, so a long error name no longer overflows the key column on SQL Server.

### Dashboard

- **One count per job state.** The nav bar, the Jobs sidebar and a job list show the same count for a state. They could show two different numbers, taken at two moments; now whichever answer is newest sets the count everywhere, and a list whose rows are older than it reloads its page.
- **Failure messages keep their line breaks.** A job's history keeps the line breaks of a failure message, wraps long names inside the card, and shortens a long message and stack trace behind **Show more** / **Expand**. The background service and saga pages do the same.
- **A hint beside the Processing total** says why it can briefly be higher than the number of workers: a finished job stays Processing until its worker group writes its completion batch.

### Workers: collect after a burst

- **`CollectWhenIdleAfter`** (off by default): a server that has run jobs and then has had none running for that long runs one full, compacting garbage collection that asks the runtime to give memory back, then nothing more until jobs run again. Every worker group, both worker modes; never on a server without a worker. The collection pauses the whole process, so it suits a dedicated worker service. Each collection's heap and committed sizes, before and after, go to one Information log line and one server task log row (`IdleCollection`); nothing is recorded for the checks in between. See [Collecting when idle](./operations/memory.md#collecting-when-idle).

### Fixes

- **A job row must name a job or message type.** The worker resolved the stored type name and read the payload into it before checking what the type was. A name now resolves only to a type implementing `IJob` or `IMessage`, and a handler name only to a handler class; anything else fails as "Unknown type" / "Unknown handler type", as a name that does not exist always did, and the payload is not read. The check is cached with the lookup, so it adds no work per job.
- **Dashboard job search by type:** a `]` in the search text could turn the pattern into one that starts with a wildcard and scans the table. Brackets are now escaped, in the saga key search too.
- **Outbound adapters:** a URL path segment of 24 or more letters and digits (both present) collapses to `{id}` in the operation name, like numeric and GUID segments. Operation names for such URLs change once; see Upgrading.

### Packaging and CI

- A `nuget.config` in the repository restores from nuget.org only.
- The workflows run with a read-only token by default, each job naming what it needs; actions are pinned to commits and updated by Dependabot; a release runs only from a version tag on `main`.

### Migration (10.1)

**Additive.** Generate it with `dotnet ef migrations add <Name>` and apply it before any process of this release starts: a server of this release writes the new column when a job fails and fails that write without it.

- A nullable `JobId` column (`Guid`) on the error occurrence table (`ErrorOccurrence`). No index, no backfill.

The table is a short-lived queue: the error grouping task empties it every minute by default, so it holds few rows. Adding a nullable column without a default changes only the catalog on PostgreSQL, SQL Server and SQLite and rewrites no rows. It takes a short exclusive lock on the table, so writes to it (the completions of failing jobs among them) wait until the migration commits.

During a rolling upgrade a server of 10.0 writes no job id (the column stays null and the occurrence shows no job link), and a 10.0 server that runs the grouping task keeps the occurrences it folds without one, and drops the job ids of the issue's earlier occurrences when it rewrites the list. Nothing fails either way; the links come back with the next occurrences folded by a 10.1 server.

### Upgrading

One migration, and no configuration is required.

**Apply the [migration](#migration-101)** before any process of 10.1 starts. Then check these six:

1. **A dashboard without a gate behind a same-machine proxy that keeps the public host name** (or reached through Aspire or a forwarded container port under a custom name) now gets `403`. List the name in `AllowedHosts`, or gate the dashboard.
2. **A dashboard without a gate outside Development** logs a warning at the first request. Gate it, or add `.AllowAnonymous()` if it is open on purpose.
3. **`RequireLocalRequests()` with `AddBuiltInLogin`** now asks a local caller to sign in.
4. **Code that reads `IWebhookQueryService`** (`GetDeliveries`, `GetDeliveryDetail`, the endpoint groups) gets the masked URL and more masked headers, and an ungrouped endpoint's key is its masked URL. Code that compared those values with the stored ones must compare the masked form; the stored URL still works as a filter or cancel key.
5. **`IWebhookDispatcher.SendAsync`** throws `ArgumentException` for an event id or header value with a control character. Remove line breaks from such values before sending.
6. **Outbound adapter operation names** for URLs with a long token segment change to the `{id}` form, so their metric series and call-log groups start anew under the new name.

## 10.0.0

*2026-12-17*

**Breaking changes, listed under [Upgrading](#upgrading-1) with what to do.** Warp's dashboard services, admin managers and background writers **need a Warp provider** (`UsePostgreSql()`, `UseSqlServer()` or `UseSqlite()`): they always run on Warp's own context and never fall back to yours. Warp's **implementation classes are internal** and the public classes not meant to be derived from are sealed: an application uses the interfaces it injects. **No rolling deploy from 7.7:** every server must be on 8.0 or later first. **Cancel and Delete are two actions** on a running job, and a cancelled attempt is never retried, whatever the handler throws. **A frontend needs one line and a script tag**, with no ingest key, has a card on the Applications page and a page of its own, and secrets in its URLs can be kept out of what is stored. **Work that ends while a server stops** is recorded instead of being lost, run twice or written as a failure: a job the server took but never started goes back to the queue. Many fixes to the circuit breaker, cancellation, recurring jobs, database push and webhooks. **One migration**, additive, to apply before any process of this release starts.

### Breaking: Warp's services need a Warp provider

The dashboard's query and command services (`IJobQueryService`, `IJobCommandService` and the rest), the admin managers (`IConcurrencyLimitManager`, `IRateLimitManager`) and Warp's background writers (call logs, custom metrics, the application heartbeat, the SLO and board seeders) always run on Warp's own context, never on yours. Only a Warp provider (`UsePostgreSql()`, `UseSqlServer()` or `UseSqlite()`) that runs on your context's database opens it. Without one they used to run on your context; now they fail at first use with one error that names the three providers. Publishing does not need a provider. See [Testing apps that use Warp](./operations/testing-apps.md).

- **A process with `AddWarp` and no Warp provider:** publishing (`IPublisher`, `IBatchPublisher`, `IPublisherFactory`, `IRecurringJobPublisher`, `IWebhookDispatcher`) works as before and the process starts. If it also uses a service above, add the provider for your database. With `ApplicationName` set it fails at startup (the application heartbeat registers the instance then), and with `AddMetrics` its metric flushes fail.
- **A dashboard-only process** (`AddWarp` with `MapWarpDashboard`, no server) needs the provider for its database: the dashboard reads and writes on Warp's own context. Without one its data requests fail with the provider error.
- **An application's tests on EF Core in-memory** (or any provider other than the one `Program.cs` registers for Warp): publishing works, and you can read the staged jobs back from your context. A test that reads or changes jobs through Warp's services runs your context on SQLite in memory with `opt.UseSqlite()` registered, set up once in the test base ([how](./operations/testing-apps.md#tests-that-use-warps-services-sqlite-in-memory)).
- **An application that sets its database provider in `OnConfiguring`** works with a Warp provider registered: Warp reads the connection from a context it builds once.
- **Your context's interceptors, warnings configuration and retry strategy do not apply to Warp's reads and writes.** The dashboard services take your context's command timeout.
- **One database per host:** Warp's own context uses the database its provider resolves once from your context's options. A context that picks its database per scope (a database per tenant) is not supported for Warp's services; the outbox (`IPublisher` on your context) still follows the scope.
- Deployments that register a Warp provider and run your context on its database: no change.

### Breaking: Warp's implementation classes are internal

An application uses Warp through the interfaces it injects, the builders, options, attributes, requests and models; the classes behind them are no longer public. Code that named one of them must use what replaces it:

- **Services** (`JobQueryService<TContext>`, `JobCommandService<TContext>`, `RecurringJobService<TContext>`, `Publisher<TContext>`, `BatchPublisher<TContext>`, `RecurringJobPublisher<TContext>`, the dashboard query and command services, `ConcurrencyLimitManager<TContext>`, `RateLimitManager<TContext>`, the saga, webhook, SLO and metric services, `SagaStore<TContext>`): inject the interface from DI (`IJobQueryService`, `IJobCommandService`, `IRecurringJobService`, `IPublisher`, `IBatchPublisher`, `IRecurringJobPublisher`, `IConcurrencyLimitManager`, `IRateLimitManager`, `ISagaStore`, ...). The scoped `IPublisher` / `IBatchPublisher` publish on the scope's `TContext`, so inject them only when the application writes on that context. To publish on a context of your own (one from `IDbContextFactory`, say), get the publisher from `IPublisherFactory<TContext>`: `Create(db)` returns an `IPublisher` and `CreateBatch(db)` an `IBatchPublisher` bound to `db`, so the jobs commit with your writes ([outbox pattern](./features/outbox-pattern.md#contexts-from-idbcontextfactory)). Constructing `Publisher<TContext>` or `BatchPublisher<TContext>` directly, which earlier versions allowed, no longer compiles; building any of the other services on your own `DbContext` was never supported and is no longer possible.
- **Pipeline behaviors** (`RetryPipelineBehavior`, `TimeoutPipelineBehavior`, `ConcurrencyPipelineBehavior`, `RateLimitPipelineBehavior`, `CircuitBreakerPipelineBehavior`, `TimeoutPublishBehavior`, `NoRestartPublishBehavior`): register them with `opt.AddRetry()`, `opt.AddTimeout()`, `opt.AddConcurrency()`, `opt.AddRateLimit()`, `opt.AddCircuitBreaker()`, `opt.AddNoRestart()`.
- **Server hosts and tasks** in `Warp.Worker` (`Heartbeat`, `Orchestrator`, `MessageRouter` and the other server tasks, `ServerTaskHost`, `WarpWorker`, `WarpDispatcher`, `PauseStateHolder`, ...): `AddWarpServer` registers them; configure them through `WarpServerBuilder`. `IServerTask` stays public for tasks of your own.
- **Dashboard and worker internals** (`WarpEndpoints`, `WarpAddonsInfo`, the dashboard's concurrency and rate-limit request records, `DashboardBroadcaster`, `WarpDashboardHub`, `DashboardConnectionCounter`, `WarpWorkerService`, `WarpCounterBuffer`): `MapWarpDashboard`, `AddDashboardPush` and `AddWarpServer` set them up.
- **Diagnostics and wire types:**
  - `JobLoggerProvider`: `AddFilter<JobLoggerProvider>(...)` no longer compiles. Filter by the provider's full name instead, in configuration (`"Logging": { "Warp.Core.Logging.JobLoggerProvider": { "LogLevel": { "Default": "Information" } } }`) or in code (`services.Configure<LoggerFilterOptions>(o => o.Rules.Add(new LoggerFilterRule("Warp.Core.Logging.JobLoggerProvider", null, LogLevel.Information, null)))`).
  - `StandardWebhooksSigner`: the default signer is still used when you configure none. A custom signer implements `IWebhookSigner` itself; it can no longer delegate to the standard one.
  - `BridgeMetadataKeys`: read the job metadata keys by their names: `WarpSourceKind`, `WarpSourceAddress`, `WarpSourceMessageId`, `WarpSourceSentAt`, `WarpSourceAttempt`, `WarpSourceSenderJobId`, `WarpSourceViaKind`, `WarpSourceViaAddress`, `WarpSourceViaMessageId`, `WarpTargetKind`, `WarpTargetAddress`, `WarpTargetMessageId`; carried message attributes are prefixed `attr.`.
  - `WarpEndpointIdentity`: the endpoint metadata Warp's inbound observability reads; no replacement.
  - `ClientIngestBatch`, `ClientIngestEvent`: the ingest endpoint's request body. A client of your own posts the same JSON (`app`, `session`, `release`, `events`).
  - `PerfTrace` (the worker's step profiler): no replacement.
- **Paging helpers** (`PagedListExtensions.ToPagedListAsync`, `ToPagedSliceAsync`): page your own queries with `Skip`/`Take` and, for a total, a `CountAsync` on the same query. `PagedList<T>`, `PagedSlice<T>` and `BaseListRequest`, which the public interfaces take and return, stay public.
- **Plumbing** (`Mediator`, `MetadataSerializer`, `MetadataFactory`, `WarpNotifierDispatcher`, `NullNotificationTransport`, `NotificationListenerTask`, the providers' `*WarpSqlQueries` and `*NotificationTransport` classes, `ExecuteWebhookDelivery`, `ErrorFingerprint`): `IMediator` from DI; the rest has no application use.
- **Constructors:** `DatabaseClock`, `WarpBuilder`, `WarpServerBuilder` and `ClaimWatermark` are built by Warp only; their constructors are internal.
- **Sealed:** public classes that are not meant to be derived from are now `sealed`: options, models, attributes and exceptions (`WarpException` among them). Entity classes stay unsealed.

### Breaking: no rolling deploy from 7.7

Versions 8.0 to 9.1 could run beside 7.7 servers. This release removes that bridge, so a 7.7 server must not run beside it. Side by side, a 7.7 server and a server of this release can run the same server task at once and judge each other's heartbeats on different clocks; on SQL Server with `UseDatabasePush()` they also do not wake each other. What to do depends on where you come from: see [Upgrading](#upgrading-1).

- **API, breaking for a custom `IWarpSqlQueries` only:** `HeartbeatAsync` no longer takes `writeLocalTime` (always write the database's time), and `ClusterTaskClaims` no longer has `LegacyServersAlive`.
- `Server.CoordinationVersion` stays and is still written, because 8.x and 9.x servers read it during the deploy.

### Cancelling a running job

**Cancel and Delete are two actions.** The dashboard's **Cancel** button on a running job called the delete endpoint, so a cancelled job ended `Deleted` and disappeared with the deleted jobs. Cancel now stops the handler and leaves the job **`Failed`** with the new outcome reason `cancelled`: it is not retried, it does not expire, and it stays in the Failed list until you requeue or delete it. **Delete** is unchanged (a running job is stopped and ends `Deleted`) and a running job's page now offers both buttons. New: `IJobCommandService.CancelJob(jobId)`, `POST {prefix}/api/jobs/{jobId}/cancel`, `CancellationMode.GracefulFail`, `OutcomeReason.Cancelled`, and the counter `stats:failed-cancelled` under `stats:failed`. `CancelJob` acts on a `Processing` job only and does nothing in any other state. A handler that ignores its token and finishes still ends `Completed`. See [Job Cancellation](./features/cancellation.md).

**A cancelled attempt is never retried, whatever the handler throws.** Warp decided "was this attempt cancelled?" by the exception's type: only an `OperationCanceledException` counted. A handler or a library that wraps the cancellation in an exception of its own (`new InvalidOperationException("…", taskCanceledException)`, an HTTP client's exception) was taken for an ordinary failure, so with `AddRetry()` and a global retry budget the job you had just cancelled or deleted was scheduled again and ran again. The decision is now made from the job's cancellation token: once it is cancelled, the attempt is cancelled. No retry is spent, the circuit breaker does not count a failure, no issue is raised, and the handler's exception is logged at Debug. A host shutdown is still not a cancellation, and a `Fail`-mode timeout is still retried. By the same rule `[Timeout]` treats whatever the handler throws after the timeout cancelled its token as the timeout (a wrapped cancellation used to end the job as an ordinary failure even in `Delete` mode; in `Fail` mode the `TimeoutException` now carries it as `InnerException`), and crash recovery ends a stale job with a cancel pending `Failed` instead of `Deleted`.

**A job deleted or cancelled while it was running is no longer run again.** Deleting a running job asks its worker to stop it, and the worker checks for that every `CancellationCheckInterval` (5 seconds by default). If the handler failed by itself before the next check, the request was lost: with retries left the job was scheduled again and ran again, and without them it ended `Failed`. A job put back on the queue in that window by a `Wait` mutex or semaphore, a rate limit or an open circuit ran again as well. Such a job now ends `Deleted`, with the exception of the failed attempt kept in its log, and it counts as deleted, not as failed, requeued or retried. A cancel holds the same way: an attempt that a retry, a `Wait` limit, a rate limit or an open circuit would run again ends `Failed` with the reason `cancelled`, and one that fails with no retry left keeps its own failure. A delete that follows a cancel ends the job `Deleted`, also when it arrives just as the worker is writing the cancelled attempt (single-worker mode used to end such a job `Failed`, and dispatcher mode left it `Processing` until crash recovery). Both worker modes, every database, no extra database round trip for a job nobody cancelled or deleted.

**A running message or batch is left alone by Cancel and Delete.** A message or batch has no handler of its own, so no worker ever read the request: its children ran on, the dashboard showed it as "Cancelling..." until they finished, and it then ended as they did, usually `Completed`. `CancelJob`, `DeleteJob` and the bulk delete now leave a running message or batch as it is (the bulk delete counts it as skipped). Stop a batch with **Cancel batch** (`CancelBatch`); a message ends when its children do. Deleting a message or batch that is not running is unchanged. The dashboard never offered these actions on a parent; the API did. See [Job Cancellation](./features/cancellation.md#what-cancel-does-to-a-job-that-is-not-running).

**Bulk delete and requeue under concurrent requests.** The bulk delete counts an id passed more than once as that id's outcome each time (a duplicate of a missing id or of a running parent used to be counted as succeeded). It locks the jobs it will delete and reads them again under the lock, so a job another caller deletes at the same moment is no longer counted, logged and announced as deleted by both calls; a job another caller requeued, or that finished, after the bulk delete read it is skipped. When the database ends a deadlock between a bulk delete or bulk requeue and another request, the bulk call retries that chunk, up to three attempts, instead of failing; if every attempt is rolled back the caller gets the error and nothing of that chunk is applied. A bulk requeue of more than 500 jobs, whose jobs of one batch or message fell into two chunks while another request requeued a job of the same parent, no longer leaves the parent's job count too low. Each call on `IJobCommandService` now starts from what the database holds, read under its lock, so two calls in one scope no longer act on what an earlier call had read.

### Work that ends while a server stops

**A job the server took but never started goes back to the queue.** When a server stopped after a worker had taken a job but before its handler started (the server's services were already gone when the job's handler was built or its pipeline began, for example while a mutex, rate limit or circuit breaker read its state, or the job was still waiting in the dispatcher's buffer), the job was either written as a failed attempt with an `ObjectDisposedException` (rescheduled, or `Failed` with no retries left) or left `Processing` for crash recovery, about `InvisibilityTimeout` (5 minutes) later. Recovery then failed a job that opted out of restart (`[NoRestart]`, `.WithRestart(false)`, or `RestartStaleJobsByDefault = false`) with "Failed by crash recovery" in its log, although nothing had run. Such a job now goes straight back to `Enqueued` when the server stops, with a log row "Handed back to the queue: the server stopped before the handler started", and another server (or this one, once restarted) runs it. Nothing is counted for it (no failed, requeued or succeeded statistic, no retry used, no error, no circuit-breaker failure), and other servers are woken for it at once. A job that a limit had already skipped or put back keeps that decision. A cancel or delete requested meanwhile still wins. If the server cannot write even that (its database connection is gone as well), crash recovery still takes the job. A job whose handler cannot be found at all is unchanged: it fails on its first attempt. A server that is still running reports an exception before the handler as a failure, as before. Both worker modes. Handler assemblies are best rebuilt against this version: one built against an older version keeps the old behaviour. See [NoRestart](./features/no-restart.md#a-job-that-never-started).

**A job that finished after its server had stopped is recorded once, with its counters.** When a host stops while a handler is still running, the handler's completion and counters are written late. Dispatcher mode could lose that write, so the job stayed in Processing until recovery ran it a second time; single-worker mode committed it and then logged an error; and the counters of such jobs were never written. They are now written reliably, with one exception on PostgreSQL: an `NpgsqlDataSource` the container created (`AddNpgsqlDataSource`, Aspire) is disposed with the host, so the late write can still fail there and recovery runs the job again. A data source you build yourself and pass to Warp is not affected.

**With the circuit breaker on, a job that failed after its server had stopped records its own error.** For a handler still running when the host stopped, the first failure of a breaker group could not be counted: the breaker opened a new scope from a service provider that was already disposed, and the `ObjectDisposedException` it threw replaced the handler's exception in the job's log and its issue (a job with retries left was rescheduled for that exception). The failure is now counted on the database context the breaker already holds. More generally, what the breaker writes after the handler (counting a failure, resetting the circuit, settling a probe) no longer takes the place of what the handler did: if that write fails, for example because the database is unreachable, it is logged as a warning and that one count is lost. Before, the database error replaced the handler's exception, and a handler that had succeeded could end `Failed`, or be retried, because the circuit could not be reset.

**A webhook whose subscriber answered after its server had stopped is no longer sent a second time.** The attempt's outcome could not be recorded once the server's services were disposed, so the delivery stayed `Pending` and the stuck-delivery sweep sent it again about `WebhookStuckDeliveryGrace` (10 minutes) later. A delivered, exhausted or parked outcome is now recorded (a delivery with endpoint health tracking whose endpoint had no row yet ends exhausted), and only for its own attempt: an attempt that answers after a later attempt of the same delivery has started, or after the delivery was redelivered, no longer settles the delivery. A failed attempt with retries left still cannot schedule its retry job at that point: its retry is sent by the sweep, `WebhookStuckDeliveryGrace` after the time it was due, not twice. See [Stuck-delivery recovery](./features/webhooks.md#stuck-delivery-recovery).

**What a stopping server was sending or recording is no longer lost.** Push notifications, recorded adapter and endpoint calls, client events and bridge send statistics are written in batches in the background. A graceful stop wrote what was still waiting, but cancelled the batch being written at that moment. For a push notification this meant that another server could wait for its next poll before it picked up the job or completed the batch. The batch in progress now finishes within the same shutdown budget as the rest (5 seconds for notifications).

**Log rows of a job that finished while the server was writing them are kept.** A job that runs longer than `LogFlushInterval` (1 second by default) has its "Processing" entry, handler log lines and progress written while it runs. If the job finished while such a write was on its way, the rows were lost when the server stopped just then, or when that one write failed. The server now waits for the write when it stops (for at most 5 seconds), and tries a failed one again. Job states, results and counters were never affected.

**A server with background services stops promptly on SQL Server.** At shutdown the server deleted its background services' instance rows while the last log lines of those services were still being written; the two could deadlock, and the shutdown waited up to about 5 seconds for SQL Server to find the deadlock (twice, when the server and the service's own loop deleted the same row). The server now stops writing those lines before it deletes the rows, lets a write already running finish first, and deletes each row from one place. A singleton's lease is still released at once, so failover is as fast as before.

### Client observability

**A frontend needs one line and a script tag.** `app.MapWarpClientObservability()` and `<script src="/warp/ingest/client.js" data-app="shop-web"></script>` are enough for pages on the same origin; `AddClientObservability` is only for options. No key and no registration. See [Client observability](./features/client-observability.md#setup).

- **Another origin** needs one line: `o.AllowOrigin("https://shop.example.com")`.
- **Same-origin pages work behind a proxy** that ends TLS, with no extra setup.
- **Without `data-app`** the frontend is shown by its host, marked **Unnamed**.
- **Refused events are visible** on the Applications page for 24 hours, by origin and reason, with the line of code that allows the origin, and in the new meter `warp.client.requests.rejected`.
- **At most `MaxFrontendNames` (50) different names** at a time, so forged requests cannot fill the dashboard. A name that sent nothing for an hour gives its place to a new one.
- **Names ignore case:** `Shop-Web` and `shop-web` are one frontend, stored as `shop-web`. A `data-app` that equals an ingest key's name in another case is stored with the key's spelling.
- **Ingest keys are deprecated** (see [Upgrading](#upgrading-1)): configured keys, `data-key` and a `key` field sent by your own client work as before until a later major version removes them.

**Frontends are on the Applications page.** A frontend that reports through client observability has a card there, marked **Client**: whether events are arriving, the last event received, events and errors in the last hour, the latest releases and a link to the Client page, which can now be narrowed to one application (`/client?application=`). A frontend that shares a backend's name, ignoring case, is a separate row in that backend's card. It appears once an event of it is stored and never affects instance counts, deploys or verdicts ([Frontend applications](./features/applications.md#frontend-applications)). Clicking a frontend opens its own page: errors and error-free sessions against the day before, its issues with trends and the release that brought them, releases, web vitals, failed and slow API requests, the server failures behind those requests, and recent sessions with errors ([A frontend's page](./features/applications.md#a-frontends-page)). An issue from the browser lists its stored events, each linked to its session. The page finds an issue's browser errors among the newest 10,000 errors (a stored browser error now keeps the issue it belongs to); errors stored before the upgrade are matched when read, the newest 1,000 of them, until `ClientEventLogRetention` removes them.

**Browser issues.**

- **The issues list filtered by an application also lists the browser issues its frontend shares.** A browser issue belongs to the application that had it first, so `?application=` left out the ones another frontend had before. It now lists every browser issue the application has a stored error of, the same ones its own page counts.
- **A browser issue shows the frontend's release** (`data-release`), or nothing when the page sent none; its first and last seen version were those of the server that received the error. An issue first seen before the upgrade keeps the server's version as its first one.
- **An issue remembers when each release first had it.** The issue page lists the releases with the time each one first produced the error, for every source that reports a version, and a frontend's page marks the release that brought an issue even after its first event was removed. At most 50 releases are kept per issue, the earliest ones. A release the page sends is stored as written or not at all: one longer than 128 bytes (UTF-8), or one that repeats a secret of the batch's URLs, is left out, so a release is never listed under two spellings. Issues from before the upgrade start their list at the upgrade.
- **First and last seen, for every source:** an issue whose first errors came from two versions names the earlier one, an error that arrives late no longer takes the last seen version back, and one older than the issue's first error moves its first seen time and version back. An issue's hourly trend counts each error in its own hour and application; a batch of errors spanning two hours or two frontends was counted in the latest hour, under one application.
- **A browser error links to the request that failed just before it.** `client.js` puts the trace id of the last failed API request (no response or a 5xx, at most 30 seconds earlier) on an error, and the issue, the event and the session timeline link to that trace as **possibly related** ([Session correlation](./features/client-observability.md#session-correlation-client--server)). The trace lists the page's logs, custom events and vitals that carry its trace id (set in `beforeSend` or by hand), not only its requests.

**Keep secrets in URLs out of what is stored.** A public page such as `/success/{key}` carries a secret in its path, and the browser script recorded it: in the page and request URLs, in breadcrumbs, and in error messages and stacks. `RedactedKeys` did not cover any of them ([Secrets in URLs](./features/client-observability.md#secrets-in-urls)).

- **URL patterns.** `o.RedactUrl("/success/{key}")` stores every matching URL as the pattern. The script applies it before it sends an event, and the ingest endpoint applies it again to every field before anything is counted, metered or stored, so an old cached script or a hand-made request cannot bypass it. Without patterns, page and request URLs are stored as before.
- **The secret itself is replaced too**, wherever else it turns up in the events: in a message that repeats only the key, a property or a breadcrumb. There it must look like a key and not like a word: at least 6 characters, with a digit or at least 20 characters long.
- **Breadcrumbs no longer keep query strings and fragments**, as request events already did not. A breadcrumb that read `GET /api/orders?page=2 -> 200` now reads `GET /api/orders -> 200`. Applied at ingest too.
- **`window.warp.beforeSend`** changes or drops an event in the browser.
- **`CaptureRequests`, `CaptureBreadcrumbs` and `PersistSessionId`** (all on by default) turn those parts off for a public site, for the whole server or per page with a `data-` attribute on the script tag.
- **`client.js` is served with `Cache-Control: no-cache` and an `ETag`**, so a changed pattern reaches browsers at their next page load.
- **Rows stored before you add a pattern keep their raw URLs** until they expire: by default client events for 7 days, and client issues for 30 days after they were last seen. If they hold secrets, [delete them](./features/client-observability.md#rows-stored-before-you-added-a-pattern) after the upgrade.

**Requests are counted as `request`.** A request event had no name of its own in the counters, so `clientevent:total:unknown:count` (with its hourly history and the per-application total) and the `unknown` value of the `warp.client.events` meter's `type` tag were really the number of requests. They are counted under `request` from this release on; stored counts are not rewritten. The Client page has a **Requests** tile, and the summary API has `requestCount` and an hourly `requests`. The error rate still leaves requests out, so it does not change.

**Client fixes.**

- **One unreadable event no longer costs its batch.** An event the ingest endpoint cannot read (a field of the wrong type, half an emoji) is dropped and counted, and the rest of the batch is kept. It used to be a 400 for the whole batch.
- **`fetch(new URL("https://other.example/…"))` is no longer taken for a call to the page's own origin.** `client.js` read only strings and `Request` objects, so it added `traceparent` and `baggage` (the session id) to that request: the other origin received them, or the browser blocked the call because of them. Relative `fetch` calls on a page with a `<base>` tag are likewise reported under the URL the browser really asks for, and one that goes to another origin no longer gets those headers.
- **A page whose events were refused no longer records its own failed post as an error**, and no longer posts that every few seconds.
- **A page with its own tracing gets its requests linked to its trace.** When a page already set a `traceparent` header on its API calls, `client.js` left the header alone but reported a random trace id of its own. It now reports the trace id of that header when it is a complete, valid W3C `traceparent`, and none otherwise.

**API, additive:** `WarpClientObservabilityOptions.RedactUrl`, `UrlRedactor`, `CaptureRequests`, `CaptureBreadcrumbs`, `PersistSessionId`, `MaxFrontendNames`; `ClientUrlRedactor`, `ClientUrlRedaction`, `ClientUrlRule`; `ApplicationSummaryModel.Client` and `ApplicationDetailModel.Client` (`client` in the JSON); `IClientApplicationQueryService`, `GET {prefix}/api/client/overview` and `GET {prefix}/api/client/issues/{fingerprint}/events`; `ErrorGroupDetailModel.Releases` (`releases` in the JSON of `GET {prefix}/api/issues/{fingerprint}`).

### Fixes

- **On SQL Server, two counter keys that differed only in case could stop statistics from updating.** Counter keys are built from names whose case is kept: error names, custom event names and log levels sent by the client script, endpoint routes, adapter names, job types and queue names. SQL Server's default collation compares keys ignoring case and trailing spaces, so `TypeError` and `typeerror` are the same key there, but the counter aggregation treated them as two and failed when it inserted both. The failed batch was tried again on every run, and every counter behind it, of every kind, stopped reaching the dashboard's statistics. Any visitor could cause this through the client endpoint. The statistic rollup, the queue backlog sampler and the adapter definitions had the same problem; for adapters, every call of the second spelling was dropped. On a database that ignores case, names that differ only in case are now one name: they are counted together and shown under the spelling stored first, and an adapter called under two spellings takes the options of the spelling you registered. If the database still refuses a batch because two keys collide (spellings it treats as equal in other ways), the aggregation and the rollup write that batch in smaller parts until the colliding key is alone; a key refused even on its own is dropped, logged as a warning and counted under `warpsys:records-dropped:statistics` on the System counters page. PostgreSQL and SQLite compare keys exactly and keep two rows, as before.
- **A circuit breaker could stay half-open forever and block every job of its group.** After the open window one job probes the downstream while the others wait. If that probe gave no answer, nothing ended the half-open state: the group's jobs were rescheduled again and again as `probe-in-progress` until someone edited the `CircuitBreakerState` row by hand. It happened when the server was killed during the probe; when the probe failed and [Retry](./patterns/jobs.md#retries) still had budget, with the breaker registered before Retry as documented; when the probe's job was deleted or cancelled while running; when a timeout, mutex, semaphore or rate limit inside the breaker ended the probe; and when the probe succeeded on a circuit with no counted failures. Now a failed probe always reopens the circuit, a probe without an answer lets the next job probe, and a probe that never returns loses its slot after the breaker's `Duration` (at least 1 minute). A circuit already stuck recovers by itself with the first job after the upgrade. A handler that runs longer than that can be joined by a second probe. See [When the probe gives no answer](./features/circuit-breaker.md#when-the-probe-gives-no-answer). **API, additive:** `ICircuitBreakerStore` has a `TryBeginProbeAsync` overload with the probe's deadline and `ReleaseProbeAsync`, both with default implementations.
- **A circuit breaker did not hold jobs back when the handler was slow to fail.** The open window was counted from the start of the failed attempt, not from the failure, so a handler that took longer than the breaker's `Duration` to fail opened the circuit with the window already over. The window, and `LastFailureAt`, are now counted from when the failure is recorded, so every open circuit lasts the full `Duration`.
- **A job could run twice when the connection dropped just after its log rows were saved.** If a running job's log write reached the database but its confirmation did not come back, the server wrote the same rows again with the job's completion, the database refused the duplicates, and the completion with them. The job stayed `Processing` although its handler had succeeded, and was recovered and run again after `InvisibilityTimeout`; meanwhile the logs of the other running jobs of its worker group were not saved either. Only the missing rows are written now. Both worker modes.
- **On the Recurring Jobs page, Last Execution ignored manual triggers while Last Result counted them.** Both columns, and the link, now describe one run: the newest real firing, scheduled or manual, with the time it was fired, which is the time its row in the execution history shows. For a scheduled run that is when the scheduler created the job, up to one scheduler tick (15 seconds by default) after the cron occurrence; the column used to show the cron occurrence itself. The detail page reports the same run. The `Created` entry in the log of a manually triggered job says it was created by a manual trigger. A manual trigger still does not move the schedule: `NextExecution` and the stored `RecurringJob.LastExecution` are untouched. **API, additive:** `RecurringJobModel.LastRunAt`; `IRecurringJobService.GetRecurringJob` now fills the last-run fields (`HasLastRun`, `LastRunAt`, `LastJobId`, `LastState`, `LastRunCleanedUp`). `RecurringJobModel.LastExecution` keeps its meaning, the cron occurrence the scheduler last fired.
- **A disabled recurring job lost its last run from the history after 100 skipped firings.** The cleanup kept the newest 100 entries whatever they were, so after 100 skips the last real run was deleted. It now always keeps the last real run as one of the 100. A run already deleted before the upgrade does not come back.
- **"View affected jobs" on an issue opened an empty list.** The link carries the issue's culprit, the job type's name without its assembly, while a job's type is stored assembly-qualified. The jobs-by-type list (`GET {prefix}/api/jobs/by-type`, `IJobQueryService.GetJobsByType`) now matches a type given without an assembly part against the stored name up to its first comma, so it lists that type's jobs from every assembly version; its total, paging and metrics header come from the same match (percentiles shown as upper bounds). A name that carries an assembly part is matched exactly as before, and a type that only starts with the same text is not matched. The overflow issue (`{other}`) and an issue of a job stored without a type no longer show the link.
- **Database push: finished jobs no longer delay the wake-up for new ones.** With `UseDispatcher = false`, a busy server sent a notification to every other server for nearly every job it finished, and on SQL Server a server read them one per round trip, so the wake for newly enqueued jobs could wait behind them and other servers stayed idle meanwhile. A SQL Server listener now reads everything waiting for it in one round trip, and a server announces its finished jobs together, at most about every 100 ms, on PostgreSQL and SQL Server alike. Notifications for new jobs and messages are sent on their own and never wait. Under load, a continuation or batch completed by another server can start up to 100 ms later, and in both modes so can a continuation added to a job that has already finished; by default the orchestrator runs at most every 500 ms anyway. See [DB Push](./features/db-push.md).
- **Database push: a continuation could start late after a save that added many of them.** A save that adds continuations for more than 128 parents announces them without naming the parents; sent together with other announcements, it made those lose the parents they named. The named parents are now kept.
- **Webhooks: two recovery gaps.** A job of your own that carries a delivery's id on the same queue no longer keeps the stuck-delivery sweep from that delivery. A redeliver or a parked release always moves the delivery's expiry forward, so an attempt from before it can never settle the new one, even with a clock that did not move.
- **Webhooks: a large backlog of parked deliveries was released slowly after its endpoint recovered.** With endpoint health tracking, a recovered endpoint's parked deliveries are released 200 at a time, and the next 200 waited for the next `WebhookEndpointMonitorInterval` (30 seconds by default) instead of following at once. The batches now follow each other until none is left.

### Webhooks: find the deliveries that gave up

`WebhookDeliveryFilter` has `LastAttemptSince` and `LastAttemptUntil`, which filter `IWebhookQueryService.GetDeliveries` on when the last attempt finished. With `Status = Exhausted`, that is "dead since my last check", including deliveries sent long before. With either set, results are ordered by last attempt, newest first. The `OnDeliveryExhausted` callback (and the `WebhookDeliveryExhausted` notification) is best effort: a server that shuts down or crashes as the delivery exhausts may not run it, and nothing runs it later; the delivery is still recorded as `Exhausted`. To be sure of every dead delivery, poll with the new filter ([Exhaustion and the host callback](./features/webhooks.md#exhaustion-and-the-host-callback)).

### Dashboard

- **Issues is a top-level page, and the dashboard shows open issues and health.** Issues moved out of the Health menu onto the nav bar beside Dashboard and Jobs, with a red badge counting the open issues (unresolved, 4xx status-code groups left out; hidden at zero). The dashboard page opens with two new cards: **Open issues** (the five most recently active) and **Health** (applications with fewer live instances than registered ones, servers whose heartbeat stopped, and, with SLOs enabled, the objectives that are Breaching or Warning). URLs are unchanged. A host menu layout (`ConfigureMenu`) still decides where Issues goes: where the layout names `WarpDashboardPage.Issues`, or in the overflow group when it leaves it out. The Issues list asks the server for exception groups while **Show 4xx** is off, so its rows are the ones the badge counts. The count tiles at the top of the dashboard (Enqueued, Processing, Scheduled, Failed, Messages, Batches and Dropped (24h)) are gone: the nav bar shows the enqueued and failed job counts beside Jobs and the message and batch counts on the Workloads menu, the per-state counts are in the Jobs page's sidebar, and dropped records stay on the [System counters](./dashboard/health/counters/system.md) page. **API, additive:** each row of `GET {prefix}/api/servers` (and `GET {prefix}/api/servers/{id}`) carries `application`, the server's `ApplicationName` or null (`ServerModel.Application`).
- **The jobs lists keep their place while a page loads.** Skeleton rows fill a list's first load; on a page change the previous rows stay, dimmed, until the new page arrives, instead of the whole page turning into "Loading...". The jobs-by-type and recurring lists do the same.
- **No Delete for a job that is already deleted.** The Deleted list and a deleted job's page offer Requeue only, and the delete confirmations say the job moves to Deleted rather than that it is removed for good.
- **Table columns no longer move while the times tick.** Time columns keep room for the longest relative label, and the instance tables on the Applications pages have fixed column widths, so the columns line up across applications; a long instance name, version or environment is cut off, with the full text on hover.
- **The Disabled badge on a recurring job's page** has a space between "Disabled" and the time.

### The SQLite provider is no longer a preview

`Moberg.Warp.Provider.Sqlite` shipped as a preview in 9.1. It runs the same test suite as the PostgreSQL and SQL Server providers, on every pull request and in the release's full matrix, and it is what this release recommends for tests that use Warp's services. It stays a single-host provider: several machines sharing one queue need PostgreSQL or SQL Server. See [SQLite](./operations/sqlite.md).

### Dependencies

Build-time only: the dashboard's and the docs site's npm lockfiles clear the open Dependabot alerts (semver, css-what, and vite 8.3.8 for the dashboard's development server), and building the dashboard from source now expects Node 26. The packaged dashboard bundle is not affected.

### Migration (10.0)

**Additive.** Generate it with `dotnet ef migrations add <Name>` and apply it before any process of this release starts: an older process ignores the new column and table, a new one fails without them.

- A nullable `Fingerprint` column (string, 64) on the client event table (`ClientEventLog`), and an index on `Application`, `Fingerprint`, `Timestamp`. No backfill.
- The index on `Application`, `Timestamp` of the same table is replaced by a new one on `Application`, `Timestamp`, `Type` that also includes `SessionId`, `Release` and `Fingerprint`, so a frontend's page counts sessions and errors without reading the events themselves. SQLite cannot include columns, so there it is the three key columns.
- A new table `ErrorGroupRelease`: `Id`, `ErrorGroupId` (foreign key to `ErrorGroup`, cascade delete), `Application`, `Release`, `FirstSeenAt`, with an index on `ErrorGroupId`.

EF runs the migration in one transaction, and locks are held until it commits. Adding the column takes an exclusive lock on the client event table (`ACCESS EXCLUSIVE` on PostgreSQL, `Sch-M` on SQL Server), and so does dropping the old index. So as EF generates it, reads and writes of that table wait for the whole migration, index builds included; no read ever runs without an index. SQLite has one write lock for the database file: every write to it waits, while reads go on (WAL). The table holds at most `ClientEventLogRetentionCount` events per application, so this is short. Events that arrive meanwhile wait in memory, and are dropped if the migration outlasts the database command timeout or the buffer fills.

Optional, if your table is large enough for that wait to matter: split the migration in two.

1. The first adds the column and the `ErrorGroupRelease` table with its index. It changes the catalog only, rewrites no rows and commits quickly.
2. The second builds the two client event indexes and then drops `IX_ClientEventLog_Application_Timestamp` (or the name your naming convention gives it), in that order, so reads keep the old index until the new one is there.
   - **PostgreSQL:** write the statements yourself, each as `migrationBuilder.Sql("CREATE INDEX CONCURRENTLY ...", suppressTransaction: true)`, and the drop as `DROP INDEX CONCURRENTLY`. Reads and writes go on while they run. If a concurrent build fails, it leaves an invalid index behind: drop it before you try again.
   - **SQL Server:** add `WITH (ONLINE = ON)` to the index builds, on editions that support it, also with `suppressTransaction: true`. Without it, a build lets the table be read but makes writes wait.

Apply both before any process of this release starts. Copy the index definitions from what EF generated, so the model snapshot still matches.

### Upgrading

**Before the deploy**

1. **Every server must be on 8.0 or later.**
   - **From 7.x:** roll to 9.1 first (see [Upgrading to 8.0](./operations/upgrading-to-8.md)), and roll to 10.0 once no 7.x server is left.
   - **From 8.0 or 8.1, with webhooks:** roll to 8.2 or later (9.1 is best) first, then follow the next point.
   - **If you ran 8.0 or 8.1 recently, with webhooks, whatever version you are on now:** wait until the `warp:webhooks` queue has no `Enqueued`, `Scheduled` or `Processing` job before you roll to 10.0. Until 8.2 webhook deliveries waited on that queue, and nothing drains it any more. 8.2 to 9.1 moved each job to the webhook queue when it came due, so a retry scheduled for later can still be there; 10.0 moves nothing. With the default retry schedule the last one comes due within 6 hours of the last 8.0 or 8.1 process stopping; a longer schedule of your own takes longer. A delivery left there is still sent, but late: crash recovery queues a new attempt `WebhookStuckDeliveryGrace` (10 minutes by default) after it was due. The old job stays on `warp:webhooks` and counts in that queue's backlog; delete it once its delivery is done.
   - **Otherwise, from 8.0 or later:** a rolling deploy works as usual.
2. **Apply the [migration](#migration-100)** before any process of 10.0 starts.
3. **Register a Warp provider** (`opt.UsePostgreSql()`, `opt.UseSqlServer()` or `opt.UseSqlite()`) in every process that serves the dashboard, sets `ApplicationName`, uses `AddMetrics` or calls `IJobQueryService`, `IJobCommandService` or another of Warp's services. A process that only publishes needs none. Tests that use Warp's services on EF Core in-memory move to SQLite in memory with `opt.UseSqlite()` ([how](./operations/testing-apps.md#tests-that-use-warps-services-sqlite-in-memory)). A context that picks its database per scope is not supported for Warp's services. See [Warp's services need a Warp provider](#breaking-warps-services-need-a-warp-provider).

**Source changes** (the build tells you where)

4. **Code that named an implementation class** injects the interface instead; `new Publisher<TContext>(db)` / `new BatchPublisher<TContext>(db)` become `IPublisherFactory<TContext>.Create(db)` / `CreateBatch(db)`; `ToPagedListAsync` / `ToPagedSliceAsync` become `Skip`/`Take` and `CountAsync`; `AddFilter<JobLoggerProvider>` becomes a filter on `"Warp.Core.Logging.JobLoggerProvider"`; a custom webhook signer no longer delegates to `StandardWebhooksSigner`; bridge metadata keys are read by name. See [Warp's implementation classes are internal](#breaking-warps-implementation-classes-are-internal).
5. **A class that derived from a now-sealed Warp class** (an option, model, attribute or exception type, `WarpException` among them) must stop deriving from it.
6. **Ingest keys are `[Obsolete]`:** `WarpClientObservabilityOptions.AddIngestKey` and `IngestKeys`, and the `key` field of the ingest request body. A project that builds with warnings as errors stops compiling with CS0618: move to allowed origins and `data-app` ([how](./features/client-observability.md#ingest-keys-obsolete)), or suppress the warning at that line for now.
7. **A custom `IWarpSqlQueries<TContext>`:** `HeartbeatAsync` no longer takes `writeLocalTime` (always write the database's time) and `ClusterTaskClaims` no longer has `LegacyServersAlive`. The new `RenewRunningJobsWithModeAsync` has a default implementation that reports every request as a delete, so a cancel ends the job `Deleted` until you implement it. `CompleteJobsAsync` must write a `Failed` completion on a row marked `GracefulFail`, or a cancelled job is left `Processing` until crash recovery ends it.
8. **A custom `IJobCommandService`:** `CancelJob` has a default implementation that throws `NotSupportedException`.
9. **A custom `ICircuitBreakerStore`:** the new `TryBeginProbeAsync` overload and `ReleaseProbeAsync` have default implementations, so it still compiles; implement both to get the half-open fix.
10. **Rebuild handler assemblies** against 10.0: one built against an older version does not report that its handler never started, so a job it takes while the server stops keeps the old outcome.

**Behaviour changes** (no code change unless you relied on the old behaviour)

11. **Cancel on the dashboard ends a running job `Failed`** (reason `cancelled`), not `Deleted`. Code that called `DeleteJob` to stop a running job behaves as before. If something of yours watches the Deleted list or `stats:deleted` for cancelled jobs, look at `stats:failed-cancelled` instead; `stats:failed` now includes them. While 9.1 and 10.0 servers run side by side, a cancel of a job running on a 9.1 server ends it `Deleted`.
12. **A cancelled or deleted job whose handler threw something other than `OperationCanceledException`** used to be retried, or to end `Failed` with that exception and an issue. It now ends `Failed` (cancel) or `Deleted` (delete) without either.
13. **`CancelJob`, `DeleteJob` and the bulk delete leave a running message or batch alone.** Stop a batch with `CancelBatch`.
14. **A mapped client ingest endpoint accepts events without a key.** `MapWarpClientObservability()` used to answer 404 until an ingest key was configured. It now accepts pages on its own origin and on allowed origins. If you do not want that, remove the call.
15. **An ingest key name may not start with `~`, and two key names may not differ only in case.** `~` marks a frontend without a name, and names that differ only in case are one application to a database that ignores case. Such a configuration now fails at startup with a message naming the keys; rename them.
16. **Client requests are counted under `request`, not `unknown`.** A chart or alert that reads `clientevent:total:unknown:count` or the `unknown` value of the `warp.client.events` meter's `type` tag should read `request` instead. Counts from before the upgrade stay under `unknown`.
17. **Client breadcrumbs no longer keep query strings and fragments.**
18. **`GET {prefix}/api/applications` also returns frontends without a process**, with `instanceCount: 0`: a script that alerts on `liveInstanceCount == 0` should also check `instanceCount > 0`.
19. **On a database that ignores case (SQL Server by default), names that differ only in case are counted as one** (error names, event names, routes, adapter names, job types, queue names). Give names that should stay apart a difference of more than case.
20. **The Recurring Jobs page's Last Execution** is the newest real run, scheduled or manual, at the time it was fired; read `RecurringJobModel.LastRunAt` for that in the API. `LastExecution` keeps its meaning.
21. **The `OnDeliveryExhausted` callback is best effort.** To be sure of every dead delivery, poll `GetDeliveries` with `Status = Exhausted` and `LastAttemptSince`.
22. **The dashboard's count tiles are gone**; the same counts are on the nav bar and the Jobs page's sidebar.

**After the deploy**

23. **SQL Server with `UseDatabasePush()`, if the database ever ran 7.7:** the shared Service Broker service and queue 7.7 created are no longer used. Once every server is on 10.0 you can drop them: `DROP SERVICE [{channel}/service]; DROP QUEUE [{channel}/queue];`.

## 9.1.0

*2026-12-14*

**New package (preview): `Moberg.Warp.Provider.Sqlite`, a SQLite provider for single-host applications.** It is a preview in this release because every change to Warp's claim, completion, lease and lock SQL now lands in three providers instead of two. `opt.UseSqlite()` runs jobs, messages, batches, scheduled and recurring jobs, the addons, background services and the dashboard on one SQLite file, for an application that ships as one host and one data file and should not need a database server for its job queue. Several Warp processes on one host can share the file; more than one host cannot. There is no database push (`UseDatabasePush()` throws at registration), locks for `[Mutex]`, `[Semaphore]`, rate limits and sagas are files beside the database, and writes take turns: throughput is bounded by write transactions per second, not by `WorkerCount`. Warp refuses to start on an in-memory database or a read-only connection string with a server registered, on a journal mode other than WAL, or on SQLite older than 3.35, and warns when the database or its lock directory is on a UNC path; network file systems are unsupported. No change for PostgreSQL or SQL Server, apart from the dashboard's job-progress query, which is now one join: two progress rows of one bar written at exactly the same timestamp are told apart by id in .NET `Guid` order. See [SQLite](./operations/sqlite.md) for what works, the limits and what Warp's own tests skip.

**Fix: after a stop that ran past the shutdown timeout, Warp's background loops could never end.** When a handler was still running at `HostOptions.ShutdownTimeout`, the host stopped Warp's services with its token already spent, so it did not wait for their loops and disposed them at once. A loop parked in its wait then never ended: the semaphore it waited in had been disposed under it, and a disposed `SemaphoreSlim` never completes a wait still parked in it, not even when its token is cancelled or its timeout passes. In a process that exits after the stop nothing was visible; in a process that keeps running (several hosts in one process, or tests) the loops stayed behind for good, and anything awaiting them, such as a host's `ExecuteTask`, waited forever. It hit the server-task loops, both worker-group loops (dispatcher mode, the default, and single-worker mode) and the realtime dashboard push loop; the in-process lock provider (`InProcessLockProvider`) likewise left a waiter pending at disposal and threw from a lock handle released afterwards. None of these semaphores is disposed any more; they hold no unmanaged resource. Since 9.0.0. No API change, no configuration change, no migration.

**Fix: two Warp hosts in one process on the same `DbContext` type shared one model.** EF Core caches a model per context type, so the second host in a process (a second `AddWarp` service provider, as in a multi-tenant process or a test run) with another `Schema`, other entity configurators or other resolved table and column names got the first host's model, and Warp's own contexts (the server context and the Warp context) read and wrote the first host's tables. Warp's contexts now key their model by the schema, the entity configurators and the resolved names, so hosts that agree still share one model. The application's context is keyed the same way when Warp completes its model (it does not call `ApplyWarpModel` itself), unless the application replaces `IModelCacheKeyFactory` itself, in which case its key is left as it is. A single host per process sees no change. No migration, no API change.

**One internal context instead of two: less memory and a faster first dashboard request on a server.** Warp used two internal EF Core contexts of its own, one for the server's work and one for the dashboard and the background writers. Each built its own model, so a server process built two models: one at startup and the second at the first dashboard request or background write. They are now one context, and the second model build is gone. Measured on PostgreSQL, a server that resolves both: 17 MB less allocated at startup (81.6 → 64.4 MB), the second build's 70–230 ms gone, and 2.3 MB less live heap (15.5 → 13.2 MB after 2,000 jobs). A process that only publishes, or a server that never serves the dashboard, sees no change. No API change, no configuration change, no migration. Two behaviours change slightly:
- **Connection pooling:** the dashboard's context is now pooled in a dashboard-only process too, as the server's was.
- **Command timeout:** the dashboard keeps your `DbContext`'s command timeout, and the server's work keeps the provider's default, as before.

**Less memory per staged job.** `IPublisher` and `IBatchPublisher` built the "Job created in queue …" log text anew for every job they staged; jobs staged in a row on the same queue now share one copy. The stored text is unchanged. Measured: 88 bytes less live heap per staged job (1,749 → 1,661 bytes with a small payload).

**EF Core compiled models for your context.** A context compiled with `dotnet ef dbcontext optimize` (with `AddWarp` registered at design time) now starts and runs jobs; until now Warp refused it at startup, and the generated code did not compile because it called Warp's internal converter methods. The generated code calls a new public class, `Warp.Core.Data.Converters.WarpStorageConversions`, meant for that code only. The startup check recognises the generated copies of Warp's converters and still rejects a foreign one, and it refuses a compiled model that lacks an entity or a column of Warp's model, so a model generated before a Warp upgrade or an entity configurator fails at startup with the missing names instead of running stale. Regenerate the compiled model after every Warp upgrade. No migration. See [Compiled models](./operations/ef-core-integration.md#compiled-models-dotnet-ef-dbcontext-optimize).

**Docs: [Staging Many Jobs in One Save](./features/outbox-pattern.md#staging-many-jobs-in-one-save).** What a large outbox save costs in memory (a peak of about 8 KB per job while `SaveChangesAsync` runs, so tens of thousands of jobs in one save cost hundreds of megabytes) and how to bound it: save in chunks inside one explicit transaction, optionally with `ChangeTracker.Clear()`, and what `Clear()` does to your own tracked entities.

## 9.0.0

*2026-12-08*

**Message broker bridge (SQS / SNS):** a new, optional package, `Moberg.Warp.Bridge.Aws`, sends jobs to SQS queues or SNS topics through Warp's outbox and turns SQS messages into de-duplicated jobs, with a **Bridges** dashboard page, bridge facts on the job page and trace, and broker nodes on the topology. **Four fixes:** background services no longer log a fault and a flush warning at every shutdown, the logs of a generic or nested background service and of two services of one class reach the dashboard, and a job's log rows are no longer stamped out of order when the database clock stepped back; on the dashboard, short ids no longer repeat for jobs created close together and the Completed and Deleted badges show all-time totals. **Less allocation on an idle server**, and a new [Memory Footprint](./operations/memory.md) page. This is a major version for the size of the bridge and the migration it needs, **not for breaking API changes**: there is no breaking source change and no configuration change required. **One migration**, additive (two bridge tables), to apply before deploying servers of this version.

### Message broker bridge (SQS / SNS)

A new package, `Moberg.Warp.Bridge.Aws`, connects Warp to Amazon SQS and SNS at the edges ([Message Broker Bridges](./features/bridges.md)); SQS does not become Warp's transport.

- **Sending.** `opt.UseAwsBridge(x => x.Send<OrderPlaced>().ToQueue(url))` makes the bridge the job type's handler: the job row is the outbox row, saved with your own changes, and a failed send is an ordinary job failure (retry, `Decide`, Failed). `.ToTopic(topicArn)` publishes to an SNS topic instead, which fans out to its subscriptions. `SendAll<TMarker>()` sends every job type assignable to a marker interface or base class of your own, each under its class name, from the job contracts the source generator records per assembly (`WarpGeneratedHandlerRegistry.AddJobContracts`); an explicit `Send<T>()` of a matched type wins. FIFO queues and topics are refused at registration. Register the send on every process that runs jobs. `IAmazonSQS` and `IAmazonSimpleNotificationService` come from DI.
- **The message.** The body is the serialized job; up to four string attributes go with it: the type attribute (`Type`, the class's simple name unless `TypeAttribute(...)` names it), `warp-message-id` (the send job's id), `traceparent`, and `warp-metadata`, the job's host metadata as one JSON object (Warp's own keys excluded: `Warp*`, `attr.*`, the retry, timeout, rate-limit, concurrency and NoRestart stamps). `.WithoutMetadata()` (Core: `BridgeSendOptions.CarryMetadata = false`) leaves it out. Size limits are the broker's: SQS 1 MiB; SNS the topic's `MaximumMessageSize`, 256 KiB by default and up to 1 MiB; an oversized message fails the send job.
- **Listening.** `opt.AddSqsListener(url, sqs => sqs.Receive<PaymentReceived>())` on `AddWarpServer` runs a `WarpBackgroundService` per listener: long-poll receive (`WaitTimeSeconds` 1–20), map, save the job with an inbox row in one transaction on Warp's server context (one commit per received batch), acknowledge after the commit. Mappers: `BridgeMappers.OneType<T>()`, `BridgeMappers.TypeAttribute().Map<T>()` (the class's simple name, as a Warp send writes it) and `SqsMappers.Sns(inner)` for an SNS envelope. The listener never resolves your `DbContext`, so interceptors and `SaveChanges` overrides on it do not see bridge-received jobs. A Warp sender's `warp-metadata` entries are restored as metadata keys, before the source facts and before the listener's `Metadata` hook. Listener names must be unique (default `sqs:<queue name>`).
- **De-duplication.** The inbox id comes from the sender's `warp-message-id`, then the SNS `MessageId`, then the SQS `MessageId`, so a Warp send retried through a topic is still one job. The job continues the sender's trace from `traceparent` (an SNS envelope's included), else from `AWSTraceHeader`.
- **Unmappable messages** stay at the broker for its redrive and become issues with the new source **Bridge**, never with the body.
- **Dashboard.** Sent to / Received from badges and a Bridge card on the job page (the topic a message came via, the wait at the broker, a link to the sender's job); the queue and the wait in it on the trace, named with the topic for a message that crossed one; a **Bridges** page (every queue or topic received from or sent to, with throughput, wait p50/p95, duplicates, failures, depth where a listener polls it, and each queue's recent received and sent messages); broker nodes on the topology; bridge recording drops on the Dropped (24h) tile.

**WARP003 knows bridge sends.** A job type sent through a bridge has no handler class, yet it is handled. The generator counts the concrete type argument of a direct call to a generic method marked with the new `[RegistersJobHandler]` attribute as handled, and with `[RegistersJobHandler(ByMarker = true)]` (on `SendAll<TMarker>()`) every contract assignable to the marker. A call through a helper generic over the type still warns.

**New API: `IBridgeBroker`.** The seam in Core that a broker package implements, with a `CanReceive` default member for send-only brokers.

**Migration needed:** two new tables, `received_message` (the inbox: id, source, received time, and the queue page's columns `queue_id`, `job_id`, `message_id`, `type_name`, `sent_at`) and `sent_message` (`id`, `queue_id`, `sent_at`, `job_id`, `message_id`, `type_name`, `duration_ms`), each with its primary key and two indexes, always in the schema like the addon tables. Add a migration to the project that owns your Warp migrations (for example `dotnet ef migrations add WarpBridgeMessages`) and apply it before deploying servers of this version; it is additive. `ExpirationCleanup` removes rows past the new `ReceivedMessageRetention` (default 4 days, SQS's default message retention) and `SentMessageRetention` (default 1 day) settings; both must be positive. Nothing writes to the tables until a bridge is registered.

### Fixes

- **No fault and no flush warning from background services at every shutdown.** A `WarpBackgroundService` whose `ExecuteAsync` returned once its token was cancelled (the documented `while (!ct.IsCancellationRequested)` loop) was recorded as a fault at each host stop: an error "returned without cancellation", a `warp.background_services.faulted` count, and a `Faulted` status with a restart count for a singleton that lost its lease. Only a return while the token is not cancelled is a fault now; a return after cancellation is a normal stop, or for a singleton a lease loss that waits and re-acquires. Separately, each service logged a "flush failed" warning at shutdown: the log lines it wrote while stopping cannot be saved once the host has removed its instance row (which it does first, for fast singleton failover). Those lines are still dropped, now at Debug level; a flush that fails for any other reason still warns.
- **Logs of a generic or nested background service reach the dashboard.** Log capture matched a service's `Type.FullName`, which for a generic or nested class is not the category `ILogger<T>` asks for, so none of its logs reached the dashboard. The host now derives the category the way `ILogger<T>` does.
- **Logs of two background services of one class reach the dashboard.** Log capture was keyed by the class, so when one `WarpBackgroundService` class was registered twice (under two names) only the first one's logs reached the dashboard. Capture is now keyed by the service name.
- **A job's log rows are no longer stamped out of order.** Warp stamps its rows with the database's clock, which each server measures again on every heartbeat, and each measurement is off by a little. A new measurement slightly smaller than the last stepped the clock back, so a job that finished in that moment could get its "Processing" row stamped after its "Completed" row, and the job page showed them reversed. The clock now catches up to a slightly smaller measurement gradually instead of stepping back; a real correction (a host clock found to be off) still applies at once.

### Dashboard

- **Short ids are the random tail of the id.** Job ids are UUID v7, so their first 8 hex digits are the creation time and jobs created close together showed the same short id. The short form is now the last 8 characters, still a literal substring of the full id for searching.
- **The Completed and Deleted badges in the Jobs sidebar show all-time totals** (the `stats:succeeded` and `stats:deleted` counters, titled "All time"), not the rows still retained, which shrink as `JobExpirationTimeout` removes jobs. The lists' "N total" still counts retained rows, with an info icon on the Completed and Deleted pages that says so.

### Less allocation on an idle server

The heartbeat reads the process's working set and CPU time without building a `Process` object on every beat, its statement is prepared once instead of on every beat, and on PostgreSQL the server-task lease statements and the heartbeat bind their parameters by position, so Npgsql no longer rewrites their text on each run. Same statements and results; no migration and no configuration change. A new page, [Memory Footprint](./operations/memory.md), covers what a server adds to a process and the runtime settings that reduce it.

### Upgrading

- **One migration:** the two bridge tables, `received_message` and `sent_message`, are always in the schema. Add a migration (for example `dotnet ef migrations add WarpBridgeMessages`) and apply it before deploying servers of this version. It is additive: it only creates the two tables and their indexes, and nothing writes to them until a bridge is registered.
- **No breaking source change.** No public type or member of 8.5.1 was removed, renamed or made less visible; the new API (`IBridgeBroker`, `IBridgeMessageMapper`, `IBridgeQueueQueryService`, `[RegistersJobHandler]`, `ErrorSource.Bridge`, the `ReceivedMessageRetention` and `SentMessageRetention` settings) is additive.
- **No configuration change required.** The two new retention settings have defaults (4 days and 1 day).
- **`Moberg.Warp.Bridge.Aws` is optional.** Add it only to use the SQS / SNS bridge; without it nothing changes at runtime.

## 8.5.1

*2026-12-03*

### Dependencies

Clears all 23 open Dependabot alerts, all in the two npm lockfiles. The dashboard bundle in `Moberg.Warp.Dashboard` picks up **react-router 7.18.2 → 7.18.7** (`react-router-dom` raised to `^7.18.7`), clearing six advisories. The dashboard is a client-only declarative `BrowserRouter` with no SSR, data routers or RSC, so one of them reaches it: **polynomial-time ReDoS in route matching on trailing slashes** (`GHSA-x8j4-g9rr-8j87`, high), where a crafted URL could stall the viewer's own browser tab. The other five need a server-rendered router or `redirect()`, which the dashboard does not use (`GHSA-7m2v-44vx-v55w`, `GHSA-2rq8-3rm6-2w8f`, `GHSA-qhgm-jj2j-75wj`, `GHSA-8wpx-2pj4-ggvx`, `GHSA-mjj8-rxh9-q8f5`). The rest are build and docs tooling that ships in no package: **minimatch**, **cross-spawn**, **ws** in `src/ui`; **ws**, **http-proxy-middleware**, **webpack-dev-middleware**, **cross-spawn**, **terser** and **websocket-driver** in `website` (websocket-driver through an override, because `sockjs` under Docusaurus's dev server still pins `^0.7.4`).

## 8.5.0

*2026-12-02*

**Less worker overhead per job.** A dispatcher worker spends less on each job outside your handler: the claim no longer goes through EF Core's query pipeline, a job's per-type statistics travel as one record instead of a dozen counter keys, and ids no longer cost a system call each. Measured on an 8-vCPU Linux VM (8 servers × 16 workers, 100,000 jobs, PostgreSQL): **18% less worker CPU per job** with an empty handler, **11–14% less allocated per job** and fewer garbage collections. With a handler that does real work, worker CPU per job is unchanged, because the handler dominates. Jobs per second do not change: the statements and commits per job are the same. **No migration**, no configuration change and no breaking API change; one new public type, `JobRowQuery`, which the providers use to run their claim.

### Less CPU per job

- **The claim skips EF Core's query pipeline.** Each claim ran through `FromSqlRaw(...).ToListAsync()`, which spent about 40% of the claim's CPU outside the statement: hashing the query for EF's cache, rebuilding the command from the parameter values, building the row reader. The claim now sends the same statement with the same parameters through EF's relational command, so interceptors and diagnostics still see it, and reads the rows with setters built once per model from the entity's column mappings. The SQL is unchanged on both providers. In single-worker mode the claimed job is still tracked.
- **One statistics record per job.** Every finished job built 12 to 20 counter keys for the per-type and per-handler statistics, each holding the job's assembly-qualified type and handler names, and the completion write hashed them all again to sum them. A job now carries one record (type, handler, outcome, duration, application). The group's completion write sums the records and spells out each distinct one once. The keys and their values are exactly as before, so the dashboard and stored statistics do not change.
- **Ids without a system call each.** Job and log ids are still UUID version 7 (time-ordered, the same layout as `Guid.CreateVersion7`), but their random part comes from a per-thread buffer filled from the cryptographic generator a few hundred ids at a time. A job read from the database no longer generates an id that its row then overwrites: `Job.Id` is generated the first time it is read without having been set.

No migration, no configuration change.

### Upgrading

- **New public type:** `Warp.Core.Data.Queries.JobRowQuery` runs a provider's SQL that returns whole job rows and reads them as `Job` entities, without EF Core's query pipeline. The built-in providers use it for the claim; a custom `IWarpSqlQueries` can use it too, or keep `FromSqlRaw`.
- **`Job.Id`** is generated when first read rather than in the constructor. A new `Job` read once keeps its id, as before; code that compared ids of two `Job` objects before reading either sees no difference.

## 8.4.0

*2026-12-01*

**Retries can decide per exception:** an `AddRetry` `Decide` callback retries on the normal schedule, retries after an exact delay (a `Retry-After` header) or fails at once without spending the remaining retries, counted under its own `stats:failed-non-retryable` reason. A new dashboard page, **System topology**, draws endpoints, schedules, messages, jobs, handlers, outbound calls and webhooks as a graph with throughput, errors and latency on every edge, from rows Warp already stores. **Less work per job in dispatcher mode:** Warp's server context is pooled, which roughly halves the allocation per job, and a busy worker group writes its completions by size and interval instead of once per claim. **Two fixes:** recurring jobs with a 6-part (seconds) cron can be registered, and `stats/history` no longer returns a 500 for a huge `hours`. **No migration** and no configuration change; one upgrade note, for custom `IWarpSqlQueries.CompleteJobsAsync` implementations, which may now be called without a transaction.

### Retry decision per exception

`AddRetry` takes a `Decide` callback that chooses, per exception, what happens to a failed attempt: `RetryDecision.Retry` (the normal schedule), `RetryDecision.RetryAfter(delay)` (exactly that delay, e.g. from a `Retry-After` header) or `RetryDecision.Fail` (fail now without spending the remaining retries, e.g. a validation error or a 4xx). The context carries the exception, attempt number, retry budget, request and handler type. A declined retry is counted under a new reason, `stats:failed-non-retryable` (`OutcomeReason.NonRetryable`), so it is told apart from a spent budget (`retry-exhausted`). Without a callback nothing changes; no migration. See [Retries](patterns/jobs.md#deciding-per-exception).

### System topology page

A new dashboard page, **Workloads → Topology**, draws the system as a graph over a time window: endpoints, recurring schedules, messages, batches, job types and handlers, outbound calls and webhooks, with "X led to Y" edges carrying throughput, error rate, p50/p95 and queue wait. One lane per application (by the application that executes a job), badges for SLO state, open circuit breakers, open issues and backlog, a compare with the previous window, and a click from any edge to the jobs behind it. It is the aggregate of the trace view and reads only the rows Warp already stores: no migration, nothing new recorded, nothing to enable. Outbound calls are attributed to jobs by trace and time, so those edges are marked approximate; the window is capped at job retention. See [System topology](features/topology.md).

`GET {prefix}/api/jobs/by-type` takes optional `from`, `to`, `handler`, `spawnedByType`, `spawnedByHandler`, `parentType` and `parentHandler` filters; without them it is unchanged. They reach `IJobQueryService` through a new default member, `GetJobsByType(BaseListRequest, JobListFilter)`, so an existing implementation of the interface still compiles (it throws `NotSupportedException` for the new filters). `WarpDashboardPage` gains `Topology` for host menu layouts.

### Less work per job in dispatcher mode

- **Less allocation.** Warp's server context is pooled: every claim, completion write and monitor tick used to build a new EF context. Counter keys are cached and a job's log and progress buffers are created only when the handler uses them. Measured with an empty handler, 100,000 jobs, dispatcher mode and prefetch off: 17.2 → 9.8 KB per job at 8 servers × 16 workers, 24.8 → 11.5 KB at 1 server × 10 workers. A handler that does real work allocates on its own, so the relative drop is smaller.
- **Fewer statements per completion write.** A write with nothing else to save sends no `BEGIN`/`COMMIT` (the completion statement is atomic on its own), and PostgreSQL binds its parameters by position, so Npgsql no longer re-parses it.
- **A busy worker group writes completions by size and interval, not once per claim.** A group used to write its buffered completions every time it had nothing left claimed; with prefetch off a busy group gets there between every two claims, so it wrote one statement and one commit per claim. It now writes at once only when it is idle (its last claim came back short, or it is paused); a busy group's completions are written when `CompletionBatchSize` is reached or after `CompletionFlushInterval` (100 ms). Locally at 2 × 4 workers: about 50 jobs per completion write instead of 2.5, and 0.45 transactions per job instead of 0.80. A lone job and the last job of a burst are still written immediately; under load a finished job can show `Processing` for up to `CompletionFlushInterval` longer.

No migration, no configuration change.

### Upgrading

- **Custom `IWarpSqlQueries` implementations:** `CompleteJobsAsync` is now called without a transaction when nothing else is saved with the completions, and must be atomic on its own: the jobs and their log rows commit together or not at all. A single statement is; an implementation that issues several statements must open its own transaction when `context.Database.CurrentTransaction` is null (the built-in SQL Server provider does). When a caller's transaction is present, join it as before.

### Fixes

- **Recurring jobs with a 6-part (seconds) cron can be registered.** `AddOrUpdateRecurringJob` accepted a 6-part expression such as `*/30 * * * * *` but then parsed it as a 5-part one and threw `CronFormatException`; the scheduler had the same bug. Registration and scheduling now share one parser that reads 6 parts as seconds + the standard five.
- **`GET {prefix}/api/stats/history` clamps `hours`** to the same range as `stats/counters/history` (1 hour to 92 days). A huge value such as `hours=2147483647` returned a 500.

## 8.3.0

*2026-11-29*

Warp now ships a **`net10.0` and a `net11.0` build** of every package, so a .NET 11 application runs on **EF Core 11** and Npgsql's EF provider 11 while a .NET 10 one keeps exactly the dependencies it had in 8.2 (EF Core 11 brings its own changes for your context, listed below). **`Warp.Adapters.Refit` works with Refit 17**, which 8.2 could not register or call. The **background writers** (call logs, custom metrics, heartbeat, seeders) **run on Warp's own context**, like the dashboard services in 8.2. **Less database work:** a waiting PostgreSQL lock takes one connection and one lock call instead of two, an idle server no longer sends empty lease claims, and SQL Server claims no longer come up short on small queues. **Quieter shutdown and server tasks:** no warning when a SQL Server push listener stops, and no first-chance exception at the end of every server-task run. **No migration** and no breaking API change; one *Behaviour change*, for application code that relied on its `DbContext`'s interceptors or logging seeing the background writes.

### .NET 11 and EF Core 11 supported

Every Warp package now ships a `net10.0` and a `net11.0` build, and NuGet picks the one that matches your project:

| Your project | EF Core | Npgsql EF provider | EFCore.NamingConventions | ASP.NET Core / Microsoft.Extensions |
|---|---|---|---|---|
| `net10.0` | 10.x | 10.x | 10.x | 10.x |
| `net11.0` | 11.x | 11.x | 11.x | 11.x |

A .NET 10 application gets exactly the dependencies it had in 8.2. Refit (minimum 11.0.1, see below for Refit 17), DistributedLock and Cronos are the same on both. No API change, and **no Warp migration**: the schema is the same under both.

When you move an application to .NET 11, EF Core 11 and Npgsql 11 bring their own changes. The ones that touch a Warp application:

- **Your next migration.** EF Core 11 now records the latest migration id in the model snapshot, so the first migration you add after upgrading also changes the snapshot. That diff comes from EF Core, not from Warp; there is no Warp schema change to pick up. Scaffolded migration classes are now named after the migration id too (`_20261201120000_AddOrders`), which an analyzer can flag as CA1707.
- **`Migrate()` with no migrations** now throws (`RelationalEventId.MigrationsNotFound`). A project that calls it on a context without migrations needs one or must suppress that event.
- **SQL Server compatibility level.** EF Core 11 generates SQL for level 160 (SQL Server 2022) unless you call `UseCompatibilityLevel`. Warp's own contexts stay on 150 under both frameworks, so Warp's SQL does not change; your own context follows your setting. On a database below 160, set it: `UseSqlServer(cs, x => x.UseCompatibilityLevel(150))`.
- **PostgreSQL version.** Npgsql's EF provider 11 generates SQL for PostgreSQL 16 by default. Warp's own contexts stay on 14 (Warp still accepts PostgreSQL 13 and later); on an older server, set yours with `UseNpgsql(cs, x => x.SetPostgresVersion(14, 0))`.
- **Microsoft.Data.SqlClient 7.** EF Core 11's SQL Server provider uses SqlClient 7, which moved Entra ID (Active Directory) authentication into the `Microsoft.Data.SqlClient.Extensions.Azure` package. Add it if your connection string uses `Authentication=Active Directory ...`.
- **Deadlocks on PostgreSQL.** Npgsql's EF provider 11 reports a serialization failure (`40001`) or deadlock (`40P01`) during `SaveChanges` as a `DbUpdateConcurrencyException` with the `PostgresException` inside. Warp handles both as failed writes, as before, not as a row another server took: a finalization that hits one is recorded as a failure, and a saga save that hits one is not retried as a version conflict. Your own code that catches `DbUpdateConcurrencyException` may now see them too.
- **`IHost.RunAsync` throws when a `BackgroundService` fails** (.NET 11). With the default `BackgroundServiceExceptionBehavior.StopHost`, a hosted service that fails already stopped the host; now `RunAsync`/`StopAsync` also rethrow its exception, so the process exits non-zero. It applies to your own hosted services; Warp's catch and log a failed write at shutdown (the `WarpBackgroundService` log flush did not, and would have made a .NET 11 host's stop throw — fixed in 8.3).

### Adapters: Refit 17 supported

`Warp.Adapters.Refit` now works with Refit 11 through 17. The package minimum stays at Refit 11.0.1, so nothing changes for hosts on Refit 11–16.

A host on **Refit 17 with Warp 8.2 or earlier** could not use the Refit adapter at all. There were two failures, both reproduced against Refit 17.0.0:

- **Registration** threw `MissingMethodException` for `HttpClientFactoryExtensions.AddRefitClient(IServiceCollection, RefitSettings, String)` at startup. Refit 17 moved `AddRefitClient` out of Refit.HttpClientFactory.
- **Every Refit call** through the adapter threw `TypeLoadException: Could not load type 'Refit.RestMethodInfo'`. Refit 17 no longer exposes that type.

8.3 registers through `AddRefitGeneratedClient` on Refit 17 and through `AddRefitClient` on earlier versions. It picks the method once, at registration, never per call. Operation names come from Refit 17's `Refit.MethodName` request option, or from `RestMethodInfo` on earlier versions. On Refit 17, Refit's own generated-client rules apply, such as JSON metadata for body types. See [Supported Refit versions](features/adapters.md#supported-refit-versions).

### Background writers also run on Warp's own context

The writers that record in the background of any `AddWarp` process now use Warp's own context too, like the dashboard and admin services in 8.2: the adapter, endpoint and client-event call logs, custom metrics (`AddMetrics`), the application heartbeat (`ApplicationName`), the dropped-record reporter, the adapter rate limiter's shared lease, and the SLO and metric-board seeders (`AddSlo`, `AddMetricBoard`). No API change and no migration. None of them ran inside your transaction, so nothing changes there.

**Behaviour change** only if you relied on your `DbContext`'s configuration seeing these writes: its interceptors, logging and execution strategy no longer apply to them, and their SQL logs at `Debug`. On PostgreSQL with a connection string they use Warp's `:warp-server` pool instead of yours (see [Connection pooling](operations/connection-pooling.md)). On a context whose provider Warp does not support for its own (EF Core in-memory or SQLite in your tests) they keep writing through your context.

### Less database work

No API change and no migration.

- **PostgreSQL locks that wait take one connection and one lock call.** A busy lock with a wait timeout (rate limiting, recurring `AddOrUpdate`) used to try `pg_try_advisory_lock`, return that connection to the `:warp-locks` pool, and take another for a blocking `pg_advisory_lock`: two lock calls and two connection resets. It now waits on one connection, which halves the statements per rate-limit acquisition (16.8 to 8.9). Locks that don't wait (sagas, the message router, server tasks, the concurrency semaphore) are unchanged, and both kinds still exclude each other.
- **An idle server no longer sends empty lease claims.** When an idle cluster task recorded its once-a-minute run, the scheduler treated it as a change and sent another lease claim that found nothing, about twelve a minute per server. It now looks again only after work, a rerun or a run request. Idle database load drops by 6% on PostgreSQL and 7–9% on SQL Server.
- **SQL Server claims are compiled for a limit of one.** SQL Server caches the job claim's plan from its first compile. Compiled on a small table, the plan scanned and sorted the queue, locking every enqueued row before picking any, so concurrent claimers skipped them and got short or empty claims on small or quiet queues (nothing was lost). The job claim and the message router's claim now carry an `OPTIMIZE FOR` hint that compiles them for a limit of one, which changes the plan, never the result.

### SQL Server DB push: no warning at shutdown

With `UseDatabasePush()` on SQL Server, stopping a host logged `Notification listener failed; reconnecting in 1s` at Warning, with a `SqlException` (`A severe error occurred on the current command`), whenever the listener was waiting for a notification. That was the listener's own wait being cancelled by the stop, not a failure. It now logs at `Debug`. The same error while the host is running still logs at Warning and the listener reconnects as before. PostgreSQL was not affected.

### Server tasks: no exception at the end of every run

Each run of a cluster-wide server task renews its lease in the background, and ending the run stopped that renewal by cancelling its wait, which threw a `TaskCanceledException` that Warp then caught. That was one first-chance exception per server-task run on every server, all day, visible in a debugger, in exception counters and in APM tools. The renewal now stops without throwing. Nothing else changes: a renewal that finds another server holding the lease still cancels the run, and a renewal that fails is logged at Warning and retried at the next one.

## 8.2.0

*2026-11-28*

Webhook deliveries are now **ordinary jobs on an ordinary queue** (your `DefaultQueue` unless `w.Queue` or `WebhookSend.Queue` names another), so you isolate them with your own `AddWorkerGroup`; executor jobs waiting on the old queue are moved automatically. The **dashboard and admin services run on Warp's own context** instead of yours. Adapter **request-body capture is bounded** and no longer buffers the request. **One migration** (additive: a nullable column on the webhook delivery table, see [Migration](#migration-82)) and no breaking API change; **behaviour changes** for webhook routing, for application code that calls the dashboard and admin services inside its own transaction, and for streamed adapter request bodies, each marked *Behaviour change* below.

### Webhook deliveries run on an ordinary queue

A webhook delivery's executor job is now an ordinary job on an ordinary queue: by default your `DefaultQueue`, drained by the workers that already run your jobs. Choose another queue for a process with `opt.AddWebhooks(w => w.Queue = "webhooks")`, or for one send with `WebhookSend.Queue`; the send's queue wins, then the process's, then `DefaultQueue`. The queue is stored on the delivery, so its retries, redeliveries and recoveries stay on it for life.

To keep slow or hanging receivers away from your job workers, put webhooks on their own queue and drain it with a worker group of its own:

```csharp
services.AddWarpServer<AppDbContext>(opt =>
{
    opt.AddWebhooks(w => w.Queue = "webhooks");
    opt.AddWorkerGroup(g =>
    {
        g.Queues = ["webhooks"];
        g.WorkerCount = 4;
        g.PrefetchCount = 0; // attempts are slow; do not hold claimed ones behind them
    });
});
```

The group's worker count is also the most attempts that server runs at once. See [Isolating webhook delivery](features/webhooks.md#isolating-webhook-delivery).

**Behaviour change.** Before 8.2 every server ran webhook deliveries whatever its `Queues` listed. Now they are ordinary jobs on `DefaultQueue` (or the queue `w.Queue` names), so a server whose `Queues` leave that queue out no longer runs them, and if no server drains it, deliveries stay `Pending`. **Fix:** include the webhook queue in `Queues` or in an `AddWorkerGroup` group on at least one server.

### Migration (8.2)

**One migration**, additive: a nullable `Queue` column (string) on the webhook delivery table. Generate it with `dotnet ef migrations add <Name>` and apply it before any 8.2 process starts. Deliveries sent before 8.2 have no queue and run on the webhook queue of the server that enqueues their next attempt.

### Upgrading

Executor jobs waiting on the `warp:webhooks` queue (first attempts not yet run, retries scheduled for later) are moved automatically: every 8.2 server's crash-recovery task moves them to its webhook queue once they are due to run, so nothing is stranded.

### Adapters: request-body capture is bounded

With `CaptureRequestBodies` on (or a forced capture), the adapter no longer reads the whole outgoing request body into memory before sending it. It keeps the first `MaxCapturedBodySize` bytes as the transport sends them, so a large upload is not buffered and a streamed request body still streams. In-memory bodies (`StringContent`, `ByteArrayContent`) are captured as before. See [Capture and PII](features/adapters.md#capture-and-pii--your-data-your-responsibility) (#365).

**Behaviour change.** A streamed body the transport never sent (the call failed before the send) is no longer captured, and a non-seekable streamed body is no longer made retryable by capture's buffering, so it behaves the same with capture on as with capture off.

### Dashboard and admin services run on Warp's own context

The dashboard's query and command services and the admin managers no longer use your `DbContext`. `AddWarp` now registers Warp's own context in every process (dashboard-only and publisher-only hosts included), the same runtime-only mirror of Warp's tables the server already uses, and these services run on it: `IJobQueryService`, `IJobLogQueryService`, `IJobGroupQueryService`, `IDashboardStatsService`, `IBackgroundServiceQueryService`, `IAdapterQueryService`, `IApplicationQueryService`, `IApplicationDeployQueryService`, `IEndpointQueryService`, `IClientEventQueryService`, `ITraceQueryService`, `IErrorGroupQueryService`, `ISloQueryService`, `IMetricQueryService`, `IMetricBoardQueryService`, `IMetricAnnotationQueryService`, `IWebhookQueryService`, `ISagaQueryService`, `IJobCommandService`, `IRecurringJobService`, `IServerCommandService`, `IErrorGroupCommandService`, `ISloCommandService`, `IMetricBoardCommandService`, `IMetricAnnotationCommandService`, `IWebhookCommandService`, `ISagaCommandService`, `IConcurrencyLimitManager` and `IRateLimitManager`. `IPublisher`, `IBatchPublisher`, `IRecurringJobPublisher` and `IWebhookDispatcher` stay on your context: staging rows in your transaction is their point. No API change and no migration. Table and column names are read from your context's model, so naming conventions keep working.

**Behaviour changes** for application code that calls these services itself:

- **They no longer take part in your transaction.** They open their own connection, so a call made inside your `BeginTransaction` neither commits nor rolls back with it, and does not see rows you have saved but not committed. On SQL Server without read-committed snapshot, a read of rows your open transaction has locked waits for that transaction. Commit first, then call the service.
- **Inside a `TransactionScope`** the second connection enlists in the scope, which escalates it to a distributed transaction. That fails on Linux and needs MSDTC on Windows. Call these services outside the scope.
- **Your context's configuration no longer applies to them:** its interceptors, its logging, its execution strategy (`EnableRetryOnFailure`) and its query-splitting setting. Their SQL logs at `Debug`, like the server's, unless `EnableServerCommandLogging` is set. Your context's **command timeout is carried over**.
- **PostgreSQL with a connection string:** a dashboard-only or publisher-only process now also opens Warp's own pool (`Application Name` ending in `:warp-server`), when one of these services is first used. It holds no idle connections at rest, and the dashboard's connections leave your pool rather than adding to it. A host that configures its context with an `NpgsqlDataSource`, and SQL Server, keep a single pool. See [Connection pooling](operations/connection-pooling.md).
- **Webhook redelivery and endpoint probes** stage the executor job on Warp's context, in the same transaction as the delivery's reset, instead of through `IPublisher`. A host that registers its own `IWebhookRedeliveryEnqueuer` is still called, but its job no longer commits in that transaction.

Your tests are not affected: when your context runs on a provider Warp does not support for its own context (EF Core in-memory or SQLite, as in [Testing apps that use Warp](operations/testing-apps.md)), these services keep using your context, so a test still reads back what it published.

The public constructors that take your context are unchanged: a service you construct yourself runs on the context you pass.

## 8.1.0

*2026-11-27*

Outbound webhook hardening and **webhook endpoint health**: endpoints that go down hold their deliveries and catch up by themselves once they are back. **One migration** (additive: five columns on the webhook delivery table, one new table and four indexes, see [Migration](#migration-81)), one binary-breaking API change (`MapWarpHttp()` returns a convention builder, so a library compiled against 8.0 that calls it must be rebuilt; see [Security hardening](#security-hardening)) and otherwise no breaking API change; **three behaviour changes for webhooks** (see below), each marked *Behaviour change* with its one-line way back. Applications can also boot their own test hosts without Warp getting in the way (`RemoveWarpHostedServices()`, `RequireDatabaseAtStartup = false`). Also **security hardening** of the dashboard, `Warp.Http`, adapters and concurrency locks, with several behaviour changes of its own; see [Security hardening](#security-hardening).

### Webhooks: bounded attempts

- **The response body is no longer buffered.** Attempts are sent with `HttpCompletionOption.ResponseHeadersRead`; only the captured prefix of the body is read (8 KiB by default, nothing when body capture is off) and the rest is never drained. Before, the whole body was buffered (up to 2 GB) before the bounded capture read.
- **New `WebhookAttemptTimeout`** on `WarpConfiguration` (default **30 seconds**) bounds the send, the response headers and the capture read. An attempt whose response headers do not arrive in time is an ordinary failed attempt, retried per the delivery's `RetrySchedule`; if only the body capture runs out of time, the status code still decides (a `2xx` stays `Delivered`). It is a cancellation token, not `HttpClient.Timeout`, so a `warp-webhooks` client you configure keeps its settings. **Behaviour change:** before, an attempt could run for the client's 100 s `Timeout`; a receiver that legitimately takes longer than 30 s now fails its attempts, so raise the setting for it. See [Attempt limits](features/webhooks.md#attempt-limits).

**Behaviour change — to go back:** `opt.WebhookAttemptTimeout = TimeSpan.FromSeconds(100)` (the old effective limit: the client's own 100 s `Timeout`).

### Webhooks: redirects are no longer followed

**Behaviour change.** The `warp-webhooks` client's default primary handler is now a `SocketsHttpHandler` with `AllowAutoRedirect = false`. A `3xx` response is the attempt's result: under the default success codes it is a failed attempt, retried per the schedule. Before, the client followed up to 50 redirects. Reasons: a `301`/`302`/`303` turns the POST into a GET, so the payload is silently dropped, and the signature headers would be re-sent to whatever host the redirect names. Point subscriptions at their final URL; a receiver that really needs redirects can turn them back on with `UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = true)`. A primary handler you register yourself keeps its own setting. See [Redirects are not followed](features/webhooks.md#redirects-are-not-followed).

**To go back:** configure the client with `UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = true)`. Do this (or, better, point the subscription at the final URL) for **any receiver behind a `307`/`308`**: it delivered before and now fails every attempt.

### Webhooks: public addresses only, on by default

**Behaviour change.** `PublicAddressesOnly` is now **on by default** in every process (before: off). A tenant-chosen webhook URL could make your servers POST to `10.x`, `localhost` or `169.254.169.254`; now the `warp-webhooks` client connects only to public addresses, and `SendAsync` throws `ArgumentException` for a URL whose host is a non-public IP literal or `localhost`. Turn it off for local development with `opt.AddWebhooks(w => w.PublicAddressesOnly = false)`. **Tests that stub the `warp-webhooks` client** with `ConfigurePrimaryHttpMessageHandler` must turn it off too: with the guard on, a non-`SocketsHttpHandler` primary handler cannot be guarded, so every attempt through it fails closed.

**Check before upgrading: a `warp-webhooks` client configured with `ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { … })`** (a proxy, client certificates for mTLS) cannot carry the guard. Warp keeps your handler — the proxy and certificates are never dropped — but **every webhook attempt fails closed** with an error naming the fix, logged once at Warning when a server with a worker starts. Move those settings into `UseSocketsHttpHandler((handler, _) => { handler.Proxy = …; handler.SslOptions.ClientCertificates = …; })`, which the guard keeps, or set `PublicAddressesOnly = false`. See [Public addresses only](features/webhooks.md#public-addresses-only).

**To go back:** `opt.AddWebhooks(w => w.PublicAddressesOnly = false)` (local development; in production prefer moving a proxy or certificate into `UseSocketsHttpHandler`).

### An enqueue wakes only the groups that drain its queue

A newly enqueued job now wakes only the local worker groups whose queues include the job's queue, in-process and on a cross-process push alike. Before, it woke every group, so with a second worker group every job a handler enqueued also sent that group to claim from its empty queue: in the handler-staged benchmark about one extra statement, command and transaction per job (fan-out stays at 8.0.0's 10.6 statements per job). A wake that names no queue, such as the push listener's reconnect drain, still wakes every group.

For code that hooks the wake: `ServerTaskSignals.SignalJobEnqueued(string? queue = null)` takes the queue, `ServerTaskSignals.SubscribeJobEnqueued(queues, wake)` subscribes to some queues only (the existing `Subscribe(ServerTaskSignal.JobEnqueued, ...)` still hears every queue), and `IDispatcherWake` gains `Signal(string? queue)`, a default method that calls `SignalAll()`, so existing implementations still compile.

### Webhooks: public-address guard details

The guard makes the `warp-webhooks` client connect only to publicly routable addresses: it resolves the host itself, drops loopback, private, link-local (cloud metadata), shared, documentation, multicast and reserved addresses, and connects to exactly the addresses that passed, so DNS rebinding and redirects cannot get around it. A refused host fails the attempt with `WebhookAddressNotPublicException`. It applies in the process that runs the attempt, so keep it on in every server that runs a worker. With an HTTP proxy the guard checks the proxy, so the proxy must enforce the policy. A `SocketsHttpHandler` you configure gets the guard and keeps its settings; any other primary handler you registered is kept, and every attempt through it fails closed with the fix in the error (and one Warning at startup). See [Public addresses only](features/webhooks.md#public-addresses-only).

### Webhooks: redeliver with a rotated secret

`IWebhookCommandService.Redeliver(deliveryId, new WebhookRedeliveryOptions { Secret = ... }, ct)` replaces the delivery's stamped signing secret in the same atomic settled→`Pending` flip, so a redelivery after a key rotation is signed with the new key. The new overload has a default implementation, so your own `IWebhookCommandService` implementations keep compiling (with a secret, the default throws `NotSupportedException` rather than signing with the old key). The dashboard's Redeliver is unchanged. See [Redelivery](features/webhooks.md#redelivery).

### Webhooks: endpoint health (opt-in)

`opt.AddWebhooks(w => w.TrackEndpointHealth = true)` tracks the health of each endpoint, where an endpoint is a delivery's `Group` (one group never marks another healthy, even on the same URL; deliveries without a group are not tracked). The choice is stamped on each delivery at `SendAsync`.

- A tracked delivery that runs out of retries is **`Parked`** (new `WebhookDeliveryStatus` value 4) instead of `Exhausted`, and the first one marks its group **Failing** (the Failing signal is the alert; the exhausted callback does not fire for parked deliveries). While the group fails, deliveries are still sent and retried; those that run out park too.
- The new `WebhookEndpointMonitor` server task probes each failing group every `WebhookEndpointProbeInterval` (5 min) by re-sending its oldest parked delivery once. Any success (the probe, a retry, a new delivery) recovers the group, and the monitor releases its parked deliveries back to `Pending`, oldest first, through the normal queue.
- Host callbacks through the new `IWebhookEndpointHealthHandler` (`w.OnEndpointHealthChanged<T>()`) and new operational events `WebhookEndpointFailing`, `WebhookEndpointRecovered` and `WebhookEndpointStillFailing` (after `WebhookEndpointStillFailingAfter`, 30 days). Warp never disables anything itself.
- "Retry now": `IWebhookCommandService.ProbeEndpoint(group)`, `POST {prefix}/api/webhooks/groups/retry?group=…` and a dashboard button.
- New settings `WebhookEndpointMonitorInterval` (30 s), `WebhookEndpointProbeInterval` (5 min), `WebhookEndpointStillFailingAfter` (30 days).

See [Endpoint health](features/webhooks.md#endpoint-health).

### Webhooks: cancel, dedupe, last attempt

- **Cancel** a `Pending` or `Parked` delivery, or all of a group's: `IWebhookCommandService.Cancel(id)` / `CancelGroup(group)`, `POST {prefix}/api/webhooks/{id}/cancel`, `POST {prefix}/api/webhooks/groups/cancel?group=…`, and dashboard buttons. New status **`Cancelled`** (value 5). See [Cancelling deliveries](features/webhooks.md#cancelling-deliveries).
- **Dedupe** (opt-in, `w.DeduplicateByEventId = true`): `SendAsync` returns the existing delivery for the same `EventId` and `Url` while it is retained. See [Deduplication](features/webhooks.md#deduplication).
- **Last attempt** (#357): `LastStatusCode`, `LastFailureReason` (`WebhookFailureReason`) and `LastAttemptAt` on every delivery, in `IWebhookQueryService`, the REST list and detail, and the dashboard. See [Last attempt](features/webhooks.md#last-attempt).

`IWebhookCommandService` gains `Cancel`, `CancelGroup` and `ProbeEndpoint` as default interface members, so an implementation of your own keeps compiling (they throw `NotSupportedException` until you implement them). **If you `switch` over `WebhookDeliveryStatus`, handle `Parked` and `Cancelled`.** `Redeliver` also accepts `Parked` and `Cancelled` deliveries (anything but `Pending`). The retention sweeps skip `Parked` deliveries, like `Pending` ones.

### Webhooks: dashboard

The endpoint table on the Webhooks page is now **Endpoint health**: state, failing since, parked count, last success and failure, success rate and p95 send-to-delivered time over 24 hours, with **Retry now** and **Cancel all**. The delivery list and detail show `Parked` / `Cancelled`, the last attempt's result, and **Cancel**.

### SLO: webhook delivery latency

New objective kind `WebhookDeliveryLatency` (value 12): at least `Percentile`% of an endpoint's deliveries delivered within `TargetValue` minutes of being sent, `Dimension` = the group or `*`. Builder: `o.AddWebhookDeliveryLatency(group, minutes, percentile: 99)`. Read from the delivery rows, so keep the window within `WebhookDeliveryRetention`. See [Webhook delivery latency](features/slo-error-budget.md#webhook-delivery-latency).

### `RemoveWarpHostedServices()` for an application's own tests

Controller and API tests that boot the app through `WebApplicationFactory` but do not exercise Warp can now start it with no database, or on EF Core in-memory: call `services.RemoveWarpHostedServices()` (`Warp.Core.Testing`) in `ConfigureTestServices`. It removes every hosted service that belongs to a Warp package (workers, server tasks, server registration, heartbeat, background-service host, flushers, seeders, dashboard push, startup checks) and keeps the app's own. Warp's hosted services are recognised by an assembly marker every Warp package carries, not by a list, so new ones are covered. Everything else stays registered: `IMediator` works, and publishing still stages `Job` rows on the app's context; nothing runs them.

If you wrote your own helper that removes hosted services whose assembly name starts with `Warp.`, replace it: a same-named extension method in scope makes the call ambiguous once you import `Warp.Core.Testing`.

See [Testing apps that use Warp](operations/testing-apps.md), which also covers tests that need jobs to run (a real database in a container).

### Starting without the database: `RequireDatabaseAtStartup`

New Core setting, default `true` (unchanged: the host refuses to start while Warp cannot reach the database). Set it to `false` and a startup step that fails because the database is unreachable (server registration, the PostgreSQL version check, the SQL Server compatibility-level check, a non-server process's instance registration) logs one Warning and the host starts. The steps retry in the background with backoff, checks first, logging at Debug; until the server is registered no worker, server task, background service, counter flush, notification listener or SLO / metric-board seeding runs, and after it registers everything starts as usual. Any other startup failure (an unsupported server version, an authentication error) still fails startup. Shutdown while waiting is clean. See [Starting without the database](operations/configuration.md#starting-without-the-database).

The provider packages coordinate this through a new public type, `WarpStartupGate` (Core); applications do not use it. `IDatabaseExceptionClassifier` gains `IsConnectionFailure` with a default implementation, so a custom provider keeps compiling. The hosts whose constructors take the gate keep their 8.0 constructors.

### Startup checks stand down on a non-relational context

The PostgreSQL time-column and server-version checks, the SQL Server compatibility-level check and the storage-type check on Warp's columns now skip, with a `Debug` log, when the application's context runs on another provider (EF in-memory in a test, for example). Before, the PostgreSQL time-column check failed the host with `Relational-specific methods can only be used when the context is using a relational database provider.`

### Migration (8.1)

Generate it with your normal `dotnet ef migrations add <Name>` and apply it before any 8.1 process starts (an 8.1 server reads and writes the new columns). It contains, all additive:

- On the webhook delivery table: `LastStatusCode` (int, null), `LastFailureReason` (int, null), `LastAttemptAt` (timestamp, null), `TrackEndpointHealth` (bool, not null, default false), `DedupeKey` (string(64), null), a unique index on `DedupeKey` (filtered to non-null values on SQL Server; PostgreSQL treats nulls as distinct), and an index on `(GroupName, Status, CreatedAt)`.
- An index on the rate-limit bucket table's `UpdatedAt` (for the stale-bucket sweep).
- A new table for `WebhookEndpoint` (key `Name`, string(200); `State`, `FailingSince`, `LastSuccessAt`, `LastFailureAt`, `NextProbeAt`, `StillFailingNotifiedAt`, `CreatedAt`) with an index on `(State, NextProbeAt)`.

A rolling deploy from 8.0 is safe after the migration: an 8.0 server ignores the new columns and never parks, and 8.0 deliveries carry `TrackEndpointHealth = false`. While 8.0 servers still run, their retention sweep treats `Parked` as settled and may delete a parked delivery once its `ExpireAt` passes (30 days after it was sent by default). Do not roll back to 8.0 while deliveries are `Parked` or `Cancelled`: 8.0 does not know those statuses.

### Security hardening

Fixes for things a caller outside your application could reach. They need no migration beyond the release's own.
Several change behaviour (marked **Behaviour change**); read those before you deploy.

#### Dashboard

- **Behaviour change: state-changing dashboard API calls need the `X-Warp-Request` header.** Every request to
  `{prefix}/api/...` other than `GET`, `HEAD`, `OPTIONS` and `TRACE`, built-in login and logout included, is
  answered `400` without it. This stops cross-site request forgery: a page on another site could make a signed-in
  browser (or any browser, against a loopback-only dashboard) post to delete-by-type, requeue, pause, cancel or
  redeliver endpoints. The dashboard UI and the `api` client handed to dashboard extensions send it; **scripts or
  tools that call the dashboard API directly must add `X-Warp-Request: 1`**, and so must an extension that calls
  the API with its own `fetch`. See [Cross-site request forgery](operations/dashboard-auth.md#cross-site-request-forgery).
- **Behaviour change: `RequireLocalRequests()` also checks the host name.** A request must come over loopback
  *and* address the dashboard as `localhost`, `127.0.0.1` or `[::1]` (any port), which defeats DNS rebinding.
  Reaching a local dashboard by machine name or a LAN address now gets 403. Also documented: behind a reverse
  proxy on the same machine that does not forward the client address, every request looks local.
- **Login throttling.** The built-in login counts attempts per IP address and per username; after 5 it locks that
  IP or username out for 30 seconds, doubling per further attempt up to 15 minutes, and answers `429` with
  `Retry-After`. A successful sign-in clears the count. In memory and per process; tune or disable it with
  `AddBuiltInLogin<T>(o => o.Throttling...)`. Like any lockout, the per-username one lets an anonymous caller
  keep a known username locked out by failing on purpose; sign-in for other usernames is unaffected. IPv6 callers
  are counted per /64. A successful sign-in clears the username's count but takes back only its own attempt from
  the IP's, and an attempt refused for its username does not count against its IP. The tracking table is bounded (10,000 keys each) and never forgets a lockout to make room;
  when it is full of lockouts, new callers go untracked in that table rather than being refused. Usernames over
  256 characters (or passwords over 1,024) get `400`. See [Login throttling](operations/dashboard-auth.md#login-throttling).
- **Behaviour change: the login cookie is always `Secure`,** with no opt-out. Browsers treat `http://localhost`
  as a secure context, so local development works as before; a built-in-login dashboard reached over plain HTTP
  at any other address can no longer sign in and must be served over HTTPS.
- A login request whose body is not a form now gets `400` instead of `500`.
- **Behaviour change: the realtime hub refuses other origins.** A hub request (negotiate or WebSocket connect)
  whose `Origin` names another host, or another port of the same host (a `Host` without a port means the
  default one), gets `403`. A browser applies no CORS to a
  WebSocket, so any page the user had open could read the live stream of a loopback-only dashboard. Requests
  without `Origin` (non-browser clients) are unaffected. Behind a reverse proxy, forward the original `Host`.

#### Warp.Http and adapters

- **`[Authorize]` / `[AllowAnonymous]` on a base handler class now apply.** Handler attributes are read with
  inheritance; before, an `[Authorize]` on an abstract base handler was dropped and the endpoint was open.
  Every `[Authorize]` in the hierarchy applies; `[AllowAnonymous]` counts only on the nearest class that declares
  any authorization attribute, so a handler's own `[Authorize]` is never opened by an `[AllowAnonymous]` on its
  base. Other attributes are still read from the handler class only. If you relied on a base class's
  authorization attribute *not* applying, move it.
- **`MapWarpHttp()` returns a convention builder** (`WarpHttpEndpointConventionBuilder`), so
  `app.MapWarpHttp().RequireAuthorization()` works. It is also an `IEndpointRouteBuilder`, so source that used
  the old return type still compiles. **Binary-breaking:** an assembly compiled against 8.0 that calls
  `MapWarpHttp` throws `MissingMethodException` until it is rebuilt against 8.1.
- **`WarpHttpOptions.ValidateAntiforgeryOnFormEndpoints`** keeps ASP.NET's antiforgery validation on form
  endpoints (default unchanged: off). `[RequireAntiforgeryToken]` on a handler class now decides for its endpoint
  either way; before, Warp's own `DisableAntiforgery()` overrode it. `AddWarpHttp(o => ...)` now applies every
  call's options to one instance; before, a second call's options were silently dropped.
- Client observability ingest truncated caller-supplied strings in quadratic time; it is linear now.
- Adapter response capture reads only the capture cap (plus one byte) instead of buffering the whole response
  first, so a huge or endless response no longer exhausts memory. With capture on, a `ResponseHeadersRead`
  caller still waits for that much of the body (or its end). Streaming media types (`text/event-stream`,
  newline-delimited JSON, `application/grpc*`, `multipart/x-mixed-replace`) are no longer captured at all, so
  those feeds are not held back; leave capture off for other long-poll endpoints.

#### Core

- **Mutex and semaphore lock names no longer overlap.** A key at a limit above 1 now uses the semaphore name
  `warp:concurrency-semaphore:{key}` (was `warp:concurrency:{key}`, which a limit-1 key still uses). On PostgreSQL
  `[Mutex("tenantA:0")]` used to take slot 0 of `[Semaphore("tenantA", N)]`; on SQL Server `[Mutex("k")]` and
  `[Semaphore("k", N)]` shared one ticket pool. Both are independent on both databases now. Slot names never
  collided across semaphore keys (PostgreSQL slots are `{name}:{index}`; SQL Server's tickets carry a hash of the
  full name), so `[Semaphore("t1", 2)]` never took slots of `[Semaphore("t", 12)]`; 8.1 adds tests on both
  databases that pin this.

  **Rolling upgrade:** mutex lock names are unchanged, so a `[Mutex]` key stays exclusive throughout. A semaphore
  key does not: an 8.0 server takes slots of the old name and an 8.1 server slots of the new one, so while both
  run, a `[Semaphore("k", N)]` key can run up to 2 × N jobs at once. **If a semaphore limit must hold exactly,
  stop every 8.0 server, or drain jobs that carry a semaphore key, before any 8.1 server processes them.** After
  the upgrade, changing a key's admin limit between 1 and more than 1 moves it to the other lock name, so jobs
  already running under the old limit are not counted against the new one until they finish.
- **Stale rate-limit buckets are deleted.** `RateLimitBucket` rows were never removed, so per-tenant or per-user
  keys grew the table forever. `ExpirationCleanup` now deletes rows idle for 8 days with no Wait-mode cursor ahead
  (batched, capped per tick) through the index on `RateLimitBucket.UpdatedAt` that this release's
  [migration](#migration-81) adds. Adapter buckets are kept. A key whose window is longer than 7 days, possible only
  through `WithRateLimit` on 8.0 or a host-registered `IRateLimitManager`, can be reset after 8 idle days.
- **Behaviour change: `WithRateLimit(...)` rejects a window over 7 days**, as `[RateLimit]` always has. The
  cleanup above relies on that cap.

## 8.0.0

*2026-11-25*

Major release with **a much faster worker and much less database work**, **dispatcher mode as the default** (`UseDispatcher = true`; set it to `false` to keep 7.x's single-worker mode), **one breaking change in behaviour** (job and message handlers must save their own `DbContext`), **one migration** (additive columns, one new table, and four job indexes rebuilt as partial), and a few breaking API changes, mostly for custom providers. A rolling deploy from 7.7 is supported: the parts that changed how servers coordinate are bridged to 7.7 for one release. Read [Upgrading to 8.0](operations/upgrading-to-8.md) before you deploy.

### Breaking: handlers save their own DbContext

In 7.x, after a job or message handler returned, the worker resolved the handler scope's `DbContext` and called `SaveChangesAsync` on it. In 8.0 the worker never resolves or saves your `DbContext`. Building that context for every job, even for handlers that never touched the database, was most of what the worker allocated per job.

A handler that changes entities, or stages jobs through `IPublisher` / `IBatchPublisher`, and returns without saving now loses that work, and the job still completes. Staged jobs that were not saved produce a Warning when the scope ends (`WarnOnUnsavedStagedJobs`, on by default, now also in handler scopes). Entity changes that were not saved are dropped with no log line.

Add the save at the end of the handler:

```csharp
order!.Status = OrderStatus.Shipped;
await publisher.Enqueue(new SendShippingEmail(message.OrderId));

await publisher.SaveChangesAsync(cancellationToken); // 7.x did this for you; 8.0 does not
```

The fix is compatible with 7.x, where the worker's own save then finds nothing left to write. **Ship it on 7.7 before you deploy 8.0**: during a rolling deploy a 7.7 worker still saves for the handler and an 8.0 worker does not. Saga handlers are not affected; the saga proxy still saves for them. See [Handlers save their own DbContext](operations/upgrading-to-8.md#handlers-save-their-own-dbcontext).

### A faster worker and less database work

**Claiming jobs (dispatcher mode)**

- A dispatcher whose worker group is full waits for a worker to free a slot instead of sleeping 10 ms and polling again, and settles briefly so one claim covers every slot a burst of quick jobs frees.
- Claimed rows are loaded without change tracking.
- **PostgreSQL keeps the claim on the claim index after a burst.** When a queue the last `ANALYZE` saw (nearly) empty suddenly filled, the planner chose the dashboard's index plus a sort: about 23 ms and 22,000 buffers per claim instead of 0.7 ms, until autovacuum analyzed the table. The claim now turns sorting off for its own command only. This was present in 7.7.
- **A claim starts at a watermark while claims come back full**, so it no longer re-reads the index entries earlier claims emptied. A head read at least once a second still finds a row that became claimable behind it.

**Running and finishing jobs**

- **Nothing is written between a job's claim and its handler.** The "Processing" log row is written with the running-job monitor's first flush (about 1 s) or with the completion, whichever comes first.
- **One loop per worker group watches all its running jobs**: one statement renews every running job's keep-alive and reads cancellations, where each job used to have a monitor of its own.
- **Completions are written per worker group in one statement** (dispatcher mode). The group's workers share one buffer, written by one flusher when it holds `CompletionBatchSize` jobs, when its oldest entry has waited `CompletionFlushInterval`, or as soon as the group has nothing left running. Workers go back to their next job instead of waiting for the write. PostgreSQL writes the jobs and their log rows in one statement with arrays, SQL Server with `OPENJSON`.
- **Jobs run through the source generator's typed dispatch** instead of reflection. Reflection stays as the fallback for types the generator did not see.
- **The addon stores** (concurrency, rate limit, circuit breaker) use Warp's own context, opened only for a job that needs it.
- **Job, job-log and call-log ids are time-ordered (UUID version 7).** On PostgreSQL, inserts land on the newest pages of the primary-key index instead of random ones. On SQL Server they behave like the random ids they replace.
- **Four job indexes are partial** (see [Schema change](#schema-change-one-migration-with-four-index-rebuilds)), so most state changes write fewer index entries.

**Orchestration and server tasks**

- **The Orchestrator checks only the parents a finished job names.** It used to check every batch and message in flight on almost every job completion (10,924 pages per pass with 1,000 messages in flight on PostgreSQL). A finished, deleted or crash-recovered job now names its parent. Every parent is still checked once per `OrchestrationInterval`.
- **Two Orchestrator queries no longer walk dead rows.** The "which parents are ready" query read 10,004 pages per call on a table with no batch or message in it (now 6), and continuation activation read every completed row once per awaiting row (5,063 pages per call; now each distinct parent once). Both were present in 7.7. SQL Server was not affected by the first.
- **Cluster-wide server tasks run once per tick for the whole cluster.** Each task with a lock key has one row in the new `ClusterTask` table, and one statement per server claims every due task with a lease. Before, every server took every task's lock on every interval, so idle database load grew with the number of servers. Idle runs write nothing. An idle server issues 3.75 statements a second on PostgreSQL, against 8.14 in 7.7.0, and a second idle server adds about 2 a second where it added 8. At most two timer-driven tasks run at once on a server, so they hold at most two connections; the Orchestrator and the MessageRouter never wait for them.
- **A signal-woken server task runs at most once per `ServerTaskSignalInterval`** (new, default 500 ms). Wakes in between fold into one pass, cluster-wide.
- **On PostgreSQL, server work opens on a pool of its own** (`Application Name` suffixed `:warp-server`) without the connection reset, so a checkout no longer costs a `DISCARD ALL`.

**Waking workers**

- **Any save of your `DbContext` wakes workers.** In 7.7 only `IPublisher.SaveChangesAsync` / `IBatchPublisher.SaveChangesAsync` announced new jobs; a plain `db.SaveChangesAsync()` after `Enqueue` committed them silently and workers found them on their next poll, up to 5 minutes later with `UseDatabasePush()`. An EF Core interceptor on your context now announces every committed save; inside an explicit transaction it waits for the commit, and a rollback announces nothing. With `UseDatabasePush()`, other servers are told by a hosted relay, one notification per queue per batch.
- **SQL Server push reaches every listening process.** 7.7 used one shared Service Broker queue, which handed each notification to one random process and lost the wake when that process had no workers. Each listening process now has its own queue, conversations are ended, and queues left by dead processes are swept.

**Measured against 7.7.0** by the perf workflow: both versions on the same CI runner in the same job, PostgreSQL 18.7 and SQL Server 2025 in containers capped at 2 CPUs and 4 GB, each case run 3 times; the median is shown. Statements and WAL are counted by the database. Speed is 8.0's jobs per second over 7.7.0's within the same run.

| Scenario | Statements per job | WAL per job (PostgreSQL) | Speed |
|---|---|---|---|
| Dispatcher · PostgreSQL | 10.34 → 2.23 | 4,229 → 3,132 B | 2.89× |
| Dispatcher · SQL Server | 3.74 → 0.21 | | 1.98× |
| Single-worker · PostgreSQL | 13.96 → 9.11 | 4,068 → 3,088 B | 1.24× |
| Single-worker · SQL Server | 4.45 → 3.09 | | 1.17× |
| Completion batching, batched (50) | 10.62 → 2.24 | 4,228 → 3,123 B | 2.54× |
| Large payloads | 9.87 → 2.16 | 9,049 → 7,945 B | 2.31× |
| Two servers, dispatcher · PostgreSQL | 11.32 → 2.52 | 4,425 → 3,354 B | 1.36× |
| Two servers, dispatcher · SQL Server | 4.18 → 0.57 | | 1.92× |
| Failing jobs | 15.06 → 10.11 | 5,792 → 3,938 B | 1.20× |
| Retries | 42.95 → 28.15 | 15,283 → 10,404 B | 1.32× |
| Message routing | 10.97 → 7.79 | 4,060 → 3,364 B | 1.29× |
| Batches and continuations | 13.91 → 9.13 | 4,239 → 3,692 B | 1.02× |
| Scheduled backlog | 14.03 → 9.12 | 4,724 → 3,655 B | 1.36× |
| Mutex, heavy contention | 39.11 → 30.42 | 6,741 → 5,766 B | 1.10× |
| Long-running jobs, dispatcher · PostgreSQL | 50.38 → 17.51 | 10,430 → 9,214 B | time-bound |
| Long-running jobs, single-worker · SQL Server | 21.31 → 4.64 | | time-bound |
| Publishing, save after every job | 5.01 → 5.01 | 1,265 → 987 B | 0.96× |

Idle, per second (the cost of a running Warp that has no work):

| | Statements | Peak connections |
|---|---|---|
| One server · PostgreSQL | 8.14 → 3.75 | 24 → 12 |
| One server · SQL Server | 4.28 → 3.28 | 10 → 8 |
| Two servers · PostgreSQL | 16.25 → 5.73 | 47 → 13 |
| Two servers · SQL Server | 8.46 → 5.59 | 14 → 8 |

Under load, Warp now holds fewer database connections in every dispatcher scenario: 25 → 6 at peak in dispatcher mode on PostgreSQL, 36 → 12 with two servers. Single-worker mode still holds about one connection per worker. The runs: [3 repeats](https://github.com/moberghr/warp/actions/runs/45594802008), [connections](https://github.com/moberghr/warp/actions/runs/45609178782).

Speed on a shared CI runner moves between runs, and time-bound scenarios (long-running jobs, rate limits, recurring firings) are paced by the clock rather than by Warp; the statement and WAL columns are the reliable ones.

### Fixes in this release

- **A run whose job was taken back can no longer write over the new run.** `StaleJobRecovery` can take a job back while its handler still runs (a long pause, lost keep-alives), and a claim can then take it again. The old run could still complete the row or renew it. Every claim now stamps a fresh `Job.RunId`, and every completion and renewal compares it, including a re-claim by the same worker and single-worker mode, which had no guard at all. Full protection needs every server on 8.0.
- **Clock skew between servers.** A server whose clock was ahead of the others requeued their running jobs, removed live servers and fired scheduled jobs early. The heartbeat now writes the database's time and measures each server's offset from it, and server components work on the database's clock (`DatabaseClock`). Past `ClockSkewWarningThreshold` (default 1 s) the server logs a Warning, raises a `ClockSkewDetected` operational notification once per excursion, and the dashboard flags it. The offset is measured only while `HealthCheckInterval` is set. See [Clock skew between servers](operations/crash-recovery.md#clock-skew-between-servers).
- **Bulk requeue on SQL Server could deadlock.** Two concurrent `BulkRequeueJobs` calls could take a row and an index key in opposite orders when SQL Server ran the update through a secondary index. The rows are now locked in id order first.
- **A claimed batch starts oldest first.** The database returned a batch claim's rows in no particular order, so a newer job could start before an older one.
- **A job ended by its total timeout always counts as a missed deadline**, whatever the clock reads at finalization.
- **`CancellationMode` is cleared on the row** when a single-worker job finishes.

### Rolling deploy from 7.7

7.7 and 8.0 servers can run side by side. For this release only, 8.0 bridges what changed:

- **Server tasks**: while a 7.7 server is alive, an 8.0 server also takes the task's old lock around each run, so a task never runs on an old and a new server at once.
- **SQL Server push**: 8.0 also sends to 7.7's shared Service Broker service and passes what 7.7 processes put on the shared queue on to every 8.0 listener.
- **Clocks**: while a 7.7 server is alive, 8.0 servers measure the offset but do not apply it, and write their own time, as 7.7 did.

The bridges are removed in the release after 8.x, so do not skip 8.x when upgrading from 7.x. Apply the migration before any 8.0 process starts, for every tier: an 8.0 server fails at startup without it, and an 8.0 publisher fails every publish. On a large job table, rebuild the four indexes with `RecreateWarpJobIndexesOnline` instead of the generated drop-and-create, which locks the table for all four builds. See [Rolling deploy](operations/upgrading-to-8.md#rolling-deploy-77-and-80-side-by-side) and [The migration](operations/upgrading-to-8.md#the-migration).

### Behaviour changes

1. **Handlers save their own `DbContext`** (above).
2. **Dispatcher mode is the default.** `UseDispatcher` now defaults to `true`: one dispatcher per worker group claims jobs in batches and the group's completions are written in batches. In the [Warp vs Hangfire](performance/warp-vs-hangfire.md) run (with `PrefetchCount = WorkerCount`) it issued 0.22 statements, allocated 15 KB and held 5 connections per empty job, against 7.03, 130 KB and 14 in single-worker mode, and drained 20,000 jobs in 2.1 s against 11.2 s; with the 8.0 default of no prefetch an empty job costs about 0.46 statements. What changes for a server that relied on the old default: a finished job shows `Processing` until its batch is written, and after a crash a job whose completion was still buffered runs again (see 5). Prefetch is off by default: `PrefetchCount` unset now means 0 (it meant `WorkerCount` in 7.x, also for servers that already ran the dispatcher), so a job is never held on one server while another server's workers are idle; set `PrefetchCount` to buffer jobs ahead for more short-job throughput, at the cost that a prefetched job waits behind its own server's running jobs and waits for crash recovery if that server dies. To keep the old mode set `opt.UseDispatcher = false`. Database push stays opt-in (`UseDatabasePush()`).
3. **A continuation or a routed message can wait up to `ServerTaskSignalInterval`** (500 ms) before the Orchestrator or the message router picks it up. Lower it, or set it to `null`, to trade database load for latency.
4. **The "Processing" log row is deferred.** A short job's "Processing" row appears when it completes, and a job whose process dies before the first monitor flush has none. In dispatcher mode, until a running job's first keep-alive, its `CurrentWorkerId` is its worker group's id.
5. **Dispatcher completions are written per worker group.** A finished job reads as `Processing` until its group's buffer is written (50 jobs, 100 ms, or the group going idle). A crash with completions still buffered leaves those jobs `Processing`, and `StaleJobRecovery` runs them again unless they are `[NoRestart]`. A graceful shutdown writes everything buffered, within a budget of 5 s.
6. **Dispatcher workers wait for a slow completion write.** Once a group holds 4 × `CompletionBatchSize` unwritten completions (never fewer than 200), its workers wait for the write in flight before taking the next job. With a healthy database this is not reached.
7. **Single-worker mode discards a finalization whose row was taken back** (reclaimed or deleted while the run held it), with an Information log line, instead of recording it as a handler failure.
8. **A handler that throws synchronously** surfaces its own exception rather than a `TargetInvocationException`.
9. **Job, job-log and call-log ids are UUID version 7** (time-ordered) instead of random. They are still plain `Guid` values, and old and new ids mix in one table.
10. **Server task runs are recorded differently.** A `ServerLog` row is written only for a run that did work or failed, and carries the task's name. The `ServerTask` table is no longer read or written. The heartbeat has no task row on the dashboard (`Server.LastHeartbeatTime` is its record), and the server page lists the cluster-wide tasks with their schedule and the server running them. A 7.7 dashboard shows no tasks for 8.0 servers.
11. **Server task intervals are cluster-wide**: each task's interval is the one set by the server that registered last.
12. **Cross-process push notifications need a running host.** With `UseDatabasePush()`, notifications for published jobs are sent by a hosted service off the saving thread. A process that publishes but never starts its hosted services sends none; other servers find its jobs by polling.
13. **PostgreSQL: a third connection pool.** Server work uses its own pool (`:warp-server`) beside your context's pool and the lock pool (`:warp-locks`), which raises peak connections per process. Hosts that pass their own `NpgsqlDataSource` keep the shared pool. Check `max_connections` before the deploy.
14. **PostgreSQL 13 or newer.** The claim stamps each run with `gen_random_uuid()`, built in from version 13. An 8.0 server checks the version when it starts and refuses to start on an older one. A publish-only process is not checked.
15. **PostgreSQL: legacy timestamp mode is refused.** A process using the PostgreSQL provider refuses to start, naming the columns, while any of Warp's time columns is mapped to a type other than `timestamp with time zone` (the `Npgsql.EnableLegacyTimestampBehavior` switch).
16. **SQL Server: compatibility level 130 or higher.** An 8.0 server refuses to start below it, with the `ALTER DATABASE` statement to run. A publish-only process is not checked.
17. **SQL Server with `UseDatabasePush()`: the application's login needs `CREATE QUEUE` and `CREATE SERVICE`.** Each listening process now creates its own Service Broker queue and service when it starts (7.7 used one shared queue a DBA could create ahead). Members of `db_ddladmin` and `db_owner` have the permissions. Without them push is disabled for that process, which logs the setup failure and finds work by polling, at up to `MaxPollingInterval` (5 minutes with `UseDatabasePush()`).
18. **Batches**: the dashboard's batch list shows each batch's name and queue. A batch published without a name shows `—`.

### Schema change: one migration, with four index rebuilds

Run your normal `dotnet ef migrations add <Name>`. It contains:

- **one new table:** `cluster_task` (primary key `name`);
- **new nullable columns:** `job.run_id`, `server.coordination_version`, `server.clock_offset_ms` and `server_log.task_name`;
- **four job indexes dropped and created again with a filter:** (`kind`, `current_state`, `queue`, `schedule_time`) for Enqueued rows, (`current_state`, `schedule_time`) for Scheduled rows, (`parent_job_id`, `current_state`) where `parent_job_id IS NOT NULL`, and (`expire_at`) where `expire_at IS NOT NULL`.

The `server_task` table stays in the schema but is no longer used. Nothing is dropped or renamed, and 7.7 binaries run on the new schema.

Apply the migration before any 8.0 process starts. The columns and the table are cheap; the index rebuilds are not. EF Core runs them inside the migration's transaction, so the job table stays locked through all four builds. On a large job table either apply it in a quiet window or replace the generated `DropIndex`/`CreateIndex` pairs with `migrationBuilder.RecreateWarpJobIndexesOnline(TargetModel)` (`CREATE INDEX CONCURRENTLY` on PostgreSQL, `ONLINE = ON` on SQL Server editions that support it). See [Option 2: edit the migration to build the indexes online](operations/upgrading-to-8.md#option-2-edit-the-migration-to-build-the-indexes-online).

### API changes

**Breaking:**

- **`IBatchPublisher.StartNew` and `ContinueBatchWith` take an optional `queue`**, applied to the batch and every item (`null` keeps `DefaultQueue`). Callers compile unchanged but must be recompiled; implementations and mocks need the new parameter.
- **`IWarpSqlQueries<TContext>`** (custom providers only): `ClaimEnqueuedJobsAsync` takes a `ClaimWatermark? watermark` and `HeartbeatAsync` a `bool writeLocalTime`, both before the cancellation token. New required members: `LockJobsByIdWaitAsync`, `CompleteJobsAsync`, `RenewRunningJobsAsync`, `ClaimClusterTasksAsync`, `RequestClusterTaskRunAsync`, `RenewClusterTaskLeaseAsync`, `CompleteClusterTaskAsync` and `RegisterClusterTasksAsync`. Every claim must write a fresh `Job.RunId`, and the completion and renewal statements must compare it. See [API changes](operations/upgrading-to-8.md#api-changes).
- **`RateLimitStore<TContext>` and `CircuitBreakerStore<TContext>` are no longer public.** `IRateLimitStore` and `ICircuitBreakerStore` remain. A custom `IRateLimitManager` or `IConcurrencyLimitManager` you register still decides a job's limit, as in 7.x.
- **`WarpDispatcherWorker<TContext>`'s constructor is no longer public.**
- **`WarpEventType.ClockSkewDetected = 9`** is new. A notifier that switches over every event type needs a case for it.

**Additive:**

- `WarpConfiguration.Mediator` (`WarpMediatorOptions`): `opt.Mediator.ScopePerSend = true` runs every `IMediator.Send` and `CreateStream` in its own DI scope, for Blazor Server, where every send from a circuit otherwise shares one scoped `DbContext`. Off by default. `ISendScopeInitializer` carries scope-bound state (tenant, acting user) into the new scope; `ISendScopeBypass` lets `Warp.Http` keep the request's scope. See [A scope per send](patterns/requests.md#a-scope-per-send-blazor-server).
- `WarpServerConfiguration.ServerTaskSignalInterval` (500 ms) and `ClockSkewWarningThreshold` (1 s).
- `Job.RunId`, `Server.CoordinationVersion`, `Server.ClockOffsetMs`, `ServerLog.TaskName`, the `ClusterTask` entity, `ClockOffsetMs` on the server and instance read models, and `ClockSkewDetectedEvent`.
- `DatabaseClock` (a `TimeProvider` corrected by the measured offset) and `HeartbeatResult.DatabaseUtcNow`.
- `WarpJobIndexes` and the `RecreateWarpJobIndexesOnline` migration extension in both provider packages.
- `WarpDatabaseConnection<TContext>`, `DrainService<T>` (the base of `EndpointCallFlusher` and `ClientEventFlusher`), and the provider-facing types `ClaimWatermark`, `JobRunOwner`, `ClusterTaskClaims`, `ClusterTaskState`, `ClusterTaskCompletion` and `ClusterTaskRegistration`.
- `GeneratedJobDispatch` and `WarpGeneratedHandlerRegistry.AddJobDispatch`, called by generated code.
- `PublishedBatch.Queue` on `InMemoryPublisher`, and the meter `warp.notifications.dropped` for notifications the relay had to drop.

### Upgrading from 7.7.x

1. Make every job and message handler that changes entities or stages jobs call `SaveChangesAsync`, and ship that on 7.7 first. See [Handlers save their own DbContext](operations/upgrading-to-8.md#handlers-save-their-own-dbcontext).
2. Generate the migration and decide how to apply the four index rebuilds. See [The migration](operations/upgrading-to-8.md#the-migration).
3. Apply it before any 8.0 process starts. See [Order of the deploy](operations/upgrading-to-8.md#order-of-the-deploy).
4. PostgreSQL: check the server is version 13 or newer, remove Npgsql's legacy timestamp switch if you use it, and check `max_connections`. SQL Server: check the compatibility level is 130 or higher, and with `UseDatabasePush()` grant the application's login `CREATE QUEUE` and `CREATE SERVICE`. See [PostgreSQL](operations/upgrading-to-8.md#postgresql) and [SQL Server](operations/upgrading-to-8.md#sql-server).
5. Check the clock difference between your application hosts and the database.
6. If you implement `IWarpSqlQueries`, `IBatchPublisher` or a notifier, read [API changes](operations/upgrading-to-8.md#api-changes).
7. Servers that did not set `UseDispatcher` switch to dispatcher mode. Set `opt.UseDispatcher = false` to keep single-worker mode. See [Dispatcher mode is the default](operations/upgrading-to-8.md#dispatcher-mode-is-the-default).
8. Roll the servers. Use sticky sessions for the dashboard during the roll, or reload the page once it is done.

## 7.7.0

*2026-11-20*

Minor release with **an additive schema change (you generate one migration)**, **behaviour changes in rate limiting and concurrency control**, and no breaking API change. A rate-limited backlog in `Wait` mode no longer re-runs at every window, refused jobs cost far less database work, and a bug that made admitted rate-limited jobs run one at a time is fixed. Read [Upgrading](#upgrading-from-76x) first.

### Rate limit: a throttled backlog no longer re-runs every window

Every job a full key refused in `Wait` mode used to be rescheduled to the **same** instant, the moment the key reopened. The whole backlog woke together, `count` of it got in, and the rest ran again only to be refused again, at every window: a backlog of B jobs at C per window ran about B²/2C times. 30,000 jobs behind 200 per minute meant roughly 2.2 million executions to complete 30,000.

- **Each throttled job gets its own slot** from one cursor on the bucket row, shared by the whole cluster. `Fixed` windows bring jobs back `count` at a time at the start of each following window; `Sliding` and `TokenBucket` space them `perSeconds / count` apart. Each throttled job now runs about once.
- **A key known to be full is refused from memory.** Once a check says a key reopens at T, later jobs on that key are refused until T without the lock, the override lookup or the bucket read. It is safe across servers: other servers can only use capacity up, never give it back.
- **Fixed: the rate-limit lock was held while the handler ran.** It is now released after the check, as documented. Before, admitted jobs on a key ran one at a time and every other worker waited on the lock for the handler's whole duration.

Measured on 2,000 jobs at 100 per 10 seconds (PostgreSQL, 16 workers): refused runs per completed job **7.66 → 0.95**, database statements per job **314 → 60**, time workers spent waiting on the key's lock **19.4 → 3.9 minutes**. The CI benchmark's backlog case went from 200.8 to 60.6 statements per job. See [How `Wait` spreads a backlog](/docs/features/rate-limit#how-wait-spreads-a-backlog).

### Mutex and semaphore: refusals without a round trip

When this process already holds every slot of a key (taken with the same limit), the next job on that key is refused without asking the database. The answer is exact: every slot counted is a real database hold. Slots held by other servers still go to the database as before.

### Behaviour changes

1. **`Wait`-mode rate-limit reschedules are spread out.** Throttled jobs on one key no longer share one `ScheduleTime`; each comes back at its own slot. A newly published job that finds spare capacity still runs at once, so the order is not strictly FIFO.
2. **Windows shorter than `ScheduledActivationInterval`** (10 s by default) take one window's worth of jobs per activation tick, which keeps each job to about one run but drains slower than the limit allows: 50 per 2 s delivers 5 jobs a second with the default interval. To get the full rate, set `ScheduledActivationInterval` to the window or less. Windows of 10 s or longer, such as per-minute limits, are not affected. See [the example](/docs/features/rate-limit#how-wait-spreads-a-backlog).
3. **Raising or removing a rate-limit override** applies at once on the server that makes the change and within about **5 seconds** on the others. During those seconds `Skip`-mode jobs on that key can be deleted although the new limit would have admitted them; `Wait`-mode jobs are only rescheduled.
4. **Admitted rate-limited jobs run concurrently.** With the lock fix above, a key admitting `count` jobs now runs them side by side instead of one at a time.
5. **Mutex `Wait` jobs are refused sooner** when this process holds the key, so a refused job goes back to the queue sooner and is claimed again more often while the holder runs.

### Schema change: one additive migration

Run your normal `dotnet ef migrations add <Name>` and apply it:

- **one new nullable column on `rate_limit_bucket`:** `next_slot_utc`.

Nothing is dropped or renamed. Apply the migration before the new version runs: the new binaries read the column. Old binaries ignore it, so a rolling deploy is safe once the migration is applied.

### API additions

Additive only: `RateLimitBucket.NextSlotUtc`, `IRateLimitStore.SetNextSlotAsync` (default-implemented, so a custom store keeps compiling and works as before, without backlog spreading), and the span attributes `warp.rate_limit.cached` and `warp.concurrency.local`.

### Upgrading from 7.6.x

1. Generate and apply the migration (above) before deploying.
2. If you use a rate-limit window shorter than 10 seconds in `Wait` mode, lower `ScheduledActivationInterval` to the window or less.
3. If you raise rate-limit overrides during a burst of `Skip`-mode traffic, expect up to 5 seconds before every server applies it.
4. Nothing else needs to change.

## 7.6.0

*2026-11-19*

Minor release with **an additive schema change (you generate one migration)**, **three small behaviour changes in SLO seeding and the SLO API**, and no breaking API change. It finishes the metrics work started in 7.5.0: Warp now records each deploy, tells a CI step whether a release is healthy, gives you named dashboards (boards) of value, chart and SLO tiles, two more SLO kinds, notes on charts, and observability for your own controllers. Read [Upgrading](#upgrading-from-75x) first.

### Deploy history and the post-deploy verdict

- **Deploys are recorded.** The first instance of an application that starts with a version not seen before for that application and environment records an `ApplicationDeploy` row. It needs `ApplicationName` and `ApplicationVersion`; nothing is recorded without them. The Applications page shows the history, and the metric page draws deploy markers and offers "since last deploy". Kept forever by default; `ApplicationDeployRetention` sets an age limit, and the newest deploy of each application and environment is never deleted.
- **The verdict answers "is this release healthy?" for a CI step.** `GET {prefix}/api/applications/verdict?application=<name>[&version=][&environment=][&minWindowMinutes=][&minCoverage=][&board=]` returns `pass`, `warn`, `fail`, `pending` or `noData`, a summary, and one check per board tile with a status rule and per SLO. It judges only complete 5-minute buckets that start after the deploy, so with the defaults it settles between 5.5 and 10.5 minutes after the deploy, and a `fail` is never downgraded. `board=<name>` limits it to that board's tile checks and the SLOs that have a tile on that board. The Applications page shows the latest verdict. See [Applications](/docs/features/applications).
- **APIs:** `IApplicationDeployQueryService`, `IDeployVerdictService`, `GET {prefix}/api/applications/{id}/deploys`, `GET {prefix}/api/applications/deploys`.

### Boards: named dashboards of value, chart and SLO tiles

`opt.AddMetricBoard(...)` and **Metrics → Board** give each team a screen of tiles with status checks:

```csharp
opt.AddMetricBoard("Checkout", b => b
    .Ratio("Checkout success", "shop.checkout.completed", "outcome", "ok", "error,declined",
        application: "shop-api", check: MetricTileCheck.AtLeast(0.98))
    .Chart("Checkout errors by version", "shop.checkout.completed",
        application: "shop-api", breakdown: "{version}", filter: "outcome=error*", compare: "7d")
    .Slo("Checkout success", application: "shop-api", label: "Checkout success SLO"));
```

- **Value and ratio tiles** show one number with a sparkline and an optional status rule: a threshold (`MetricTileCheck.AtMost`/`AtLeast`) or a maximum move against 1 or 7 days earlier (`Deviation`).
- **Chart tiles** show the metric page's chart (breakdown, filters, compare, percentile, ratio view, rate), driven by the board's time range. At most 12 per board, loaded only when scrolled into view.
- **SLO tiles** show an objective's state, attainment, error budget and burn rate. Deleting the objective deletes its tiles.
- **"Add to board"** on the metric page and the SLO page saves what you are looking at as a tile.
- **Named boards.** A board picker creates, renames and deletes boards, and `?board=checkout` links to one. The `Default` board always exists and cannot be deleted; `AddMetricBoard(b => ...)` without a name seeds it. At most 48 tiles per board and 100 boards.
- **Seeding from code is insert-if-absent.** A dashboard edit or rename is never overwritten on restart. An SLO tile whose objective is seeded by another process retries every minute for 10 minutes before logging an Error.

See [Named boards](/docs/features/custom-metrics).

### Two more SLO kinds

- **`MetricLatency`** (`AddMetricLatency`) holds a histogram to "p95 ≤ 0.5 s", framed as the share of events within the threshold.
- **`MetricGaugeThreshold`** (`AddMetricGaugeThreshold`) holds a gauge's average, min or max at most or at least a limit for a share of the observed time.

`SloKind` gains members 10 and 11, so a `switch` over `SloKind` in your code gets two new cases. See [SLOs](/docs/features/slo-error-budget).

### The metric page

- **Version breakdown.** `AddMetrics(m => m.ByVersion())` adds `ApplicationVersion` as a series dimension, so old and new versions stay apart during a rolling deploy (`breakdown={version}`). Off by default.
- **Custom time range**, deploy markers and "since last deploy".
- **Per-second / per-minute rate** toggle for counters; up-down counters are labelled as net change per bucket.
- **The still-filling bucket** is flagged on the chart and left out of headline numbers.
- **Shareable links.** Every chart control is in the URL, and so are the Issues filters (which gain an application filter) and the Jobs list state.

### Notes on charts and SLOs

Annotations mark a time range on an instrument (optionally narrowed by a tag filter) or on an SLO, with a note and the author. A note on an instrument can flag the range as acknowledged noise, which the board and the verdict then report as Acknowledged instead of Breaching. API: `GET/POST/DELETE {prefix}/api/annotations`.

### Observability for your own endpoints

[Endpoint observability](/docs/features/endpoint-observability) used to cover only Warp's own HTTP endpoints. `WithWarpObservability()` on any endpoint builder (`MapControllers()`, `MapGet(...)`, a route group) or `[WarpObserved]` on a controller or action records those endpoints exactly like Warp endpoints, with the same options, Issues and dashboard pages. `[ExcludeFromWarpObservability]` always wins, and the dashboard's own endpoints are never observed.

### Behaviour changes

1. **SLO upsert of an id that does not exist** returns 404 instead of re-creating the objective, and an id of 0 or below is always an insert with a store-generated key.
2. **SLO config seeding on SQL Server matches like PostgreSQL.** Names still ignore case, but every other field must match exactly. Before, SQL Server's case-insensitive collation also matched a seed that differed from a stored row only by the case of a field.
3. **Config SLOs that share a match key on purpose** (two queue-wait targets on one queue) are all inserted on a fresh database. A tier added in a later deploy still matches the stored one; add it in the dashboard.

Also fixed: repeated `AddAdapters` calls now merge, so an explicit `Sink` wins whatever the order relative to `AddAdapter`. Before, `AddAdapter` followed by `AddAdapters(o => o.Sink = RecordingSink.Otel)` still wrote call-log rows.

The new audit log lines for board and annotation edits include the acting dashboard user's name at Information level. Payloads and tag values are still never logged.

### Schema change: one additive migration

Run your normal `dotnet ef migrations add <Name>` and apply it:

- **four new tables:** `application_deploy`, `metric_annotation`, `metric_board`, `metric_board_tile`;
- **one new nullable column on `metric_point`:** `version`;
- **two new nullable columns on `slo_definition`:** `comparison`, `gauge_aggregate`.

Nothing is dropped or renamed. Old binaries ignore the new tables and columns, so a rolling deploy is safe.

### API additions

Additive only: the deploy and verdict services and models above, `AddMetricBoard` (with and without a name), `MetricBoardOptions` (`Value`, `Ratio`, `Chart`, `Slo`), `MetricTileCheck`, `IMetricBoardQueryService`, `IMetricBoardCommandService`, `IMetricAnnotationQueryService`, `IMetricAnnotationCommandService`, `SloKind.MetricLatency` and `MetricGaugeThreshold`, `SloComparison`, `SloGaugeAggregate`, `AddMetricLatency`, `AddMetricGaugeThreshold`, `WarpMetricsOptions.ByVersion()`, `WarpConfiguration.ApplicationDeployRetention`, `WithWarpObservability`, `WarpObservedAttribute` and `ExcludeFromWarpObservabilityAttribute`. `SloCommandService`'s constructor gained an optional parameter (source compatible; rebuild if you construct it yourself).

### Upgrading from 7.5.x

1. Generate and apply the migration (above).
2. If you call the SLO upsert API with ids from another database, expect a 404 for ids that do not exist here.
3. To get deploy history and the verdict, set `ApplicationName` and `ApplicationVersion` on every process of the application.
4. Nothing else needs to change. Boards, chart and SLO tiles, annotations and host endpoint observability are all opt-in.

## 7.5.0

*2026-11-16*

Minor release with **an additive schema change (you generate one migration)**, **one behaviour change for `DisableWorker()` servers**, and no breaking API change: Warp can now collect the metrics your own code emits with the standard .NET `System.Diagnostics.Metrics` API, chart them on a new Metrics page, and hold them to four new kinds of SLO. Read [Upgrading](#upgrading-from-74x) first.

### Custom application metrics

`opt.AddMetrics(...)` turns on a collector for the meters you name. Your code keeps using `IMeterFactory`, `Counter<T>` and `Histogram<T>` and takes no Warp dependency:

```csharp
builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.AddMetrics(m => m
        .CollectMeter("Shop.Payments")
        .CollectAspNetCoreHttp()      // http.server.request.duration: route, method, status
        .CollectHttpClient());        // http.client.request.duration: method, host, status, error
});
```

- **A collector, not an emit API.** A `MeterListener` enables only the instruments of the meters you name (never Warp's own `Warp` meter), projects each measurement's tags through an optional per-instrument `KeepTags` allowlist, and adds it to an in-memory aggregate per series and 5-minute bucket: count, sum, min, max and histogram buckets. The callback does no I/O and never throws into your code. Measured for a warm series with three tags: about 253 ns for a counter and 249 ns for a histogram per measurement, with no managed allocation.
- **Every `AddWarp` process collects and flushes.** A per-process flusher writes the aggregates as partial `metric_point` rows every `MetricFlushInterval` (30 s) and once more on graceful shutdown. An ungraceful exit loses at most one interval. Measurements are not transactional.
- **Storage and rollup.** A new `MetricRollup` server task compacts the partial rows of each closed bucket into one row per series, then rolls fine rows into hourly and hourly into daily on the existing `FineResolutionRetention`, `HourlyStatisticsRetention` and `DailyStatisticsRetention` settings. It is bounded per tick and defers rather than drops. Readers sum on read, so a measurement is visible within about one flush interval.
- **Cardinality is capped per process** (6 tags per instrument, 100 values per tag, 500 series per instrument, 300 instruments). A tag value over a cap becomes `{other}`; the collapse is reported by a Warning log, the `warp.metrics.collapsed{instrument, reason}` meter and a badge on the Metrics page, and never includes a value.
- **New settings:** `MetricFlushInterval` (30 s) and `MetricRollupInterval` (1 min; `null` disables the rollup). See [Configuration](/docs/operations/configuration#custom-application-metrics).

**Tag values must never carry PII, PAN or customer identifiers.** Warp cannot detect PII in a free string. Use `KeepTags` allowlists on any instrument whose tags you do not control. The two presets keep only route, method and status (server) and method, `server.address`, status and `error.type` (client). If you take card payments through [adapters](/docs/features/adapters#pci-payment-processors), also keep their capture at `None` and never use `ForceCapture` on them. See [Custom application metrics](/docs/features/custom-metrics).

### The Metrics page

The dashboard gains a **Metrics** page: a list of every collected instrument (kind, unit, tag keys, last seen, collapse badge) and a detail page with a range picker (1 h to 30 d), an application picker, **break down by tag** (top 10 values plus `(rest)`), filters (`key=value`, a trailing `*` prefix, `{none}`), **1-day and 7-day compare overlays**, histogram **percentiles**, and a **ratio view** (for example status `5*` over total).

A series read covers **every tier that overlaps the range** and re-bins it into the display resolution, so the newest data that has not rolled up yet is included exactly once; each series is labelled with the resolution it was served at. The nav item shows where `AddMetrics` ran in the dashboard's own process; a dashboard-only host uses `ShowMetrics()`. The API is `GET {prefix}/api/metrics` and `GET {prefix}/api/metrics/{id}/series`, served by any `AddWarp` process.

### Four new SLO kinds on your metrics

[SLOs](/docs/features/slo-error-budget#metric-objectives) can now target a custom metric, with the same error budget, burn rate, No data, once-per-edge alert and acknowledge behaviour:

| Kind | Breaching when |
|---|---|
| `MetricRatio` | good ÷ (good + bad) falls below the target, split by one tag (values in neither list, such as `refused`, are ignored); or, with `BaselineDays`, the ratio drops by more than the target against 1 or 7 days earlier |
| `MetricThreshold` | matching events exceed N (0 allowed, so "5xx = 0" works) |
| `MetricVolumeFloor` | matching events fall below a fraction of the same window 1 or 7 days earlier |
| `MetricGap` | events of one instrument minus events of another exceed N |

The builder gains `AddMetricRatio`, `AddMetricThreshold`, `AddMetricVolumeFloor` and `AddMetricGap`, and `SloBreachedEvent` gains a nullable `Metric` label. Metric objectives need a window of at least 10 minutes, and **a 7-day baseline requires `HourlyStatisticsRetention` of at least 7 days + the window + 1 hour**, so with the default of exactly 7 days it is rejected until you raise it. The SLOs page has the matching form, with an instrument picker.

### Behaviour change: `DisableWorker()` servers now run the aggregation tasks

`CounterAggregator`, `ErrorGroupAggregator` and `SloEvaluator` used to be registered only on servers with a worker. They now run on **every** server, beside `StatisticRollup` and the new `MetricRollup`, so a `DisableWorker()` server runs all five. All five are cluster-locked, so a cluster that mixes worker and service-only servers still runs each tick once. A `DisableWorker()` server still never claims a job and still runs none of the job-only tasks (`Orchestrator`, `MessageRouter`, `ScheduledJobActivation`, `RecurringJobScheduler`, `StaleJobRecovery`, `BacklogSampler`).

What this means for you:

- A cluster made up **only** of `DisableWorker()` servers (the shape [alongside Hangfire or Jobly](/docs/features/custom-metrics#alongside-hangfire-or-jobly)) now folds `Counter` rows, groups errors into Issues and evaluates SLOs where it previously did none of that.
- Those servers do a little more database work. No data changes, and no setting is needed.
- To switch a fold off, use its existing interval (`CounterAggregationInterval`, `ErrorGroupingInterval`, `SloEvaluationInterval`, set to `null`).

### Schema change: one additive migration

After upgrading, run your normal `dotnet ef migrations add <Name>` and apply it. The migration is **additive** and generated by your own `dotnet ef`, since Warp's tables live in your `DbContext`:

- **two new tables:** `metric_point` and `metric_instrument` (in the Warp schema, always present whether or not you call `AddMetrics`);
- **seven new nullable columns on `slo_definition`:** `TagFilter`, `SecondaryMetric`, `SecondaryTagFilter`, `RatioTag`, `GoodValues`, `BadValues` and `BaselineDays`.

Nothing is dropped or renamed. Old binaries ignore the new tables and columns, so a rolling deploy is safe, and rolling back leaves the migration in place harmlessly.

### Coexistence

New tests and documentation cover running Warp next to code that already exists, with **no behaviour change**: a host `SaveChangesInterceptor` and MediatR 12.5 behave identically with and without `AddWarp`, and a `DisableWorker()` server claims no job. The caveats are written up in [EF Core Integration](/docs/operations/ef-core-integration#coexisting-with-your-own-ef-core-and-mediator-setup): `AddDbContext` must come before `AddWarp` (otherwise the hook silently does nothing), Warp replaces a custom `IModelCustomizer` (call `ApplyWarpModel` in `OnModelCreating` instead), Warp's one interceptor is async-only and touches only `IConcurrencyToken` entities, and MediatR and Warp share type names (alias them to avoid CS0104).

### API additions

Additive only: `AddMetrics`, `WarpMetricsOptions`, `IMetricQueryService`, `MetricPoint`, `MetricInstrument`, `MetricKind`, `SloKind` members 6 to 9 (a `switch` over `SloKind` in your code gets four new cases), the `SloDefinition` and SLO read-model fields above, `SloBreachedEvent.Metric`, `ShowMetrics()`, `WarpDashboardPage.Metrics`, and `Warp.Core.Services.MetricTier`, which was `internal` and is now `public` because `MetricPoint` exposes it.

### Known limits

- SQL Server's case-insensitive collation merges tag sets that differ only by letter case into one series on read.
- Under locking `READ COMMITTED` (SQL Server without RCSI), a read racing a rollup can transiently double-count one bucket.
- Baselines older than 6 hours are hour resolution and prorated.
- Reads at the 500-series cap, measured on PostgreSQL with 1.58 M rows: a 24 h or 7 d read without a breakdown or percentile takes about 31 ms, a 7 d breakdown about 1 s, a 7 d percentile plus breakdown about 0.8 s.
- This is a collector and an explorer, not a time-series database or Grafana. An OpenTelemetry exporter on the same meters keeps working in parallel.

### Upgrading from 7.4.x

1. Generate and apply the migration (above).
2. If you run `DisableWorker()` servers, expect them to start running the counter, error-group and SLO tasks.
3. Nothing is collected until you call `AddMetrics`. When you do, review the tags your meters use and add `KeepTags` allowlists where you do not control them.

## 7.4.0

*2026-11-02*

Minor release, **no schema change, no migration, no API break**: you can now publish jobs on a `DbContext` you created yourself, the job list remembers its page and type filter, and npm dependency bumps close 24 Dependabot alerts.

### Publish on a context from `IDbContextFactory`

`IPublisher` always staged jobs on the scoped `DbContext`. Code that writes through a context from `IDbContextFactory<TContext>`, which is the usual Blazor Server pattern because the scoped context lives as long as the circuit, could not put its jobs in the same commit as its own write. It took two commits, and the job could be lost after the business write had landed.

The new **`IPublisherFactory<TContext>`**, registered by `AddWarp`, hands out a publisher bound to the context you pass it:

```csharp
await using var db = await dbFactory.CreateDbContextAsync(ct);
order.Status = OrderStatus.Completed;

var publisher = publishers.Create(db);
await publisher.Enqueue(new SendReceipt { OrderId = order.Id });
await publisher.SaveChangesAsync(ct); // one commit: the order and the job
```

`CreateBatch(db)` does the same for `IBatchPublisher`. The bound publisher runs the same `IPublishPipelineBehavior<T>` chain as the scoped one, and its `SaveChangesAsync` sends the same enqueue notifications. You own the context: the publisher never disposes it. If you were building `Publisher<TContext>` yourself with `ActivatorUtilities`, switch to the factory: that workaround depends on the constructor, which can change in any release. See [Contexts From `IDbContextFactory`](features/outbox-pattern.md#contexts-from-idbcontextfactory).

Commit through the publisher's `SaveChangesAsync`. A plain `db.SaveChangesAsync()` commits the job too, but sends no enqueue notification, so a worker only finds it on its next poll (up to 5 minutes with `UseDatabasePush()`).

### The job list keeps its page and type filter

The jobs list kept its page number and type filter only in memory, so Back, a refresh or a shared link always landed on the first unfiltered page. Both now live in the URL (`?page=&type=`), and picking a different filter starts from the first page again. The jobs-by-type page keeps its page number in the URL the same way. The page size is still remembered per browser.

### npm dependency bumps

Closes 24 of the 26 open Dependabot alerts in the dashboard UI and documentation site lockfiles, along with every other `npm audit` finding that has a fix. The dashboard build moves to `vite` 8.3.5, `vitest` 4.1.12 and `happy-dom` 21.0.4, and patched transitive versions take care of `undici`, `body-parser`, `fast-uri`, `follow-redirects`, `zod`, `qs` and others. Two packages are forced past what their parents ask for: `tinypool` 2.x for Docusaurus (two critical alerts; Docusaurus still asks for 1.x) and `minimatch` 11.x in the dashboard UI. None of the affected packages are in the shipped dashboard bundle: they come from build and test tooling (Vite, Vitest, the `shadcn` CLI, Docusaurus), so no NuGet package was exposed.

Three advisories have no fix yet and remain open: `braces` (a withdrawn advisory with no patched release), `deepmerge` (no patched release) and `minimatch` under Docusaurus's local preview server (`docusaurus serve`), which cannot take the fixed major version.

## 7.3.0

*2026-10-20*

Dashboard release, **no schema change, a few API changes**: job output is paged and tails live, and the dashboard asks the database for far less, both per page and in total. Read [Upgrading](#upgrading-6) first.

### Handler output is paged, newest first, and tails live

The job detail page used to load every line a handler logged in a single response and render them oldest first. A job that writes tens of thousands of lines made the page slow to open and slow to scroll. The **Handler Output** card now shows the newest line at the top, 100 per page by default (up to 500), with previous and next buttons. It shows no total line count: counting a large job's output on every refresh would cost the scan the paging avoids.

Until the job finishes, the first page refreshes every 2 seconds, so new lines appear at the top as the handler writes them. That includes a job that was still waiting when you opened it, so a run that starts later is not missed. Later pages hold still while you read them. Once the job finishes, the card reads once more and stops.

Lines logged within the same clock tick now keep the order the handler wrote them in: the worker gives each of a job's lines a timestamp at least one microsecond after the previous one.

Reported progress moved off the detail too. The **Reported Progress** bars read their own small endpoint and update on the same 2-second cadence, instead of only when the whole detail page refreshed.

### The dashboard asks the database for less

- **Push broadcasts at most once a second.** With `AddDashboardPush()`, every finished job anywhere in the cluster triggered a broadcast (up to about ten a second under load). Each one ran the dashboard's stats queries and made every open tab refetch what it shows. Broadcasts now go out at most once per `WarpDashboardPushConfiguration.MinBroadcastInterval` (default 1 second, allowed 0 to 1 minute, rejected at startup otherwise; `TimeSpan.Zero` restores the old behaviour), and the events in between are folded into the next one, which still carries fresh stats. The first event after a quiet spell is not delayed.
- **No stats queries when nobody is watching.** A server with no dashboard connected to its hub skips the stats snapshot and broadcasts the bare event. A dashboard that receives an event without a snapshot (through a SignalR backplane, or because fetching it failed) now fetches `/status` itself, at most once a second; before, its counts stayed put until the next event that carried one.
- **Hidden tabs go quiet.** A background tab no longer polls or refetches on realtime events. It catches up once when you switch back. Without push, that alone stops a 1-per-second `/status` poll (about twenty queries) per open tab.
- **Job detail lists are capped.** Continuations and spawned jobs show the first 50, with the total in the heading and a "Showing the first 50 of N" line, instead of every one (a fan-out handler could put 50,000 rows in one response). A finished job's detail no longer refetches on every finished job in the cluster; the page's own Requeue, Delete and Cancel refresh it straight away.
- **Saga detail** no longer reads handler output or progress for the up to 200 invocations it shows, and returns only the last five lifecycle events of each.
- **Worker detail** pages previous/next with no total, and no longer looks up each row's job type inside the query (§5.2).
- **Counters** filters out time-bucket keys in SQL and reads only the buckets inside the chart's window, instead of loading the whole statistic and counter tables. It refreshes every 30 seconds rather than on every finished job.
- **Trace job graph** shows a trace's first 500 jobs and says when there are more. A 100,000-job batch used to load every job into the graph and freeze the browser.
- **Client session timeline** shows the most recent 500 client events and 500 server calls, and says when a session is longer.
- **List endpoints clamp paging.** Every dashboard list now caps `pageSize` at 500 and treats a negative `page` as 0. `?pageSize=1000000` used to return the whole table, and a negative page returned a 500.

### Upgrading

**API changes.** Nothing below fails at compile time unless noted, so check code that reads these:

- **`IJobQueryService.GetJobDetailById` no longer returns handler output or reported progress.** `UnifiedJobDetailModel.Logs` now holds only the lifecycle events (Created, Processing, Completed, Failed, Requeued, …). Both now come from the new **`IJobLogQueryService`**, registered by `AddWarp`:
  - **`GetHandlerLogs(jobId, request)`** returns a `PagedSlice<JobLogModel>`: the page's lines newest first (`Items`), whether an older page exists (`HasMore`), and the `Page` and `PageSize` actually used. It clamps `PageSize` to 1..500 and treats a negative `Page` as 0. Over HTTP: `GET {prefix}/api/jobs/{jobId}/logs?page=&pageSize=`.
  - **`GetProgress(jobId)`** returns the current value of each progress bar as `JobProgressModel` (`Name`, `Value`, `UpdatedAt`), ordered by name, with `""` for the unnamed bar. The full history of values is no longer exposed. Over HTTP: `GET {prefix}/api/jobs/{jobId}/progress`.
- **`UnifiedJobDetailModel.Continuations` and `SpawnedJobs` hold at most 50** (`UnifiedJobDetailModel.MaxRelatedJobs`); the new `ContinuationCount` and `SpawnedJobCount` carry the totals. `JobGroupDetailModel` (message/batch detail) gets the same cap and a `ContinuationCount`, and its `Logs` drop handler output and progress.
- **`IDashboardStatsService.GetWorkerJobLogs` returns `PagedSlice<WorkerJobLogModel>`** instead of `PagedList<WorkerJobLogModel>`, with no total count. This one **is** a compile-time break for code that calls it or implements the interface.
- **`IJobQueryService.GetTraceGraph(traceId)`** is new: the dashboard's capped job graph (`TraceGraphModel`, 500 jobs plus `IsTruncated`). It has a default implementation, so existing implementations of `IJobQueryService` still compile. **`GetTraceTree` is unchanged and still returns every job**, so code that checks a whole trace has finished keeps working. Over HTTP, `GET {prefix}/api/trace/{traceId}` now returns `{ jobs, isTruncated }` instead of a bare array.
- **`ClientSessionModel`** holds the most recent 500 entries per source and gains `IsTruncated`.
- **`ISagaQueryService.GetSagaActivity`** returns only lifecycle events, at most five per invocation.
- **`DashboardBroadcaster<TContext>`** has a new constructor taking a `DashboardConnectionCounter`; the old one is kept and always attaches stats. `WarpDashboardHub` now takes the counter in its constructor, registered by `AddDashboardPush()`.

## 7.2.0

*2026-10-14*

Minor release, **no schema change, no migration, no API break**: the dashboard shows which Warp release is running, the shipped assemblies finally carry their real version, and a security bump that unblocks `dotnet restore`.

### The dashboard shows the Warp version

The footer now reads `Warp 7.2.0`, beside the server count and the UTC clock. It is the version of the process serving the dashboard. During a rolling deploy other servers may run a different release; their self-reported application versions are on the Applications page.

The number is also on the API, as `version` on `GET {prefix}/api/addons`, and in code as `WarpVersion.Current` (`Warp.Core`). That is the informational version with the SourceLink `+{commit}` suffix removed, so a prerelease reads `7.3.0-rc.1`.

### Assemblies carry their real version

Every package up to and including 7.1.0 shipped assemblies stamped `1.0.0`: the release build set the package version but not the assembly version, so a 7.1.0 `Warp.Core.dll` reported `1.0.0+221d0bb9…`. From this release the assemblies match the package:

| attribute | 7.1.0 | 7.2.0 |
| --- | --- | --- |
| `AssemblyInformationalVersion` | `1.0.0+{commit}` | `7.2.0+{commit}` |
| `AssemblyFileVersion` | `1.0.0.0` | `7.2.0.0` |
| `AssemblyVersion` | `1.0.0.0` | `7.0.0.0` |

`AssemblyVersion` is pinned to `major.0.0.0` so binding stays stable across minor and patch upgrades. The one-time move from `1.0.0.0` to `7.0.0.0` only matters if you keep a binding redirect or a strong-name reference that names `1.0.0.0`. Nothing in .NET (Core) / .NET 5+ needs one.

### `System.Security.Cryptography.Pkcs` pinned to 10.0.13

Addresses CVE-2026-84008 (GHSA-846f-f764-76mx, high) and CVE-2026-70162 (GHSA-2fmv-rv2c-59x7, moderate), two .NET denial-of-service vulnerabilities in the `Pkcs` package that `Microsoft.Data.SqlClient` brings in transitively (9.0.11 through `DistributedLock.SqlServer`). `Moberg.Warp.Provider.SqlServer` now references the patched version directly, so it reaches your application through the package. Without it, `dotnet restore` fails under `NuGetAuditMode=all` with `TreatWarningsAsErrors`. The pin goes once `Microsoft.Data.SqlClient` depends on a patched build.

### npm dependency bumps

Closes the 32 open Dependabot alerts in the dashboard UI and documentation site lockfiles (`proxy-addr`, `fast-uri`, `js-yaml`, `qs`, `hono`, `undici`, `vitest` and others), all through patched transitive versions except `vitest`, raised to 4.1.11. None of the affected packages are in the shipped dashboard bundle: they come from build and test tooling (the `shadcn` CLI, Vitest, Docusaurus), so no NuGet package was exposed.

## 7.1.0

*2026-09-25*

A second database-load release, PostgreSQL-first, with fixes for jobs a PostgreSQL claim could strand
and for work that waited out a polling backoff, plus one new build warning worth knowing about before
you upgrade.

Three independent changes cut what a Warp server costs the database it shares with your application:
the advisory-lock providers stop dragging every EF connection onto Npgsql's slow reset path, a
batched completion stops rewriting columns it never touched, and the job claim stops depending on
fresh planner statistics to find the right index. A fourth change bounds the statistics rollup so it
cannot hold a long transaction open against a large backlog.

The fixes are under [Fixed](#fixed). The one to read first: on PostgreSQL a job claim could take several
jobs when the planner believed the job table empty, which happens after a queue drains, and the worker
ran only one of them; the rest waited in Processing until stale-job recovery. On 7.0.0 a burst of 1,000
scheduled jobs left 990 of them stranded that way.

**No schema change, no migration, no API break.** Two things to check before upgrading, both covered
below: **peak connection use rises** on PostgreSQL, and **`WARP003` is a new build warning** that a
project building with `TreatWarningsAsErrors` will fail on.

### What upgrading from 7.0.0 gives you

Everything below, measured together rather than change by change — 7.0.0's runtime against this
release on an identical harness, 16 workers, fresh database per run, medians of three runs:

| workload | 7.0.0 | 7.1.0 | change |
| --- | ---: | ---: | ---: |
| ordinary jobs, no concurrency addon in use | 18.68 | 13.73 | **-26%** |
| `[Mutex]`, a distinct key per job (nothing contending) | 51.09 | 25.17 | **-51%** |
| `[Mutex]`, 8 groups | 78.17 | 37.36 | **-52%** |
| `[Semaphore]`, 2 groups x 2 slots | 106.04 | 48.32 | **-54%** |
| `[Mutex]`, 1 group | 326.42 | 144.05 | **-56%** |
| dispatcher mode, 4 KB payloads | 15.22 | 9.86 | **-35%** |
| dispatcher mode, 120,000 jobs | 17.85 | 9.86 | **-45%** |

Statements per job — database *load*, not latency. **Throughput is unchanged**, and saying so honestly
needs a word about the measurement: across these eight workloads the jobs/sec delta ranged from -30%
to +37% with within-arm spreads reaching 56%, and the signs were inconsistent, so most of these arms
cannot resolve a throughput difference at all. The one arm that measured stably — 120,000 jobs, 0.5%
and 0.7% spread on the two sides — came out at **+1.1%**. Treat throughput as unchanged for a steady
drain, and the statement counts as the result.

The exception is work that arrives while a server is idle. Two of the fixes below remove a wait on the
polling backoff: dispatcher mode now wakes on a job enqueued in its own process, and a released
continuation is announced. On the benchmark each took about **10x** less time to drain 1,000 jobs, 48 to
roughly 500 jobs/sec, and the gain is anywhere a queue empties and then refills.

### Advisory locks get their own Npgsql connection pool

A Warp server issues **substantially fewer statements per job**, and the reduction applies whether or
not you use `[Mutex]` or `[Semaphore]` — because Warp's own server tasks take advisory locks too.

How much of the table above is this change alone: the same build with only the pool split reverted,
10,000 jobs, 16 workers, 5 ms handler on the concurrency arms, medians of three runs in each of two
interleaved passes, in-container against PostgreSQL 18:

| workload | before | after | change |
| --- | ---: | ---: | ---: |
| ordinary jobs, no concurrency addon in use | 17.00 | 13.71 | **-19%** |
| `[Mutex]`, a distinct key per job (nothing contending) | 51.18 | 25.10 | **-51%** |
| `[Mutex]`, 8 groups / 16 workers | 84.28 | 37.00 | **-56%** |
| `[Semaphore]`, 2 groups x 2 slots / 16 workers | 114.09 | 49.49 | **-57%** |
| `[Mutex]`, 1 group / 16 workers | 379.88 | 181.10 | **-52%** |

Nearly all of it, in other words — this one change is most of the release's reduction. Statement
counts reproduce closely: the spread within an invocation was 0.1-2.7%, and the two passes agreed to
within 5% on every arm. The per-job *timings* do not reproduce (spreads to 44%) and are not quoted.
The statements removed were cheap ones and were batched rather than separate round trips, which is why
this is load rather than latency.

#### What was happening

Npgsql resets a pooled connection with a single `DISCARD ALL` — unless that connector carries
**prepared statements**, in which case it has to use a seven-statement sequence instead, because
`DISCARD ALL` would deallocate them. Warp's advisory-lock library prepares its lock statements, and
it was handed the same connection string as your `DbContext`, so the two shared one Npgsql pool. Its
prepared connectors flipped *every* connection in the process onto the longer reset, and `DISCARD ALL`
disappeared from the trace entirely — measured at 5.32 granular resets per job, seven statements each,
so about 37 statements per job spent on connection hygiene.

The lock providers now get your connection string with `Application Name` suffixed `:warp-locks`.
That value is part of Npgsql's pool key, so the lock sessions live in their own pool and ordinary
`DbContext` traffic goes back to the one-statement reset. Locking semantics are untouched: advisory
locks are scoped to the database, not to a client pool.

A side benefit in `pg_stat_activity` — lock sessions are now labelled, so
`SELECT application_name, count(*) FROM pg_stat_activity WHERE datname = current_database() GROUP BY 1`
separates them from query traffic. If your own `Application Name` is long, Warp truncates its portion
so the suffix survives Postgres's 63-byte limit.

#### The cost: peak connection use rises

Two pools mean two `MaxPoolSize` ceilings **and** a higher floor, and this is the one thing to check
before upgrading if you run near your server's `max_connections`. On the contended mutex arm above,
sampling `pg_stat_activity` every 500 ms across two interleaved passes, peak concurrent backends went
from **29-30 to 44-47** — per-pool maxima of 27-30 for the `DbContext` pool and **17 in both passes**
for the lock pool.

The `DbContext` pool's own peak does not fall. Each pool sizes to its own demand independently, and a
connector idle in one cannot serve the other, so budget `peak(DbContext) + peak(locks)` rather than
`peak(both together)`. The lock pool tends toward your **worker count** on a concurrency-heavy
workload, because it sizes to concurrent lock *attempts* rather than concurrent holds.

`MinPoolSize` is pinned to 0 on the lock pool so the idle cost at least is not paid twice. The ceiling
is inherited rather than capped — a cap set too low blocks lock acquisition instead of degrading it —
so if you are close to the limit, raise `max_connections` or lower `MaxPoolSize`, which applies to
both pools.

#### If you register an `NpgsqlDataSource`

Hosts that register the `DbContext` with an `NpgsqlDataSource` — Aspire, Managed Identity, client
certificates — keep the shared pool and the longer reset, and so get neither the statement reduction
nor the extra connections. Warp cannot derive a second pool there: a data source's password provider,
certificate callbacks and type mappings are write-only on `NpgsqlDataSourceBuilder` and unreadable
from the built object, so forking one would silently drop your authentication.

Build a second data source yourself, configured exactly like the first, and pass it to the new
overload:

```csharp
services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql(lockDataSource);
});
```

Only `Application Name` needs to differ. `UsePostgreSql()` with no argument is unchanged, and is a
separate overload rather than an optional parameter, so existing compiled call sites keep working.

**SQL Server is unaffected** — `sp_reset_connection` is a single call, so there is no equivalent
amplification to remove.

### Completing a job no longer rewrites the whole row

Dispatcher mode only (`UseDispatcher = true`), and nothing to configure.

A batched completion arrives on a fresh scope's `DbContext` with no original values to diff against,
so EF was told the whole entity was modified and wrote **every one of the 20 non-key columns** —
fifty jobs per flush transaction, each rewriting `Message` (the unbounded JSON payload) and eleven
other columns finalization never touches. The flush now marks only the columns finalization
actually assigns.

Measured with 4 KB payloads, dispatcher mode, 30,000 jobs, three interleaved before/after passes of
two runs each:

| | before | after | change |
| --- | ---: | ---: | ---: |
| DB ms/job | 0.549 | 0.455 | **-17%** |
| completion `UPDATE`, execution time | 5,555 ms | 2,233 ms | **-60%** |
| completion `UPDATE`, blocks read | 1,253,774 | 687,511 | **-45%** |

Every pass moved the same way, and the `UPDATE`'s own before and after ranges do not overlap. The
statement is visible in `pg_stat_statements` from its first assignment: `SET application = $1, …`
before, `SET cancellation_mode = $1, …` after — `application` being simply the first column
finalization does not touch.

Throughput is unchanged, as expected — this is database cost, not jobs/sec. Single-worker mode was
never affected: it tracks the entity and already wrote only what changed.

**The benefit scales with payload size, and at a zero-length payload there is none.** That is the
control worth running, because it is what tells you the gain is the payload column and not something
else — the same workload against 7.0.0, varying only the payload:

| payload | 7.0.0 | 7.1.0 | change |
| --- | ---: | ---: | ---: |
| 4 KB | 0.530 | 0.445 | **-16%** |
| 0 B | 0.422 | 0.417 | -1% (noise) |

So a deployment publishing large job payloads gains the most, and one publishing tiny ones gains
nothing here — though it still gets the connection-pool reduction above, which is payload-independent.

### The claim no longer depends on fresh planner statistics

The worker's claim filtered `queue = ANY(@queues)`. That returns the same rows as a scalar equality,
but it stops using the claim index the moment PostgreSQL's row estimate goes stale — which is exactly
what a queue swinging from empty to full between autovacuum ticks does to it. With 54,000 claimable
rows in a 300,000-row table and stale statistics:

| predicate | plan | buffers | time |
| --- | --- | ---: | ---: |
| `queue = ANY(array)` | Sort (external merge, 2,584 kB to disk) over the wrong index, `queue` demoted to a Filter | 5,139 + 584 temp | 44.6 ms |
| `queue = <scalar>` | Index Cond on `(Kind, CurrentState, Queue, ScheduleTime)`, no Sort | **26** | **0.062 ms** |

720x faster on 198x fewer buffers, and `LIMIT 1` — single-worker mode — is hit just as hard (42.1 ms),
so this is not a dispatcher-only problem.

Both spellings estimate one row there. The scalar one does not need that estimate to be right: with
`queue` fixed, the claim index supplies the ordering for free, so there is no Sort and `LIMIT` stops
at the first rows. A Sort has to consume its entire input before it can emit anything, which is why
`LIMIT` bought nothing and the claim read the whole enqueued range to return a single job.

It is not parameter opacity — a literal `ANY(ARRAY[...])` measures 40.8 ms and `IN (...)` 40.2 ms, both as bad as the parameterised form.
Running `ANALYZE` also fixes it, which is why it can look like a statistics problem; but that is a
race against your own backlog, and the scalar form removes the race instead of running it.

**How often does this actually happen?** Often enough to matter. Run through the real worker at
120,000 jobs — published up front, then drained, which is what produces a standing backlog — the old
predicate took the bad plan in **two of six runs**, and the new one in none of twelve:

| | runs on the bad plan | claim blocks read | throughput |
| --- | ---: | ---: | ---: |
| `queue = ANY(array)`, good runs | — | 6.9 M | 1,138-1,200 jobs/sec |
| `queue = ANY(array)`, bad runs | 2 of 6 | **78-85 M** | **905-913 jobs/sec** |
| `queue = <scalar>` | 0 of 6 | 6.5-7.1 M | 1,179-1,254 jobs/sec |

When the plan flips, the claim reads **twelve times the blocks** and throughput falls 22-24%. The
two arms have similar medians, so a median-to-median comparison makes this change look like nothing;
the distribution is the result. The old predicate is bimodal and the new one is not.

A worker subscribed to several queues now issues **one claim statement per queue**, spending its
budget down queue by queue. One queue — the overwhelmingly common case — still issues exactly one
statement, and the loop costs nothing measurable in steady state: statements per job came out within
noise of the old form across the same runs. Three consequences are deliberate:

- **Queue priority still starves.** Draining the first queue completely before looking at the next is
  what the old `ORDER BY Queue, ScheduleTime` did, and the loop reproduces it rather than fixing it.
  The default worker group binds `{DefaultQueue, "warp:webhooks"}`, so webhook deliveries already
  waited for the default queue to drain. Give a queue its own worker group if it must not be starved.
- **Queue ordering is now ordinal**, where it used to follow the `queue` column's database collation.
  For ASCII queue names — everything Warp itself produces — the two agree. A deployment using queue
  names that collate differently from ordinal would see the relative priority of two queues change.
- **Each statement is its own implicit transaction**, where one statement was atomic across every
  queue. Nothing depends on cross-queue atomicity, and a failure partway through leaves claimed rows
  `Processing` with no worker running them — the crash-mid-claim case `StaleJobRecovery` already
  repairs.

SQL Server keeps the identical shape so the two providers cannot drift, but its plans are unmeasured.

**What to expect.** On a queue that never develops a backlog, nothing: the plans are identical and
the claim costs what it always did. The change is worth having because the bad plan is not exotic — it
needs only a queue that fills faster than autovacuum re-analyzes it, which is the ordinary shape of a
burst — and because the same signature is already in the incident record, where a claim went from
3.3 ms to 253 ms and throughput collapsed from 567 to 27 jobs/sec while the queue was still draining.
Stale statistics and a standing backlog travel together: whatever holds the vacuum horizon open also
holds back the `ANALYZE` that would repair the estimate.

### The statistics rollup is bounded per tick

`StatisticRollup` was the last unbounded drain running inside a server task's lock transaction. It now
rolls at most **20,000 source rows per tick**, shared across both of its passes, and re-runs
back-to-back while a backlog remains.

The scan was never the problem — reading a 500,000-row `Statistic` table costs 43 ms. The write is:

| one tick deletes | time | buffers |
| --- | ---: | ---: |
| 300,000 keys (uncapped) | **3,472 ms** | 317,259 |
| 20,000 keys (the cap) | **462 ms** | 34,727 |

Seconds rather than the 51 minutes the counter aggregator once managed, so this was a latent risk
rather than an incident in waiting — but an open transaction pins the vacuum horizon, and the `job`
table takes two non-HOT updates per job, so nothing it orphans can be reclaimed for as long as the
pass runs. The cap turns the worst tick from a multi-second transaction into a sub-second one.

The tick most likely to reach the cap is the **first one after upgrading to 3.10 or later**, when
every legacy hourly key rolls to daily at once. Nothing is dropped by deferring: a fine bucket held
back by the cap whose hourly parent was rolled away in the same tick re-creates that hourly bucket
next tick and rolls on the one after, preserving the summed value.

### New build warning: a contract that nothing handles (`WARP003`)

Every `IJob` and `IMessage` needs a handler, and forgetting one is not a publish-time failure — the
row is created, and a worker fails it later with `No handler registered for X`. The source generator
already knows every contract and every handler beside it, so it now reports the gap at build time.

**It is a warning, and a project building with `TreatWarningsAsErrors` will fail on it.** Suppress a
deliberate case at the declaration:

```csharp
#pragma warning disable WARP003 // handled by the billing worker, which references this assembly
public class SettleInvoice : IJob { public int InvoiceId { get; set; } }
#pragma warning restore WARP003
```

The exemptions are the design. A compilation cannot see an assembly that references it, so a project
declaring **no** job or message handler at all is treated as a contracts project and is skipped
wholesale — the shared-contract layout stays silent. Messages handled through a saga
(`ISagaHandler<TSaga, TMessage>`) count as handled, as do self-handling jobs; open generics and
contracts that arrived from a referenced assembly are never reported. Unhandled `IRequest<T>` and
`IStreamRequest<T>` are deliberately out of scope — they throw on the calling thread at `Send` /
`CreateStream`, where they are already obvious.

### Fixed

**PostgreSQL: a worker could claim several jobs and run only one.** The claim took its jobs with a
limited `SELECT ... FOR UPDATE SKIP LOCKED` joined into the `UPDATE`. When PostgreSQL believed the
job table empty, it re-ran that subquery once per table row, so one claim could mark several jobs
`Processing`. The worker ran the first, and the rest stayed claimed with nothing running them until
`StaleJobRecovery` requeued them after their keep-alive expired, **minutes of delay, not loss**. The same
plan made each claim walk the whole table: **4.3 s per claim at 300k rows**.

The window is short but ordinary: a queue drains to empty, autovacuum records the table as having
no rows while its pages are still allocated, and a burst of jobs arrives before the next autoanalyze.
The job claim (single-worker and dispatcher) and the message router's claim were both affected. The
claim now selects its ids once, as an `ARRAY` sub-select, and updates exactly those rows, so it
cannot take more than its limit under any plan. Normal-case cost is unchanged: same index, same
buffers within 0.5%. In the empty-table window a claim takes 0.24 ms instead of 4.3 s. **SQL Server was
not affected**: its claim updates a `TOP (n)` CTE directly, with no join to re-run.

**Dispatcher mode picks up a job enqueued on the same server immediately.** A bare worker wakes on
an enqueue in its own process (a `Publisher` save, the message router, scheduled activation), but the
dispatcher was only woken by a database push. Without `UseDatabasePush()`, a dispatcher that had
backed off after an idle spell waited out its backoff, up to `MaxPollingInterval`, before seeing new
work. It now wakes on the same in-process signal. Measured on the benchmark: 1,000 jobs drained in
about 2 s instead of 21 s.

**A continuation is picked up as soon as its parent finishes.** When a batch completed, the
Orchestrator released its continuation's jobs to `Enqueued` without announcing them, so idle workers
kept sleeping through their backoff before they noticed. Every other site that makes a job runnable
already announced it. The Orchestrator now does too. Measured on the benchmark: five batches of 100,
each with a continuation of 100, drained in about 3 s instead of 22 s.

**Each finished job no longer throws an exception internally.** The per-job monitor was stopped by
cancelling a delay and catching the result, which cost one first-chance exception per job on both
worker paths. Behaviour is unchanged.

**The server no longer logs EF's row-limiting warning about its own queries.** Warp's cleanup
sweeps take bounded, deliberately unordered batches, and EF warned on every one. The warning is now
suppressed on Warp's internal server context only. Queries on your own `DbContext` still warn.

## 7.0.0

*2026-09-19*

Performance release with **one breaking behavioural change**: a server now puts substantially less
load on the database it shares with your application, and the counters a worker emits reach that
database on an interval instead of inside the job's own transaction. Measured against 6.2 on an
identical workload, **database time per job fell 52-63% and statements per job 52-61%**, holding
across single-worker and dispatcher modes and whether the handler does nothing or real work.

**No schema change and no migration.** The break is behavioural, and it is confined to metrics.

### Breaking: counters are no longer readable immediately after the job that emitted them

This is the one to check before upgrading.

A worker used to write its `Counter` rows **inside the same transaction that finalized the job**, so
the moment a job reached `Completed`, its `stats:succeeded` increment was already visible to any
reader. Increments are now summed in memory and written out every `CounterBufferFlushInterval`
(default **2 seconds**), so this no longer holds:

```csharp
await publisher.Enqueue(new MyJob());
// ... job completes ...
var stat = await db.Set<Statistic>().FirstAsync(x => x.Key == "stats:succeeded");
// Before 7.0: includes this job. From 7.0: may not, for up to CounterBufferFlushInterval.
```

**There is no compile error** — the read simply returns the pre-job value. If you have monitoring,
reconciliation or tests that complete a job and then assert on `Counter` or `Statistic` rows, they
need one of:

- **Tolerate the lag.** These are cumulative totals, so a reader that polls or retries converges on
  its own. This is the right answer for almost everything, including dashboards — Warp's own already
  lagged a full `CounterAggregationInterval` (1 minute), so the extra 2 seconds is invisible there.
- **Shorten the window.** `opt.CounterBufferFlushInterval = TimeSpan.FromMilliseconds(200)` restores
  near-immediate visibility and gives back a proportional share of the write reduction.

For scale: adapting Warp's own suite to this needed an explicit flush in **30 existing test files** —
every one of them a case that completed work and then read a counter. If your code does that, expect
to hear about it.

### Breaking: an ungraceful exit loses up to one flush interval of worker metrics

Increments live in memory until the next flush, so `kill -9`, an OOM, or a lost container discards at
most `CounterBufferFlushInterval` of them. A graceful stop flushes and loses nothing.

This is what `Counter` already was — the write-optimised, lossy side of the metrics fold — but it was
previously lossy only in the sense that rows awaited aggregation, not that increments could vanish.
If a number must survive a crash it belongs in a row, not a counter. **Job state, logs, and every
control-plane record are unaffected**; they were never counters.

### Breaking: three public constructors gained a required parameter

- `WarpWorkerService<TContext>`
- `WarpSingleWorkerHost<TContext>`
- `WarpDispatcherHost<TContext>`

Each takes a `WarpCounterBuffer`. All three are registered and resolved by `AddWarpServer`, so a host
configured through the builder is unaffected and needs no change. You only hit this if you `new` one
yourself, in which case resolve `WarpCounterBuffer` from the container (`AddWarpServer` registers it
as a singleton) and pass it through.

### Not affected

Job execution, state transitions, retries, scheduling, webhooks, sagas, the data model, and every
control-plane record behave exactly as in 6.2. Adapter, endpoint and client-event counters are
**not** buffered — their own flushers were already batched off the hot path and still write rows
directly — so nothing about adapter, endpoint or client metrics changes.

### Why: twenty rows per job, all with the same twenty keys

A finalizing job emits roughly twenty counter increments — per-type and per-handler totals,
durations, latency buckets, the state total, the reason breakdown, queue wait. For a uniform workload
those are the *same twenty keys* every time, so 100,000 jobs wrote two million `Counter` rows that
`CounterAggregator` then folded back down to about twenty `Statistic` rows. That traffic — the
inserts, the aggregator's reads, and the deletes — was the largest single share of database execution
time in a 100k-job run.

Summing in memory and writing one row per distinct key per interval turned the same 100,000 jobs into
**1,799 rows instead of two million**. Downstream is unchanged: the aggregator sees rows of identical
shape, there are just far fewer of them carrying larger values.

`CounterBufferFlushInterval` is the knob — tighten it to narrow the visibility lag and the loss
window, lengthen it to write fewer, larger rows. A non-positive value is now rejected at
`AddWarpServer`: it is the only delay in the flusher's loop, so zero spins it and a negative value
throws on every iteration into a catch that logs and retries.

Increments are **staged** during a job and handed to the buffer only once the transaction commits, so
an attempt that rolls back contributes nothing — the same guarantee the per-increment rows gave by
riding the finalizing `SaveChanges`.

### Aggregator drains no longer pin the vacuum horizon

`CounterAggregator` and `ErrorGroupAggregator` drained in a `while (true)` inside the task host's lock
transaction, so a backlog held **one transaction open for as long as it took to clear** — measured at
51 minutes against a 500,000-job backlog.

The consequence was not a slow aggregator but a stalled database. An open transaction pins the vacuum
horizon, so autovacuum cannot reclaim any dead tuple newer than it; the job table kept growing, every
worker claim scanned more dead rows, and throughput fell from about **500 jobs/sec to 27** while the
queue was still draining. The aggregator running longer made the bloat worse, which made the
aggregator slower.

Each tick now takes a bounded slice and asks to be re-run immediately when more remains. The same
work happens at the same rate, in short transactions, so the horizon keeps advancing.

### Measured

Interleaved before/after arms, medians across repeats, Postgres, container-to-container (a host
port-forward costs 11-15x in statement throughput and would have dominated the result):

| Scenario | Throughput | DB ms/job | Statements/job |
|---|---|---|---|
| Single worker, empty handler | 450 → 500 (+11%) | 1.77 → 0.66 (**-63%**) | 45.9 → 20.5 (**-55%**) |
| Dispatcher, empty handler | 434 → 464 (+7%) | 0.99 → 0.42 (**-57%**) | 36.2 → 14.2 (**-61%**) |
| Single worker, 50 ms handler | 133 → 136 (+2%) | 1.30 → 0.57 (**-56%**) | 43.9 → 21.0 (**-52%**) |

Read the throughput column with the middle one in mind: the database-load reduction is consistent,
but how much of it turns into throughput depends on how much of each job is Warp rather than your
handler. With a 50 ms handler the gain is inside the noise — the win there is headroom on the shared
database, not jobs per second.

Run-to-run spread also narrowed sharply, from 10x to 3% on the single-worker arm and 58% to 3% on the
dispatcher arm: the old numbers were unstable because a counter backlog could tip a run into the
vacuum-starvation collapse above.

SQL Server was **not** measured before/after. The mechanism is provider-independent — the buffer
collapses the same ~20 keys per job either way — and the full test suite passes on both providers, but
that is correctness, not cost. Do not read the figures above as SQL Server numbers.

## 6.2.0

*2026-09-11*

Dashboard-only release, **no schema change and no migration**: a new Retrying view for jobs waiting on
their next attempt, explicit host declarations for nav items the dashboard cannot infer, one default
change to how timestamps render — and timestamps that now keep themselves current, including
countdowns on the columns that point at work still to come and status dots that go red on their own,
against one threshold the server publishes rather than two the dashboard disagreed about.

The only API addition is `instanceStaleAfterSeconds` on `GET {prefix}/api/addons`. Nothing else
changes shape, so upgrading is a package bump.

### Retrying jobs

The Jobs section gains a **Retrying** entry — jobs whose last attempt threw and which are waiting to
run again — with **Attempt** (`#3 (2 failed)`) and **Next attempt** columns.

It is a filtered view, not a state. There is no `State.Retrying`: the retry pipeline reschedules into
`Scheduled` (or `Enqueued` when the schedule is empty), so every job here is also listed under the
state it actually sits in, and the sidebar counts deliberately do not sum to the job total. It is
rendered under a separator to signal that.

Shown by default; `app.MapWarpDashboard(o => o.ShowRetries(false))` turns it off. Nothing is added to
the schema or the worker hot path — the view reads the retry counter already present in
`Job.Metadata`. The cost of that read, and why no index ships with it, is recorded in
`docs/perf-results.md`. See [Retrying](/docs/dashboard/retrying).

### Declaring nav items the dashboard cannot infer

Nav items have been shown when the matching addon is registered *in the dashboard's own process*.
That inference is wrong for a dashboard-only host (`AddWarp` + a provider, no `AddWarpServer`), where
the addons live in the worker processes: pages were hidden over data that exists in the database.

`MapWarpDashboard` now takes explicit declarations — `ShowAdapters()`, `ShowEndpoints()`,
`ShowClient()`, `ShowSlo()`, `ShowRetries()` — each of which outranks detection. They sit on the same
options object as `ConfigureMenu` from 6.2: that one decides *where* a nav item sits, these decide
*whether* it exists. **Without a declaration nothing changes**, so no existing host is affected.

There is deliberately no `ShowSagas`, `ShowConcurrency` or `ShowRateLimits`: for those three the
probed service *is* the page's query service, registered only by the addon, so forcing the nav item on
would produce a page whose every request answers 404.

### Menu overflow label validated as rendered

The startup check that stops a group taking the overflow group's label compared the raw
`OverflowLabel`, while serialization substituted the default for a blank one. Setting
`OverflowLabel = ""` alongside `Group("More", ...)` therefore passed validation and then shipped two
dropdowns sharing a label — and because the nav keys its open dropdown on the label, the overflow
group's pages became unreachable. Both sides now read the same effective label.

### Timestamps render to the second, not the millisecond

`2026-05-25 12:59:15 (45 seconds ago)` instead of `2026-05-25 12:59:15.000 (…)`, in **every** list and
detail surface. Milliseconds were three digits of noise in a column nobody scans by fractions of a
second; the full instant is now on hover, so no precision is lost. Cron-derived surfaces (recurring
next/last run) keep their minute precision. This is a display default only — no API or data change.

### Timestamps keep themselves current

Relative labels were computed once, at render. On a deployment with realtime push an idle list never
re-renders, so "5 minutes ago" could sit there for an hour and a page opened and left alone was
quietly lying about every instant on it.

Every relative label now updates once a second. The cost of that is bounded by construction rather
than by a refresh cadence: one interval serves the whole page (not one per row), it stops while the
tab is backgrounded and republishes the moment you switch back, and a label only re-renders when its
*text* would change — a row reading "3 hours ago" is untouched, a row reading "in 12 seconds" moves
every second. Hovering still reveals the exact instant.

### Countdowns say "due now", not "3 seconds ago"

Columns that point at something still being waited on — a scheduled job's **Scheduled**, a retrying
job's **Next attempt**, a webhook delivery's **Next attempt**, a recurring job's **Next execution** —
now count down, and past their instant they read `due now` rather than flipping to the past tense.

That flip was wrong, not just ugly. A `ScheduleTime` in the past means the row is eligible and
waiting: `ScheduledJobActivation` has to flip it (10s cadence by default) and a worker has to claim
it. Reading "3 seconds ago" there claims a run that has not happened. Past a minute — the grace
covers the worst-case *healthy* latency, `ScheduledActivationInterval` plus a peer server's worker
backoff — the label becomes `overdue by 5 minutes`, which is the shape of a real problem — a stopped
scheduler, a drained worker pool, a paused queue — and is now visible without opening anything.

Reaching zero refetches immediately, and the surfaces carrying a countdown — the Scheduled and
Retrying job lists, Recurring, Webhooks — now refresh every 15 seconds, so the row moves to its new
state on its own instead of sitting at `due now`. Recurring and Webhooks previously had no refresh
of any kind: no event invalidated them and neither used the safety-net interval, so a page left open
showed whatever it first loaded.

### Server status dots update on their own

Status dots are computed in the browser from the last heartbeat, so they flip while you are
watching: green while the process has checked in, amber paused, red silent. The server detail page
also refreshes on a 10s cadence instead of only on its manual refresh button, and the Applications
roster's flat server list previously had no refresh at all — a process could die and keep a green
dot for as long as the page stayed open.

**One threshold, and the server picks it.** `GET {prefix}/api/addons` gains
`instanceStaleAfterSeconds`, this process's `ApplicationInstanceStaleGrace` — the same value the API
uses to answer `isLive`, and the one that decides when an instance row is swept and an
`InstanceDown` notification fires. The dashboard reads it at boot and re-derives liveness from it
everywhere, rather than the server page applying a 30-second rule of its own while the roster
waited on the API's two-minute answer: the same silent process could render red on one page and
green on another. A dashboard against an older backend gets no threshold and keeps the previous
behaviour.

This makes a server's **Inactive** badge slower to appear — two minutes rather than thirty seconds
— and that is the point: red now means what the platform means by down, and lines up with the alert
it fires.

## 6.1.2

*2026-09-09*

Patch release, **no breaking changes and no schema change**: a failed lock *release* no longer fails the work it guarded, the documentation that explains when that happens, and a security bump. It comes from a report of `Attempted to release a lock that was not held` thrown out of `AddOrUpdateRecurringJob` on a Neon database.

### Releasing a distributed lock no longer throws

Warp releases its session-scoped locks in a `finally` / `await using`, which runs **after** the guarded work has already committed. Propagating a failure from there cannot undo anything — it could only do damage:

- `AddOrUpdateRecurringJob` took down host startup even though the definition had saved successfully;
- in `SagaHandlerProxy` and `ServerTaskLoop`, a throwing release **replaced** the exception the guarded body had thrown, so a handler failure surfaced as a lock error and the real cause was lost.

Every handle returned by the database-backed lock and semaphore providers is now wrapped in `SafeReleaseLockHandle`. The contract is set once at the provider rather than at each call site: **acquiring a lock can fail, releasing one cannot.** A release failure is logged at `Warning` with the lock name instead.

This is a behaviour change, so it is worth stating plainly: an exception you could previously catch around one of these operations will no longer be raised. Nothing is being hidden — swallowing does not change the lock's fate, because throwing released nothing either.

### Why that exception happens: transaction-mode connection poolers

`pg_advisory_unlock` returning `false` — which is what Medallion turns into that exception — almost always means the release ran on a different backend session than the acquire. That is the defining behaviour of a connection pooler in **transaction mode**: Neon's `-pooler` endpoint, Supabase's port `6543`, Azure's built-in PgBouncer on `6432`, or any PgBouncer with `pool_mode = transaction`.

The exception is only the symptom. The real problem is that the **acquire never provided mutual exclusion**, and `UseDatabasePush()` is broken the same way, since `LISTEN`/`NOTIFY` is also session-scoped.

It is worth checking even if you have never seen the exception, because most of Warp keeps working. Only a handful of sites take a session-scoped lock; the server tasks use a transaction-scoped one that a pooler cannot break. So a transaction-pooled deployment looks healthy — jobs run, the heartbeat ticks, the dashboard populates — while `MessageRouter` silently skips every tick and messages stop fanning out to child jobs, cluster-wide, with no error at all.

The new [Connection Pooling](/docs/operations/connection-pooling) page covers the two lock kinds, why session mode (not the absence of a pooler) is what matters, a per-provider table, a two-round-trip test for any connection string, and what a stranded lock costs at each site.

### `Microsoft.SourceLink.GitHub` bumped to 10.0.303

Addresses CVE-2026-62900 (GHSA-23fw-v26w-5fgq, moderate) in the transitive `Microsoft.Build.Tasks.Git` 8.0.0. Build-time only — `PrivateAssets="all"` means it never reached your application — but it failed `dotnet restore` under `NuGetAuditMode=all`.

## 6.1.1

*2026-09-02*

Patch release, **no breaking changes and no schema change**: one additive API overload and a documentation gap closed. Both come from the same place — a report from a consumer who had just upgraded a 28-adapter production application from 5.1 to 6.1.

### `AddTypedClient` now offers the arity you expect

`WarpAdapterHttpOptions.AddTypedClient<TClient>()` took one type argument, while `IHttpClientBuilder.AddTypedClient<TClient, TImplementation>()` — the method every .NET developer already knows — takes two. So the natural call did not compile, and the form that worked routed around Warp's own sugar:

```csharp
// 6.1.0 — does not compile
a.AddTypedClient<IFeedFetcher, HttpFeedFetcher>();

// 6.1.0 — what you had to write instead
a.ConfigureHttpClientBuilder(b => b.AddTypedClient<IFeedFetcher, HttpFeedFetcher>());
```

Both now work. Binding an interface to an implementation is the common case for a hand-written client — which is exactly the client that cannot be a Refit interface, and therefore the one most likely to reach for this method. The overload forwards to the same builder-configurator list as the one-arity form, so handler ordering, recording, and the shared rate limit are all unchanged.

### Adapters do not need a server, and the docs now say so where you look

`AddAdapter(...)`, `AddAdapters()`, `AddEndpointObservability(...)` and `AddClientObservability(...)` all extend the non-generic `IWarpBuilder`, which the `AddWarp` builder implements — so a publisher-only, API-only or dashboard-only process has always had the full outbound adapter pipeline, with no server and no worker. Nothing changed here; the discoverability did.

The adapters page said this in its opening paragraph. The `AddWarp` / `AddWarpServer` reference did not, and that pair reads as a publish-side versus execute-side split with the adapter question orthogonal to it — so a reader guesses, and half of them guess wrong.

The cost of guessing wrong is worth naming, because the reporter paid it: believing `AddWarp` had no adapter pipeline to hang them on, they registered adapters only outside the test environment. The components they most wanted under observation were then wired one way in production and another way in tests — the arrangement that lets a registration bug survive a green suite.

`AddWarp` and `AddWarpServer` now state the rule in their own XML docs, and Getting Started carries it beside the registration snippet.

## 6.1.0

*2026-08-31*

Minor release, no breaking changes: **a recurring job's execution history now keeps each firing's outcome after the job row is cleaned up**, plus a set of readability fixes to the recurring surfaces.

:::warning[Schema change — a migration is required]
This release adds **one nullable column**, `RecurringJobLog.FinalState`. It is additive — no drops, no renames — and is picked up by the standard `dotnet ef migrations add <name>` + `dotnet ef database update`.

**Do not skip it.** Unlike an unused new table, this column is read on every recurring-job query and written by `ExpirationCleanup`, so upgrading the packages without applying the migration fails those paths at runtime (the recurring list and detail pages, and the expiration sweep) with an undefined-column error from the provider.

Rolling deploys are safe once the column exists: a pre-6.1 process neither reads nor writes it. Rows swept before the upgrade keep reading as a bare `Cleaned up` — nothing backfills them, because the outcome is genuinely gone.
:::

### A recurring job's outcomes outlive its jobs

`RecurringJobLog` is the immutable audit trail, but deleting a `Job` nulls its `JobId` (`DeleteBehavior.SetNull`), and `JobExpirationTimeout` defaults to **1 day**. For anything less frequent than daily, that meant the job row was long gone before the next firing — so a monthly definition's entire execution history read `Cleaned up`, a list of dates with no results. Exactly backwards: the lower the frequency, the more the history matters and the less of it survived.

Worse, it hid a real outcome. **Failed jobs never auto-expire**, so anything reaching the sweep was `Completed` **or `Deleted`** — and a `Deleted` recurring run (a skip-mode `[Mutex]`/`[RateLimit]` refusal, or a graceful cancellation) was indistinguishable from a clean success.

`ExpirationCleanup` now stamps the outcome onto a new nullable `RecurringJobLog.FinalState` immediately before deleting the job, in **both** delete paths — the age sweep and the `MaxExpirableJobCount` count sweep. Read surfaces use the live `Job.CurrentState` while the row exists and fall back to `FinalState` once it doesn't:

| Last Result | Meaning |
|---|---|
| `—` | the definition has never actually fired |
| badge, linked | the job row is still there — click through to it |
| badge + `(cleaned up)` | the job row was swept, but its outcome was preserved |
| `Cleaned up` | swept before this release — the outcome is unrecoverable |

The stamp happens at cleanup rather than at finalization deliberately: recording it when the job finishes would mean a lookup on the worker's fetch/execute path. It is bounded by construction — the expired ids are already in hand, `RecurringJobLog.JobId` is already indexed, and a tick with no recurring firing among its expired jobs issues no `UPDATE` at all.

`RecurringJobModel` gains `LastRunCleanedUp` beside `LastState` ("the outcome is known, but there is no detail page to open"), and `RecurringJobHistoryModel.CurrentState` is now the outcome while `JobExists` stays the link-or-not flag.

**Migration is one additive nullable column** — picked up by your standard `dotnet ef migrations add` / `database update`. Rows swept before upgrading keep reading as the bare `Cleaned up`; nothing backfills them, because the information is genuinely gone.

### Recurring surfaces read better

- **Next / Last Execution answer "when, roughly?"** — "in 10 minutes", "5 minutes ago" — with the exact instant on hover. That is the question those columns are read for; the timestamp is the follow-up.
- **Times render to the minute.** A cron occurrence is only ever minute-aligned, so `2026-05-25 14:00:00.000` was three units of noise. Only the recurring pages changed — job logs keep their milliseconds, where they earn their place.
- **The Last Execution timestamp links to that run's job**, so either half of the row gets you there rather than only the Last Result badge.
- **Last Execution stays visible while a definition is disabled.** The run happened, and the scheduler's skip branch never advances it, so the value is accurate — unlike Next Execution, which is correctly dashed out.
- **The Schedule column reads the cron back in plain English.** `0 18 * * 1-5` shows as "At 06:00 PM, Monday through Friday", with the raw expression on hover — and **the column header is the switch**: it names whichever half is in the cell (**Schedule** or **Cron**) and clicking it swaps them, persisted per browser. Neither half is ever unreachable, since whichever is not in the cell is the hint. An expression that cannot be parsed has no reading and always shows as itself. The detail page shows both at once.

### Dashboard tooltips

The dashboard had ~19 hover hints on the browser's native `title` attribute: an OS-drawn box that ignores your theme, waits a second, and does nothing at all on touch. They now use a real tooltip built on the `@base-ui/react` already in the tree — themed, positioned, 300ms, keyboard-reachable. Icon-only buttons (logout, refresh, save, cancel, copy, clear-filter) gained explicit `aria-label`s in the process, since a native `title` doubled as their accessible name and a tooltip does not.

### Fixed

- **A flaky shared rate-limit test.** Fixed rate-limit windows floor-align to global UTC ticks, so at `perSeconds = 60` the boundary is the top of each UTC minute. Eight tests exhausted a 60-second budget and then asserted a refusal; when that boundary landed between the two calls the window rolled, a fresh token appeared, and nothing threw. They now pin the wall clock while leaving elapsed-time measurement and timers on the real clock, so the assertions are unchanged rather than loosened. Test-only — the limiter itself was always correct.

## 6.0.0

*2026-08-27*

Major release with three breaking changes — the two below, and **the addon policy axis** (last section): **the dashboard package and its API are renamed from `UI` to `Dashboard`**, and **`IRecurringJobService` now addresses a recurring job by the name it was registered under, not by the table's surrogate id.**

### The dashboard is called the Dashboard

Warp used two names for one thing. The mount API said `UI`; authorization, push and the hub said `Dashboard` — so a `Program.cs` read:

```csharp
// Before 6.0
builder.Services.AddWarpDashboard().AddBuiltInLogin<Validator>();
app.MapWarpUI("/warp").RequireWarpDashboardLogin();
```

Three "Dashboard" mentions and one "UI", two lines apart. It went deeper than the surface: types named `WarpDashboardLoginOptions` and `WarpDashboardDefaults` lived in `namespace Warp.UI`. Everything now uses the product's own word.

**The NuGet package is renamed.** `Moberg.Warp.UI` is deprecated and replaced by `Moberg.Warp.Dashboard` — update your `PackageReference`, since a package id cannot be aliased the way a type can.

| Before | 6.0 |
|---|---|
| `Moberg.Warp.UI` (package) | `Moberg.Warp.Dashboard` |
| `namespace Warp.UI` | `namespace Warp.Dashboard` |
| `namespace Warp.UI.DashboardPush` | `namespace Warp.Dashboard.Push` |
| `app.MapWarpUI(…)` | `app.MapWarpDashboard(…)` |
| `WarpUIOptions` | `WarpDashboardOptions` |
| `WarpUIEndpointConventionBuilder` | `WarpDashboardEndpointConventionBuilder` |
| `IWarpUIExtension` | `IWarpDashboardExtension` |
| `UIExtensionManifest` / `UIExtensionPage` | `DashboardExtensionManifest` / `DashboardExtensionPage` |

These are hard renames — the old names are gone and you get a compile error, not a silent behaviour change, in the same style as `AddWarpWorker` → `AddWarpServer` in 2.0.

**If you host dashboard extensions**, note that the embedded-resource namespace moved with the assembly: an extension's `ResourceNamespace` built on `Warp.UI.…` must become `Warp.Dashboard.…`. The same applies to any host that overrode `WarpDashboardOptions.IndexStream` with a literal resource name — the SPA now lives at `Warp.Dashboard.dist.index.html`. Both fail at runtime rather than at compile time, so check them explicitly.

The docs section moved to match (`/docs/ui/*` → `/docs/dashboard/*`, redirects in place).

**Also new on `WarpDashboardOptions`: `BrandName`.** It replaces the "Warp" wordmark in the header and names the browser tab, for hosts that surface the dashboard under their own product — `BrandName = "Acme Jobs"` with `InstanceName = "Production"` gives a tab reading `Acme Jobs · Production`. `LogoUrl` still wins for the wordmark when both are set; `BrandName` still names the tab. Null keeps `Warp`.

### Recurring jobs are keyed by name

`AddOrUpdateRecurringJob(message, name, cron)` has always registered a definition under a name. Everything you could then *do* to that definition took an `int id` — which meant a code caller holding the only identity it ever had (the name) first had to query the `RecurringJob` table for a surrogate key:

```csharp
// Before 6.0
var id = await ctx.Set<RecurringJob>()
    .Where(x => x.Name == "session-cleanup")
    .Select(x => x.Id)
    .FirstAsync();

await svc.TriggerRecurringJob(id);

// 6.0
await svc.TriggerRecurringJob("session-cleanup");
```

The rename is not only ergonomics. The name is unique-indexed and **stable across a delete-and-re-register**; the identity column is not, so an id captured in code, stored in config, or bookmarked from the dashboard could silently outlive the definition it named and land on a different one. Six methods changed:

| Before | 6.0 |
|---|---|
| `TriggerRecurringJob(int id)` | `TriggerRecurringJob(string name)` |
| `EnableRecurringJob(int id)` | `EnableRecurringJob(string name)` |
| `DisableRecurringJob(int id)` | `DisableRecurringJob(string name)` |
| `DeleteRecurringJob(int id)` | `DeleteRecurringJob(string name)` |
| `GetRecurringJobById(int id)` | `GetRecurringJob(string name)` |
| `GetRecurringJobHistory(int id, …)` | `GetRecurringJobHistory(string name, …)` |

These are compile errors on upgrade, and the fix is to pass the name you already register with. `GetRecurringJobs(BaseListRequest)` is unchanged, and `RecurringJobModel` still carries `Id` — nothing about the schema or the stored rows changed, so **there is no migration**.

Behavior worth knowing: names are **trimmed** on both the write and the read side, so a padded name still resolves. A name no definition matches **throws `ArgumentException`** from the four command methods and reads as not-found (null / empty page) from the two queries. `AddOrUpdateRecurringJob` now **validates the name** — non-empty after trimming, at most 200 characters (it is also the name of the registration's distributed lock) — instead of accepting an identity nothing could address afterwards. No column facet changed, so this too generates no migration.

### Refit-bound adapters can see a shared-limit refusal

Refit wraps every exception escaping the `HttpClient` pipeline in `ApiRequestException`, so for a Refit-bound adapter using `UseSharedRateLimit`, the natural `catch (AdapterRateLimitedException)` silently never fired — a self-inflicted throttle was indistinguishable from an unknown transport error. Three additive changes, none of them breaking:

**A third overflow mode.** `AdapterRateLimitOverflow.Respond429` waits up to `maxWait` exactly like `Wait`, then answers the call with a synthetic `429 Too Many Requests` carrying `Retry-After` instead of throwing:

```csharp
a.UseSharedRateLimit(100, 60, AdapterRateLimitOverflow.Respond429, maxWait: TimeSpan.FromSeconds(5));
```

Refit's normal path then produces `ApiException` with `StatusCode = TooManyRequests`, which existing status-based classification already handles — and a method returning `ApiResponse<T>`, which never throws at all, sees it too. No request is sent; the response is what the vendor would have answered had the call gone out. Pass `maxWait: TimeSpan.Zero` for fail-fast-with-429. The call is still recorded `Throttled`, not `Failed` — and a **real** vendor 429 keeps recording `Failed` exactly as before, so no existing error rate moves.

The response is synthesised at the outermost Warp handler, after your own handlers: inside the pipeline the refusal stays the throw the other modes raise, so a resilience handler never retries a self-throttle back into the limiter or counts it toward a circuit breaker. `Respond429` changes what the caller sees, nothing else.

**The refusal carries the wait.** `AdapterRateLimitedException.RetryAfter` is the remainder of the current window, which the limiter already computed and previously discarded — so a caller no longer retries blind. Under `Respond429` the same value rides the `Retry-After` header (whole seconds, rounded up) plus an `x-warp-retry-after-ms` companion for sub-second waits.

**Chain-walking helpers** for callers staying on `Wait` / `FailFast`: `ex.IsAdapterRateLimited()`, `ex.GetAdapterRetryAfter()`, and `ex.FindAdapterRateLimited()` in `Warp.Core.Adapters` walk `InnerException` and every `AggregateException` branch, so they hold whether or not the refusal arrived wrapped.

No schema change, no migration. Reported in [#284](https://github.com/moberghr/warp/issues/284).

### Dashboard API routes carry the name

The six routes under `{prefix}/api/recurring/{id}` keep their shape, but `{id}` is now the **URL-safe base64 of the name** rather than an integer — the same codec the endpoints and applications routes already use (base64 of the UTF-8 bytes, `+`→`-`, `/`→`_`, trailing `=` trimmed), because a name may contain `/` and spaces. `session-cleanup` becomes `c2Vzc2lvbi1jbGVhbnVw`. An id that does not decode, and a name no definition matches, both answer **404** — previously an unknown id surfaced as a 500. The bundled dashboard moves with it; only a caller scripting these endpoints directly needs to change. The recurring job detail page drops its "ID" row, which named a value nothing addresses any more.

### The dashboard nav is grouped, and the Queues page is gone

Twenty-odd flat nav entries had outgrown a single list. They are now grouped by what you go there to do — **Workloads** (messages, batches, recurring, background services), **Traffic** (endpoints, adapters, webhooks, client), **Health** (applications, issues, SLOs, counters) and **Runtime** (concurrency limits, rate limits, sagas) — with jobs, workers and the dashboard itself staying at the top level. Nothing was renamed and no route changed; the docs section was reorganised to match, with redirects from every previous URL.

One page was **removed**: the standalone **Queues** page. Its two numbers already lived on the Counters page's `queues` family — that family folds queue-wait latency together with backlog depth and oldest-age onto one row per queue, so the page was a second rendering of the same data. The one thing it had that the family lacked, **p99**, moved across: a counter family can now report several percentiles off one histogram, and `queues` reports p95 and p99. `GET {prefix}/api/queues/metrics` is **unchanged and still public** — only the page is gone. `/docs/ui/queues` redirects to the Counters docs.

### The addon policy axis

**The addon policy axis: `[Mutex]` / `[Semaphore]` / `[RateLimit]` / `[Timeout]` / `[Retry]` / `[CircuitBreaker]` on handler classes as well as contracts, resolved once and written onto the job.** No schema change. Several changes below alter behaviour a running deployment may be relying on — read 2, 3 and 4 before upgrading.

1. **Policy attributes are now legal on job and message handler classes, on contracts, or on both — the handler wins.** The handler is often the right owner: "this handler talks to a single-connection legacy endpoint" is a statement about the handler, not about every publisher of the contract. Precedence is `explicit metadata at publish → handler → contract → global options`, resolved in one place, and resolution is **rung-major**: a handler `[Semaphore]` overrides a contract `[Mutex]` outright, because the two fill the same metadata slot. Placement on stream handlers and in-memory request handlers still fails, now at **build** time (`WARP001`).
2. **The resolved policy is written into `Job.Metadata` at the job's first execution, and from then on the row is the authority.** Later attempts read it and never re-resolve, so a retried or requeued job cannot change policy mid-flight and a redeploy never reshapes jobs already running — if a job did not behave as expected, open it and read what it says it will follow. Two consequences: **a job shows its policy only once its first attempt finishes** — nothing is stamped at publish except metadata you passed explicitly (at publish there is no handler to ask), and the stamp is persisted by the attempt's finalizing write — success, failure **and** graceful cancellation alike — so an `Enqueued` row is blank and a `Processing` row has resolved but not yet written. Stamping is **per family, not per job**: a behaviour that short-circuits (a `Skip`/`Wait` mutex, a throttled rate limit) returns before the behaviours nested inside it ever resolve, so a requeued job carries the family that decided its fate and resolves the rest on its next attempt. The dashboard's policy chips on a job's detail page read the same metadata, so they are empty until the first attempt has finished; the `warp.job.max_attempts` span tag is read after the pipeline resolved the budget, so a `[Retry]` declared on the handler shows on the first attempt's span as well; and **global defaults are never stamped** (an absent value means "the default applies"). Contract attributes used to be stamped at enqueue; if you have tooling that reads `Job.Metadata` on `Enqueued` rows to predict policy, it must move to reading the row after its first attempt.
3. **There is no longer any startup validation of policy placement, and declaring a policy on both axes is no longer an error.** `AddWarp` previously threw for the both-axes case, for `Scope = Total` on a handler, and for a handler `[Timeout]` under a `Total`-scoped global default. Both-axes is now a supported override. The remaining unresolvable placements fail the **build** where the compiler can see them (`WARP002`), and where it cannot they are **inert**: `[Timeout(Scope = Total)]` on a handler is ignored, the handler runs untimed, and Warp logs a warning once per request type — because a wall-clock budget measured from enqueue cannot be resolved once the job is already running (item 6 below states this correctly).
4. **Message handlers now honour all policy addons, resolved per child exactly like jobs.** Three activations at upgrade: (a) contract-declared policy on message types — previously stamped, copied to every child, and then ignored — becomes active, with **all children that declare nothing of their own contending on the one declared key**; (b) handler-declared policy applies to that handler's children only, overriding the contract for them; (c) **global defaults reach message handlers for the first time** — with `RetryOptions.MaxRetries > 0` configured, failing message handlers start retrying; with a `PerAttempt` default timeout, message handlers get timed out. Saga handlers are exempt (the saga proxy manages its own serialization and reschedules). Relatedly, a **`Deleted` child no longer blocks parent finalization**: a message/batch whose children are all settled (`Completed`/`Failed`/`Deleted`) finalizes. What a `Deleted` child means depends on the parent's kind. For a **message**, a child deleted by a Skip-mode `[Mutex]`/`[RateLimit]` is deliberately-skipped delivery, not failed work: the message completes when any handler completed and finalizes `Deleted` only when every child was skipped. For a **batch**, a deleted child is cancelled work: under the default `OnlyOnSucceeded` a batch with **any** deleted child (and no failed one) finalizes `Deleted` — so a **cancelled batch** (children bulk-deleted, batch row left `Processing`) now finalizes `Deleted` where it previously hung forever, and a **partially** cancelled batch (some children completed before the cancel) is never reported as a success either; its `OnlyOnSucceeded` continuation fails as the child of a deleted parent. A `Failed` child still finalizes the parent `Failed`. Under `OnAnyFinishedState` the parent finalizes `Completed` whatever its children did — the same rule that already applied to failed children — so the continuation activates. The breaker's **default group for a routed message child is its handler type**, not the message type: a message fans out to several handlers and one flaky handler must not open the circuit for its siblings (declare `[CircuitBreaker(Group = ...)]` to share one deliberately).
5. **Recurring jobs now honour contract-declared `[Mutex]` / `[Semaphore]` / `[RateLimit]` / `[Timeout(Scope = PerAttempt)]`.** They silently did not before (firings bypass the publish pipeline). If you added `[Mutex]` to a recurring job type and never noticed it was inert, serialization begins at upgrade — including `Skip`-mode surplus firings landing in `Deleted`. `[Timeout(Scope = Total)]` on a recurring type remains inert, now with a one-time warning.
6. **`Timeout` is the only policy still stamped at publish, and only for `Scope = Total`.** Its deadline is wall-clock from enqueue and must pre-exist the first execution. A consequence: a handler `[Timeout]` under a `Total`-scoped global default is **inert** rather than a startup error — the default fills the slot before any handler is known. Warp logs that once per request type; move the declaration to the contract or make the default `PerAttempt`. A `PerAttempt` default is applied at execution from live options and never stamped. `Scope = Total` **on a handler** is a build error (`WARP002`); for handlers the generator cannot see it is **inert** at runtime and logged once per request type — never a thrown exception, which an outer `AddRetry()` would read as a handler failure and retry until the budget was spent.
7. **`ConcurrencyPublishBehavior`, `RateLimitPublishBehavior` and `RetryPublishBehavior` were removed** (public types). They existed only to stamp contract attributes at publish, which is what made the handler axis unreachable. Explicit `WithMutex` / `WithSemaphore` / `WithRetry` / `WithRateLimit` / `WithTimeout` at publish are unaffected and still outrank every attribute — and they claim the **whole policy**, not a field of it: `WithRetry(5)` at publish means the retry policy is fully defined at that rung, so a `[Retry(3, Delays = [...])]` attribute contributes nothing beneath it and the global schedule applies. This is symmetric — setting only `RetryDelays` at publish claims the policy the same way, taking the global count beneath the explicit schedule, so an attribute can never overwrite a schedule the caller set explicitly. Policy is applied to **job-backed executions only**: an in-memory `IMediator.Send` of a type that happens to implement `IJob`/`IMessage` runs its handler directly, as before — there is no row to skip or reschedule.

## 5.1.0

*2026-08-22*

Minor release, completing what 5.0.0 started: **Warp is now in full control of its own model — no model-wide EF Core convention you declare reaches a Warp entity.** 5.0.0 pinned three conversion families (enum, `DateTime`, `Guid`); this release closes the rest of the class in one mechanism instead of family-by-family, and adds a startup check for the one surface that cannot be neutralized at model-build time.

**If your `DbContext` declares no model-wide convention, this release is a no-op** — verified byte-for-byte: every Warp property (store type, name, nullability, facets, converters) and every index comes out identical, so `dotnet ef migrations add` after upgrading produces an empty migration.

### No consumer convention applies to a Warp entity

What now stops at Warp's entities, on top of 5.0.0's three families:

- **All remaining conversion conventions** — `Properties<bool>().HaveConversion<string>()` (the `char(1)` Y/N habit), `Properties<int>()`, `Properties<long>()`, `Properties<double>()`, and any other scalar retype. Each of these physically retyped Warp's columns while Warp's claim SQL and server context kept the native type — the same total execution failure as the 5.0.0 enum case (#279), just rarer conventions.
- **Facet conventions** — `HaveMaxLength(n)`, `HaveColumnType(...)`, `AreUnicode(...)`, `HavePrecision(...)`. These were documented as unsupported in 5.0.0; they are now neutralized. The dangerous one was silent rather than loud: a model-wide `HaveMaxLength(50)` put a 50-character cap on `Job.Message` — **truncating job payloads** — and on 45 other Warp columns.
- **Convention-supplied value comparers** — `Properties<T>().HaveConversion<TConverter, TComparer>()` welded the comparer onto Warp's properties, where a coarse equality could make change tracking skip Warp's own small updates (a requeue's `ScheduleTime` reset, a heartbeat bump). Warp's properties keep default comparers.

Naming conventions (`UseSnakeCaseNamingConvention()` and friends) are untouched and keep applying — they were always honoured by design.

The mechanism is ordering, not per-family pins: EF applies `ConfigureConventions` settings to each property at creation, indistinguishable from explicit configuration — so `ApplyWarpModel` now declares its model, strips the full set of storage-affecting settings EF exposes (converter, comparer, provider type, column type, max length, unicode, precision/scale, fixed length, collation) from its own properties, re-declares (restoring Warp's own facets and converters), and pins the storage types. Scoped by assembly to Warp's entity CLR types: your entities keep every convention you declared, including one living in a `Warp.*` namespace.

### Startup check for the one unbeatable surface

A runtime convention added via `ConfigureConventions(c => c.Conventions.Add(...))` runs at model *finalization* — after `OnModelCreating` entirely, past any build-time ordering. If such a convention retypes a Warp column — through a converter, a provider type, or a foreign `DateTime` round-trip converter that would smuggle local-time semantics past a shape check — the host now **fails at startup** with an error naming the property and the fix, instead of what previously happened: publishing works, the dashboard works, and no job is ever executed while server tasks fail every tick in the worker logs. The check runs as a hosted service in any `AddWarp` host and once per model from the publisher's constructor, so non-hosted (raw `ServiceProvider`) publisher processes are covered too. A boot error is strictly better than that silent shape — but it is a new throw for a configuration that previously *appeared* to run, which is the reason this is 5.1.0 and not 5.0.1.

This supersedes one sentence in the 5.0.0 notes: a hand-set *conversion* on a Warp entity property was described there as overridden and harmless to keep. From 5.1.0 it is reclaimed when declared before `ApplyWarpModel`, and a conversion that survives to the finalized model (declared after it, or injected by a runtime convention) is a startup error. The four-property `HasConversion<int>()` workaround from #279 is unaffected either way — it declares exactly what Warp declares and passes the check.

### What you need to do

| Your `ConfigureConventions` | On upgrade |
|---|---|
| Nothing model-wide | **Nothing.** Empty migration, byte-identical model. |
| A conversion convention (`bool`/`int`/`long`/`double`/…) | Warp never executed a job for you (see the 5.0.0 notes below — same situation, same procedure): rebuild Warp's tables, or convert the affected columns. |
| A facet convention (`HaveMaxLength`, `AreUnicode`, …) | Your Warp columns exist capped (e.g. `varchar(50)`). The generated migration **widens** them (`varchar(50)` → `text`) — widening converts automatically on both providers, so it runs as generated. Already-truncated payloads are not recoverable. |
| A `HaveColumnType(...)` convention | As above if the type differs only in width; rebuild the Warp tables if it changed the underlying type. |
| A runtime convention (`Conventions.Add(...)`) touching Warp entities | The host now refuses to start, naming the property. Scope the convention to your own entity types. |

To deliberately override a **non-type-changing facet** on a Warp column (a longer cap or a collation, say), configure it **after** `ApplyWarpModel` in `OnModelCreating` — that explicit per-property override is the supported escape hatch and still wins. Changing a Warp column's underlying *type* that way (`HasColumnType`) recreates the server-context divergence this release eliminates and is unsupported; overriding a *conversion* is rejected by the startup check, because Warp's claim SQL physically depends on those types.

See **[EF Core integration](./operations/ef-core-integration.md#naming-conventions-are-honoured-type-changing-conventions-are-not)** for the full table of what applies where.

## 5.0.0

*2026-08-22*

Major release. **One change, one cause, and the reason it is breaking:** Warp now pins the storage types of its own columns, so a model-wide EF Core conversion convention in the consuming `DbContext` can no longer retype them.

**If your `DbContext` declares no model-wide conversion convention** — no `configurationBuilder.Properties<Enum>()`, `Properties<DateTime>()` or `Properties<Guid>()` in `ConfigureConventions`, and no hand-written converter on a Warp entity property — **this release is a no-op for you.** Warp's model comes out byte-for-byte identical (verified property by property: same store types, same nullability, same converters), `dotnet ef migrations add` after upgrading produces an **empty** migration, and nothing below applies.

**If it does declare one, Warp was not working for you before this release** — not degraded, not working — and the upgrade needs Warp's tables rebuilt. The [what you need to do](#what-you-need-to-do) section is the whole procedure.

### Warp's columns keep Warp's types

A consuming context is free to write this, and plenty do:

```csharp
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    configurationBuilder.Properties<Enum>().HaveConversion<string>();
}
```

Your context owns the schema, so that convention created `Job.Kind`, `Job.CurrentState`, `Job.CancellationMode` and `Job.ContinuationOptions` as `text` — the four enum properties Warp had left to convention, while its other 19 were pinned. Two independent surfaces then broke, and between them nothing ran:

- The providers' atomic claim statements compare against **integer literals** — `"current_state" = 1` — because a claim has to be a single statement. `WarpWorkerService` never claimed a job and `ScheduledJobActivation` never activated one.
- The Warp **server context** — the runtime-only mirror that carries all server-internal DB work — reflects your model's resolved table and column **names**, not its value converters. It kept mapping those columns as `int` and emitted integer literals against `text`, so `Orchestrator`, `MessageRouter` and `StaleJobRecovery` failed every tick with `42883: operator does not exist: text = integer` (SQL Server: a conversion failure on the same comparison).

Publishing, the outbox and the entire dashboard kept working throughout, because on your own context EF knows about the converter. The symptom was jobs piling up in `Enqueued` forever, with the errors only in the worker's logs.

The same hole existed for two more families, with the same two consequences: `Properties<DateTime>().HaveConversion<long>()` stored every Warp timestamp as `bigint` (and, incidentally, discarded Warp's UTC `Kind` stamp), and `Properties<Guid>().HaveConversion<string>()` stored every Warp key as `character varying(36)` while the server context read `uuid`.

`ApplyWarpModel` now finishes by pinning all three families on its own entity types — enums to `integer`, `DateTime` to the provider's native timestamp with Warp's UTC converter, `Guid` to the native `uuid`/`uniqueidentifier`. The pass is scoped by assembly to Warp's own entities, so **your** entities keep every convention you declared; a Warp entity's storage is no longer influenced by them.

**Why this is a major version rather than a patch:** in 4.x, a converter already present on a Warp entity property was deliberately preserved, and that is documented behaviour. It is now overridden. If you set one by hand — `modelBuilder.Entity<Job>().Property(x => x.CreateTime).HasConversion<long>()` — it stops taking effect. That is the intended outcome: how Warp stores its own columns is a contract its claim SQL depends on, not a preference. Remove such a converter; keeping it is now a no-op rather than an error.

**Scope:** the pass covers Warp's own entity types. An entity a third-party addon contributes through `WarpConfiguration.EntityConfigurators` is outside it and can still be retyped by a convention; no in-tree package uses that seam.

**What is still not neutralised:** conventions that change a *facet* rather than a type — `Properties<string>().HaveMaxLength(n)`, `HaveColumnType(...)`, `HavePrecision(...)` — continue to reach Warp's columns, and Warp cannot tell them apart from its own explicit facets. A model-wide string length cap in particular will truncate job payloads. Scope facet conventions to your own types.

### What you need to do

| Your `ConfigureConventions` | On upgrade |
|---|---|
| No model-wide conversion convention | **Nothing.** Empty migration, no behaviour change. |
| `Properties<Enum>().HaveConversion<string>()` | Rebuild Warp's tables, or convert 4 columns (SQL below). |
| `Properties<DateTime>()` / `Properties<Guid>()` conversion | Rebuild Warp's tables. |
| A hand-set converter on a Warp entity property | Remove it; rebuild the tables if the database already has that shape. |

**Generate a migration after upgrading and inspect it.** An empty migration means you are in the first row and done. If instead it contains `AlterColumn` operations against Warp's tables, you are in one of the others — and note that the generated migration **will not run**: it emits bare `ALTER TABLE warp.job ALTER COLUMN kind TYPE integer` statements, which Postgres rejects (`42804` — it wants a `USING` clause, and it rejects them even when the table is empty) and which SQL Server fails on converting `'Enqueued'` to `int`. That failure is expected, not a bug to work around.

**The recommended path is to rebuild Warp's tables** — revert the Warp migration, or drop the `warp` schema, then re-migrate on 5.0.0. Warp never executed a job for you, so the only rows that can exist are jobs that never ran and dashboard residue. For a `DateTime` or `Guid` convention this is the only sane path: the wrong physical type is on every timestamp and key column across ~30 tables.

If you have queued work you must keep **and** the enum convention is the only one you declared, the conversion is four columns in one table (every other Warp enum column was always an integer). Hand-edit the generated migration — on Postgres, replace the four `AlterColumn` calls with the cast spelled out (column names follow your own naming convention; snake_case shown, and the dependent indexes are rebuilt automatically):

```sql
ALTER TABLE warp.job ALTER COLUMN kind TYPE integer
  USING CASE kind WHEN 'Job' THEN 1 WHEN 'Message' THEN 2 WHEN 'Batch' THEN 3 END;
ALTER TABLE warp.job ALTER COLUMN current_state TYPE integer
  USING CASE current_state WHEN 'Enqueued' THEN 1 WHEN 'Awaiting' THEN 2 WHEN 'Processing' THEN 3
    WHEN 'Completed' THEN 4 WHEN 'Failed' THEN 5 WHEN 'Deleted' THEN 6 WHEN 'Scheduled' THEN 7 END;
ALTER TABLE warp.job ALTER COLUMN cancellation_mode TYPE integer
  USING CASE cancellation_mode WHEN 'None' THEN 0 WHEN 'Graceful' THEN 1 END;
ALTER TABLE warp.job ALTER COLUMN continuation_options TYPE integer
  USING CASE continuation_options WHEN 'OnlyOnSucceeded' THEN 1 WHEN 'OnAnyFinishedState' THEN 2 END;
```

On SQL Server, keep EF's `AlterColumn` calls — they drop and recreate the dependent indexes for you — and prepend a `migrationBuilder.Sql` that rewrites the names to their numeric form first (`SET [CurrentState] = CASE [CurrentState] WHEN 'Enqueued' THEN '1' ... END`), after which the type change converts cleanly. Run `SELECT DISTINCT kind, current_state FROM warp.job` first either way: a value the map does not cover becomes `NULL`, and the alter then fails on the non-nullable column.

The workaround posted on the issue — re-pinning the four properties in your own `OnModelCreating` — is no longer needed and can be removed. Leaving it in place is harmless; it declares exactly what Warp now declares.

Model-level tests now assert that every enum, `DateTime` and `Guid` property in the Warp model keeps its pinned storage under a context that retypes all three, that the server context and your context agree on every Warp column type, and that your own entities keep their convention — so a new entity cannot reopen the hole. See **[EF Core integration](./operations/ef-core-integration.md#naming-conventions-are-honoured-type-changing-conventions-are-not)**.

Reported in [#279](https://github.com/moberghr/warp/issues/279).

## 4.1.0

*2026-08-18*

Minor release, no schema change. One **breaking API removal, confined to outbound adapters** — `UseResilience` is gone and `Warp.Adapters.Http` no longer depends on Polly. Alongside it, four correctness fixes on the server-task path, found by auditing whether the 3.0 server-context migration was actually complete, plus a recurring-job reporting fix. Three changes affect behaviour a host may be reading today: the adapter change **removes a public method**, one **adds a startup exception** for a configuration shape that was previously accepted and silently half-applied, and one **stops advancing the recurring-job `Last Execution` column** for definitions left disabled — all below.

### Outbound adapters no longer depend on Polly

`Warp.Adapters.Http` no longer references `Microsoft.Extensions.Http.Resilience`, and `WarpAdapterHttpOptions.UseResilience(...)` is **removed**. Resilience becomes a handler you supply, wired through the escape hatch that was always there. This affects `Warp.Adapters.Refit` too: `AddAdapter<TApi>(...)` configures the same `WarpAdapterHttpOptions`, so a Refit adapter that called `UseResilience` migrates identically.

Adapters are an *observability* feature. Referencing a resilience stack from the binding package meant every consumer of `Moberg.Warp.Adapters.Http` restored `Microsoft.Extensions.Http.Resilience`, `Polly.Core`, `Polly.Extensions`, and `Polly.RateLimiting` — four packages pulled in to support an opt-in feature most adapters never enable, since [observe-first](./features/adapters.md#observe-first-rollout-recommended) is the documented rollout. `UseResilience` was a two-line passthrough to `AddStandardResilienceHandler()`, and it put `HttpStandardResilienceOptions` — a type from that dependency — into Warp's public API, so the coupling could not be dropped later without a break. A library should not choose your retry library for you; Warp now depends on `Microsoft.Extensions.Http` alone and stays out of that decision.

Polly's July 2026 [Open Source Maintenance Fee](https://thepollyproject.org/2026/07/14/polly-osmf-announcement.html) prompted the review but is not the reason. Polly's licence is unchanged BSD-3-Clause, the fee is a sponsorship request rather than a licence term, and nothing about it obliged this change.

To migrate, add the resilience package to your own project and move the call onto the adapter's `IHttpClientBuilder`:

```csharp
// 4.0
opt.AddAdapter("acme-payments", a =>
{
    a.BaseUrl = new Uri("https://api.acme.example");
    a.UseResilience(r => r.Retry.MaxRetryAttempts = 3);
});

// 4.1 — dotnet add package Microsoft.Extensions.Http.Resilience
opt.AddAdapter("acme-payments", a =>
{
    a.BaseUrl = new Uri("https://api.acme.example");
    a.ConfigureHttpClientBuilder(b => b.AddStandardResilienceHandler(r => r.Retry.MaxRetryAttempts = 3));
});
```

**Behaviour is unchanged.** Handlers registered through `ConfigureHttpClientBuilder` occupy exactly the slot the resilience handler used to: inside the observing `WarpAdapterHandler` (a call that succeeds on retry #3 is still one recorded row, not three) and outside `WarpAdapterRateLimitHandler` (each physical attempt still spends its own shared-rate-limit token). Any `DelegatingHandler` works — a hand-rolled retry or a vendor SDK's policy handler wires up identically.

Adapters that never called `UseResilience` need no change — including the built-in `warp-webhooks` adapter, which owns its own retry schedule and deliberately never had a resilience handler.

| Removed | Replacement |
|---|---|
| `a.UseResilience()` | `a.ConfigureHttpClientBuilder(b => b.AddStandardResilienceHandler())` |
| `a.UseResilience(o => ...)` | `a.ConfigureHttpClientBuilder(b => b.AddStandardResilienceHandler(o => ...))` |

One visible side effect: the persisted `AdapterDefinition.ConfigSummary` string drops its `resilience=on|off` token, since registration can no longer observe whether a user handler is present, and the dashboard's adapter **Policy** card drops the matching badge. Existing rows are rewritten by the flusher on the next call; the dashboard ignores the stale token in the meantime. Cluster-shared rate limiting, capture tiers, and every other adapter behaviour are untouched.

### Core settings shared by `AddWarp` and `AddWarpServer`

`WarpServerConfiguration` extends `WarpConfiguration`, but the two are separate `IOptions` singletons — and a host that calls **both** entry points with their own lambdas gets two different objects. Since the server type *inherits* every Core setting, each object presented a complete-looking view of settings it might not own: `ExpirationCleanup`'s retention caps, `StatisticRollup`'s metrics-retention tiers and the worker's `ApplicationName` read defaults while the Core services read the configured values.

Warp now folds the two together at registration, in either call order, so every consumer sees one set. A Core setting configured in one lambda and left at its default in the other is carried across; configured in **both to different values it throws**, naming the property and both values, because nothing distinguishes which lambda was meant to win:

```
InvalidOperationException: Warp configuration conflict: 'Schema' is set to 'warp' in the AddWarp
lambda and to 'jobs' in the AddWarpServer lambda. It is a Core-level setting shared by both, so
set it in exactly one of them.
```

A host that hits this on upgrade was already running on one of the two values with the other silently ignored — the message names the setting to move. Setting the same value in both is fine, and a host that calls only `AddWarpServer` is unaffected. See **[Configuration](./operations/configuration.md)**.

### Fixed

- **Webhook stuck-delivery recovery no longer stalls `StaleJobRecovery` on SQL Server.** The sweep ran on the user's `DbContext` — it enqueued through `IPublisher`, which is bound to it — so its live-job probe ran on a second connection while the stale-job sweep in the same tick still held row locks on the `Job` rows it scanned. Under read-committed locking (SQL Server without RCSI) that is a wait on a transaction which cannot commit until the sweep returns: the task died on its command timeout every tick, and **neither** stale jobs nor stuck deliveries were recovered while the condition held. Postgres was unaffected (MVCC readers do not block). Both sweeps now run on the server context, and the executor job is staged directly instead of through the publisher — which also means a recovered executor is always restarted on a second crash, rather than only when the host had registered `AddNoRestart()`.
- **Crash-recovery requeues now wake workers.** A stale job flipped back to `Enqueued` announced nothing, because the push-notification capture only sees newly *added* job rows and a requeue modifies an existing one. The job then waited out a worker's polling backoff — up to `MaxPollingInterval`, which `UseDatabasePush()` raises to 5 minutes — immediately after the crash it was recovering from.
- **`ScheduledJobActivation` announces activations after its transaction commits.** It dispatched the `JobEnqueued` wake inline, from inside the server-task host's lock transaction, so a woken worker queried for rows that were not committed yet and went back to sleep having found nothing. The wake now fires post-commit.
- **Disabled recurring jobs no longer read as if they were still firing.** A disabled definition was never executed — the scheduler records a skipped firing and creates no job — but the skip path advanced `LastExecution` and `NextExecution` exactly like a real firing, so the dashboard showed both columns creeping forward on a job that had not run since it was disabled. (The contradiction was visible in the same row: **Last Result** filters skipped firings out, so it correctly showed nothing beside a ticking **Last Execution**.) `LastExecution` now moves only when a job actually ran, so **a definition left disabled will see that column freeze where it previously advanced**, and one that never ran keeps reading `Never`. `NextExecution` still advances internally — freezing it would leave the row permanently due and record one skipped entry per scheduler tick instead of one per cron occurrence — but the dashboard renders `—` for a disabled definition rather than a firing time that will not produce a job. The scheduler's server-task history entry also counts the two outcomes separately (`Scheduled 3 recurring jobs, skipped 1 disabled`) instead of reporting skips as scheduled work. Manual **Trigger** still overrides the disabled state, unchanged.

### Dependencies

Clears 35 of the 37 open Dependabot alerts, all in the two npm lockfiles — every one a transitive bump, so no `package.json` changed.

One of them reaches a published package. The dashboard bundle embedded in `Moberg.Warp.UI` is rebuilt from `src/ui/package-lock.json` at pack time, so it picks up **react-router 7.17.0 → 7.18.2** (via `react-router-dom`), clearing five advisories. The dashboard renders as a client-only `BrowserRouter` SPA with no SSR and no RSC, so exactly one of the five is reachable in that configuration: a **protocol-relative open redirect via a backslash in `<Link>` and `useNavigate`** (`GHSA-wrjc-x8rr-h8h6`, medium — a bypass of the earlier CVE-2025-68470 fix). The other four need a server-side or React Server Components router: SSR hydration constructor injection through `deserializeErrors()` (`GHSA-337j-9hxr-rhxg`), unauthenticated denial of service via inefficient server route matching (`GHSA-chx6-hx7r-mcp5`), missing protocol validation in `RSCErrorHandler` (`GHSA-h8fp-f39c-q6mh`), and an RSC-mode CSRF bypass executing actions ahead of a 400 response (`GHSA-qwww-vcr4-c8h2`).

The rest ship nowhere. In `src/ui` they trace to `shadcn` (a scaffolding CLI) or `vite`, and in `website` to the Docusaurus toolchain; nothing imports them from dashboard source, so none reaches a published package: **nanoid 3.3.18**, **postcss 8.5.26**, **js-yaml 4.3.1** (and 3.15.1 under `gray-matter`), **brace-expansion 1.1.18 / 5.0.9**, **hono 4.13.2**, **undici 7.29.0**, **ip-address 10.5.0**, **fast-uri 3.1.5**.

Two alerts stay open because they cannot be closed yet: **image-size** (`GHSA-w3rx-r6r6-pgpr` and `GHSA-5p2g-fcmc-qvqq`, both high — infinite loops in the ICNS and JXL/HEIF parsers) has no patched version published upstream. It reaches the repo only through `@docusaurus/mdx-loader`, so it runs at docs-build time over images committed to this repository and is absent from every published package. It clears when Docusaurus releases a version that moves off it.

## 4.0.0

*2026-08-13*

**Breaking, code-only — no schema migration.** The dashboard is now exposed as routed ASP.NET Core endpoints, so you gate it with the framework's own authorization instead of a Warp-specific filter. The break is confined to dashboard setup: nothing about job execution, the worker, or the data model changes. Three bug fixes and two dashboard improvements that landed after 3.11.0 ship here as well.

### Why

`IWarpAuthorizationFilter.Authorize(HttpContext) → bool` could express only two outcomes, but HTTP has three: allowed, denied-because-anonymous (challenge, so the browser reaches a sign-in), and denied-because-unpermitted (forbid). Warp returned a bare **401 for both**, so a signed-out visitor opening the dashboard hit a dead page while every other route in the host app redirected to its identity provider.

`UnauthorizedRedirectUrl` was the option built to fix that and could not: it redirected on *every* denial, so an authenticated user who lacked the permission was sent to sign in, came back in an identical state, and **bounced forever**. The filter could not tell Warp which kind of "no" it meant, so the option could not either. Consumers worked around it with their own middleware ahead of `UseWarpUI`, hardcoding Warp's route prefix and sniffing `Accept: text/html` to keep XHR on 401.

Being synchronous, the filter also forced a blocking `.GetAwaiter().GetResult()` on any permission check that read a database.

Authorization policies fix all three, and Warp ends up with *less* public surface than before. Reported from [#266](https://github.com/moberghr/warp/issues/266).

### Migration

`MapWarpUI` returns an endpoint builder spanning the SPA shell, the REST API and the SignalR hub, so one convention gates all three:

```csharp
// 3.x
app.UseWarpUI(options =>
{
    options.Authorization = new MyAuthFilter();
    options.UnauthorizedRedirectUrl = "/login";
});

// 4.0
app.MapWarpUI("/warp").RequireAuthorization("WarpDashboard");
```

| Removed | Replacement |
|---|---|
| `app.UseWarpUI(...)` | `app.MapWarpUI(...)` |
| `IWarpAuthorizationFilter` / `options.Authorization` | an authorization policy + `.RequireAuthorization("...")` |
| `options.UnauthorizedRedirectUrl` | your scheme's `LoginPath` / `AccessDeniedPath` |
| `options.UseBuiltInLogin<T>()` | `services.AddWarpDashboard().AddBuiltInLogin<T>()` + `.RequireWarpDashboardLogin()` |
| `LocalRequestsOnlyAuthorizationFilter` | `services.AddWarpDashboard()` + `.RequireLocalRequests()` |
| `namespace Warp.UI.UIMiddleware` | `namespace Warp.UI` (`WarpUIOptions` moved with it) |

Every removal is a compile error with a one-line fix — the same shape as the 2.0 `AddWarpWorker` → `AddWarpServer` rename. An open-access dashboard is `app.MapWarpUI("/warp");` and behaves exactly as before.

If you wrote your own `IWarpAuthorizationFilter`, [the migration guide walks both cases](/docs/operations/dashboard-auth#if-you-wrote-your-own-iwarpauthorizationfilter) with before-and-after code. The one that needs care is a filter that did **not** consult the signed-in user — an API-key header, an IP allowlist, a shared secret. Signing in cannot satisfy a rule like that, so a plain `RequireAuthorization` would try to challenge an anonymous caller, and in a host with no authentication scheme registered that throws. Pin `WarpDashboardDefaults.DenyScheme` on the policy and denials render as 403 instead.

The built-in login is now a real `AddCookie` authentication scheme rather than a hand-rolled protected cookie. Three consequences worth knowing: `AddBuiltInLogin<T>()` **registers your `IWarpCredentialValidator` for you** (`UseBuiltInLogin<T>()` did not, so hosts had to remember a separate `AddScoped`), the session expiry is now **enforced server-side** (the old cookie's embedded timestamp was never checked on read, so a captured cookie stayed valid until the data-protection keys rotated), and an explicit `AddDataProtection()` call is no longer needed.

`RequireWarpDashboardLogin()` gates the API and the hub while leaving the SPA shell anonymous — the shell renders the login form, so gating it would challenge the page that collects the credentials. This preserves the 3.x experience exactly.

### Also in the authorization rework

- **Registering the built-in login gates the dashboard by itself.** `AddWarpDashboard().AddBuiltInLogin<T>()` applies its policy to the API and hub when you map the dashboard, so the half-configured shape — services registered, `RequireWarpDashboardLogin()` forgotten — cannot leave a dashboard that renders a login page while every API route answers anonymously. The explicit call remains available and is idempotent. This restores exactly what `UseBuiltInLogin<T>()` guaranteed in 3.x. Applying a policy of your own **replaces** the login gate instead of stacking on it, and the SPA then stops offering a login form that could not grant access.
- **Warp owns every path under the route prefix.** The shell's catch-all claims `{prefix}/{**path}`, so content your own app serves under the dashboard prefix via middleware is no longer reachable — in 3.x unmatched paths continued down the pipeline. Move such content outside the prefix; host endpoints with literal routes still win over the catch-all.
- **`GET {prefix}/api/auth/status` is only mapped with the built-in login.** The probe is necessarily anonymous, so mapping it unconditionally bypassed whatever gate was applied and answered a constant `true`.
- **The route prefix is normalized and validated.** `"warp"`, `"/warp"` and `"/warp/"` are equivalent; the application root throws instead of building a catch-all that swallows every request.
- **API responses carry an `X-Warp-Api` header,** which the SPA uses to distinguish a genuine API response from a sign-in redirect it transparently followed. Expired-session recovery also now handles a request killed by CORS (how a cross-origin challenge presents) and deliberately ignores 403, which would otherwise reload forever.
- **Mapping two dashboards with the built-in login registered throws** rather than silently issuing cookies scoped to the wrong path.
- **Gating is now uniform across the whole route prefix.** In 3.x the per-extension static files under `/warp/_ext/{name}` were registered ahead of the auth check and served unconditionally. In 4.0 the dashboard's endpoints serve the SPA bundle and extension JS themselves, so one convention covers the shell, its assets, the API and the hub. Conditional requests are preserved — assets still answer `If-None-Match` / `If-Modified-Since` with a 304.
- **The SignalR hub is gated by authorization, not an endpoint filter.** Endpoint filters do not run for hub endpoints, so a filter-based design would have silently left negotiate open; a regression test now asserts the hub is covered.
- **Expired-session recovery in the SPA.** When the host owns authentication, a 401 (or an API response that turns out to be sign-in HTML) triggers a single guarded reload, converting a dead XHR into a navigation your challenge can act on.

See [Dashboard Authorization](/docs/operations/dashboard-auth) for the full set of shapes.

### Fix: job states read "Unknown" when the host configured JSON options

The dashboard API is minimal APIs returning POCOs, so it serialized with the host's **process-wide** `ConfigureHttpJsonOptions`. A host that registered a `JsonStringEnumConverter` — a common choice — reshaped Warp's payloads as a side effect: `currentState` arrived as `"Failed"` instead of `5`, so every state badge read **Unknown**, job detail lost its Requeue and Delete buttons (they test `kind === 1`), and the "Cancelling…" badge could never render. A `PropertyNamingPolicy` change broke it the same way.

The dashboard API and the bundled SPA ship together as one closed contract, so Warp now pins its own response format (camelCase names, numeric enums) for everything under `{RoutePrefix}/api`. Nothing is required of you and there is no setting to get wrong — configure JSON however your own API needs it. Inbound [`Warp.Http`](/docs/features/http) endpoints are deliberately unaffected: those are *your* public API and keep honouring your options.

### Fix: endpoint calls record the real wire status when a handler exception is mapped upstream

A Warp HTTP endpoint whose handler threw an exception that a **host** exception middleware later translated into a status (the common `NotSignedInException` → 401 shape) was recorded with `StatusCode = 200` — the never-written ASP.NET default, snapshotted while the exception was still unwinding, before the host middleware ran. The call-detail page then showed the contradiction: status 200, outcome Failed, an exception pane.

Recording for an exception that escapes before the response starts is now deferred to response completion, so the row carries the **final wire status** (the 401 the client actually received; a genuinely unhandled exception records the server's 500). The outcome derives from that status: ≥ 500 is `Failed`, a host-mapped 4xx counts like any other 4xx — a client error, kept off the endpoint error rate — while the exception type and message stay on the row. Exception-bearing calls are never dropped by `RecordCalls = FailuresOnly` or sampling, and `OnFailure` capture tiers treat them as failures, so the diagnostic detail is still captured. An exception thrown after the response started (a truncated 2xx on the wire) still records `Failed`. Error grouping follows the same split: a host-mapped 401 now mints a 4xx status-code issue for its route instead of an exception issue.

### Fix: recurring jobs no longer wait out the polling backoff

`RecurringJobScheduler` created its firing directly in `State.Enqueued` and returned without announcing it — the only enqueue site in Warp that fired neither the in-process `JobEnqueued` signal nor the cross-process push notification. `Publisher`, `MessageRouter`, `ScheduledJobActivation`, the worker outbox and "Trigger Now" all announce their enqueues; this one didn't. An otherwise idle worker therefore discovered a cron firing only on its next backoff poll.

How long that took depends on `MaxPollingInterval` — 30 seconds by default, and **5 minutes if you call `UseDatabasePush()`**, which raises the cap precisely because push is assumed to do the waking. Enabling push therefore made recurring-job pickup *worse*, and a single-process deployment (API and worker in one host) got no wake at all despite needing no database round-trip to do it.

Recurring firings are now claimed as promptly as anything published through `IPublisher`. Two visible effects:

- The gap between a cron occurrence and the handler starting drops from up to `MaxPollingInterval` to the usual sub-second wake.
- Queue-wait on the [Queues page](./features/queue-metrics.md) stops being dominated by multi-minute recurring samples. On a queue whose only traffic is recurring jobs, that was every sample — an average wait of minutes on a queue with zero backlog.

Existing `qwait` history is not rewritten: the lifetime average still carries the old samples, and the improvement shows in the hourly buckets from the upgrade onward.

### The Counters page is split into per-family tabs

The page rendered every `Counter` / `Statistic` key as one alphabetical table over one chart, which made most of it unreadable: a per-job-type duration **sum** in the hundreds of thousands of milliseconds shared an axis with an execution count of 2, so the count sat flat on zero; dimensions were raw assembly-qualified type names; and global `stats:` totals were interleaved with per-type, per-queue, per-adapter and per-endpoint keys.

Each family now gets its own tab, pivoted to one row per dimension (short type name, namespace beneath it) with duration sums and histogram buckets folded into derived **Avg** and **p95** columns rather than shown as raw count-shaped numbers. Web vitals read p75. Charts plot one metric at a time over the top 10 series and state on screen how many were dropped; tooltips drop zero-valued series and sort by value, so hovering answers what moved in that hour. Unrecognised keys fall through to an **Other** tab and render raw, so an addon's keys are never silently dropped. Per-application slices stay separate rows — merging them into the cluster-wide row would double every count.

This also fixes a latent blank chart: the canvas was swapped for a placeholder while loading, so the mount-once creation effect could fire with no canvas and never run again. See [Counters](/docs/dashboard/health/counters).

### The recurring job list shows the last run outcome

The list carried only `LastExecution`, a timestamp stamped at *enqueue* time, so whether the last firing succeeded was visible only by opening the detail page. A **Last Result** column now shows the state of the most recent real run and links to that job. A skipped firing is not a run, so a disabled definition keeps reporting the outcome of its last actual execution; a definition that has never fired shows `—`, and one whose job row has since been cleaned up says so. No schema change and nothing added to the worker path — the state is reached through `RecurringJobLog` in a two-step fetch. See [Recurring Jobs](/docs/dashboard/workloads/recurring).

## 3.11.0

*2026-08-12*

Additive, but **this release requires a migration** — one new index on `job`. Everything else is additive with no schema impact: the new metric keys are new rows in the existing `Counter` / `Statistic` tables. Two deliberate behaviour changes affect **what numbers you see**, not how jobs execute; a third relaxes several background-task intervals, trading latency for a much quieter idle server.

:::warning[Migration required — read before upgrading]

Earlier drafts of these notes said "no migration". **That is no longer true.** See [Migration: one new index on `job`](#migration-one-new-index-on-job) below, including the note on building it without a write outage.

:::

### Migration: one new index on `job`

Run `dotnet ef migrations add <Name>` against your `DbContext` and apply it. The migration contains a single statement:

```sql
CREATE INDEX ix_job_current_state_schedule_time
    ON warp.job USING btree (current_state, schedule_time);
```

**Why.** `ScheduledJobActivation` runs `UPDATE job SET current_state = 1 WHERE current_state = 7 AND schedule_time <= now() RETURNING id, queue, schedule_time` on every tick. It filters `current_state` **without** `kind`, so it cannot use the leading column of the existing `(Kind, CurrentState, Queue, ScheduleTime)` index. The planner instead used `(Kind, CurrentState, CreateTime)` on `current_state` alone, heap-fetched **every** row sitting in `Scheduled`, and discarded the future-dated ones. On 250,000 job rows with 5,675 in `Scheduled` that cost **31.8 ms and 2,686 buffers per tick**; with the index it is **0.35 ms and 4 buffers**, because the 2,841 rows previously fetched-and-discarded are now excluded by the index condition.

The cost is **+17.8% on a bulk insert and +8.9% on a bulk state transition** — about **5 µs of database time over a job's entire life** (one insert plus roughly three state transitions) — and 9.2 MB of index against 71 MB of existing `job` indexes. The worker's claim query was re-checked with and without: identical plan, no regression.

**The SQL Server provider's activation statement has the identical predicate**, so the index applies there too and is emitted by the same migration.

:::danger[Building the index locks the table]

A plain `CREATE INDEX` takes a lock that **blocks writes to `job` for the whole build**. On a large `job` table that is a write outage — jobs cannot be published or claimed while it runs. If that matters, hand-edit the generated migration before applying it:

- **PostgreSQL** — `CREATE INDEX CONCURRENTLY` (must run outside a transaction; in EF Core, use `migrationBuilder.Sql(..., suppressTransaction: true)`).
- **SQL Server Enterprise** — `WITH (ONLINE = ON)`.

:::

**When this index is not worth it.** There is **no jobs/sec break-even** — write cost scales with your job rate and read cost scales with how many rows sit in `Scheduled`, which is itself the job rate times the fraction delayed times the average delay, so throughput appears on both sides and cancels. **The deciding variable is how long work sits in `Scheduled`.** Warp's defaults keep that high: retry delays are `[15, 60, 300]` seconds, the webhook retry schedule is `[1m, 10m, 1h, 6h]` (a delivery in its six-hour backoff holds a `Scheduled` row for six hours), and saga timeouts and rate-limit `Wait` reschedules park rows there too. But if you run **no retries, no webhooks, no sagas and no scheduled jobs**, nothing accumulates in `Scheduled`, the read cost this removes was never being paid, and you are buying ~18% insert overhead for nothing — drop the index from the generated migration. See [Queue metrics](./features/queue-metrics.md#scheduled-jobs-and-the-currentstate-scheduletime-index).

> **Correction.** An earlier analysis on this branch described the pre-index plan as a **sequential scan** costing ~115 ms. That was wrong — it came from a test seed whose `parent_job_id` column was entirely NULL, which changed which index the planner found usable. Against a realistic seed the pre-index plan is an index scan and the real cost is 31.8 ms of pointless heap fetching. The 31.8 ms figure is the one to trust.

### Requeue and outcome metrics get a reason

`stats:requeued` was a single flat number covering retry backoff, mutex waits, rate-limit waits and saga conflicts alike, and `stats:deleted` mixed operator deletes with mutex skips, rate-limit skips and timeout deletes. Both now carry a breakdown alongside the unchanged totals:

```
stats:succeeded                 top-level total — a success is not unsuccessful, so it sits
                                outside the umbrella
stats:unsuccessful              umbrella — DERIVED on read as failed + deleted, never stored
  stats:failed                  state total
    stats:failed-retry-exhausted / -saga
  stats:deleted                 state total
    stats:deleted-timeout / -concurrency / -ratelimit / -saga
stats:requeued                  top-level total — a requeue is not a terminal outcome, so it
                                sits outside the umbrella too
  stats:requeued-retry / -concurrency / -ratelimit / -circuitbreaker / -saga / -manual / -recovery
stats:retried-jobs              standalone — distinct jobs that entered retry, not retry events
```

Totals are written independently of the breakdown, so nothing needs summing, and an outcome with no attributable cause (a plain handler throw with no addon involved) still lands in its total — the difference between a total and the sum of its reasons is the unattributed remainder.

Retry **exhaustion** is now distinguishable from a first-attempt failure, which it never was: the retry behaviour used to signal exhaustion by setting no outcome at all, producing exactly the same observable event as a job with no retry policy.

The umbrella is **computed on read as `failed + deleted`** and is never written as a `Counter` row. Ten sites move those two totals, and a stored umbrella would have to be maintained at every one or under-report. Only those two belong under it: a **success is not unsuccessful**, and a **requeue is not terminal** — the job runs again and lands in one of the other totals — so both stay top-level.

`Reason` is a new `init` property on the public `JobOutcome`, typed as the closed `OutcomeReason` enum. Custom pipeline behaviours may set it. It is deliberately not a free-form string: an unbounded reason would mint an unbounded number of `Statistic` rows. The token lookup returns `unknown` for an unmapped member rather than throwing — it runs inside the job's own `catch`, where a throw would be laundered into a fake handler failure and re-poison the job forever; a guard test keeps every member mapped.

New meter: **`warp.job.requeued`** (`job.type`, `queue`, `reason`, `application`), always emitted. Concurrency and rate limiting previously emitted spans only, which are sampled — a requeue was not a countable signal. The concurrency and rate-limit **keys** are deliberately not tags (unbounded and PII-adjacent); they stay on the span.

### Dashboard requeues and crash recovery are now counted

Requeueing from the dashboard, and recovering a job whose worker died, both wrote a `Requeued` log row and **no counter at all** — so `stats:requeued` silently under-reported every operator action and every recovered crash. Both now count, attributed as `-manual` and `-recovery`.

### Behaviour change: retries are reported as retried, not failed

`RetryOptions.Delays` defaults to `[15, 60, 300]`, so a retry is scheduled into the future and lands in `Scheduled`, not `Enqueued`. The worker's OpenTelemetry status label tested only `Enqueued`, so **every default-configured retry attempt was emitted as `status=failed`** on `warp.job.completed` and `warp.job.duration`, and `warp.job.retried` never fired. The database recorded the same attempt correctly as a requeue, so the two disagreed.

**If you alert on `warp.job.completed{status=failed}`, your failure count will drop and a `status=retried` series will appear.** Job execution is unchanged — only the label.

### Behaviour change: outcome stats are append-only

`stats:succeeded`, `stats:failed` and `stats:deleted` used to be **decremented** when a requeue or delete undid the outcome already recorded. That is removed, on the principle that **a metric records an event and current state is a query**:

- The decrement wrote only the lifetime key, never an hourly bucket — so a lifetime total already disagreed with the sum of its own buckets.
- The dashboard throughput chart deltas these counters, and a decrement could drive that delta negative (silently clamped to zero, under-reporting the tick).
- Failed jobs never auto-expire, so the **Failed tile** — a live `Job` query — already answers "how many are failed right now", accurately and permanently. The decrement made the counter a worse copy of that query while destroying the only thing a counter uniquely provides: "how many ever failed".

**These three totals will read higher than before for anyone who requeues or deletes jobs**, and they no longer decrease. Dashboard tiles and navigation badges are unaffected — they query the `Job` table, not these counters.

### Behaviour change: the circuit breaker now counts retry exhaustion

With the breaker registered **outer** of retry (the documented order — "Circuit Breaker short-circuits before Retry"), the terminal failure of a retried job never incremented `FailureCount`: the breaker skipped any attempt that carried a `JobOutcome`, and retry exhaustion now carries one. The breaker counts a `Failed` outcome as the dependency failure it is; reschedule and delete outcomes are still skipped. If you run breaker-outer, circuits that never opened during retry-exhausting outages will now open — that is the feature working, not a regression. In any registration order, a handler that stamps a `Failed` outcome itself and then throws now also counts toward its circuit — a deliberately failed attempt is a failure.

### Behaviour change: `retry-exhausted` is only stamped when a retry budget existed

`RetryOptions.MaxRetries` defaults to `0` and the retry behaviour runs for every job once `AddRetry()` is called — so a job type with no `[Retry]` attribute had its first and only failure labelled `stats:failed-retry-exhausted`. Zero-budget failures are now unattributed (they land in the remainder row on the Counters page, where they belong). If you chart `stats:failed-retry-exhausted`, expect it to drop to only genuinely exhausted retries.

### Startup validation: singleton-lease renewal margin

`AddWarpServer` now throws when `BackgroundServiceLeaseTtl` (or its 30s default) is less than **3× `HealthCheckInterval`** — the lease is renewed by the heartbeat, and a thinner margin lets one slow round-trip hand a running singleton service to a second server. **A config that started before may fail at startup after upgrading** (e.g. an explicit 10s TTL against the new 5s heartbeat default, or a heartbeat raised past 10s with the TTL left at its 30s default). The exception names both knobs; raise the TTL or lower the interval.

### Behaviour change: the implicit worker group follows `DefaultQueue`

The `Publisher` now honours `WarpConfiguration.DefaultQueue` (previously ignored — untargeted publishes always landed on the literal `"default"`). To keep the pair coherent, a server whose `Queues` is left untouched now polls `[DefaultQueue]` instead of the literal `"default"` — so setting only `DefaultQueue = "orders"` publishes to `orders` **and** processes it, instead of stranding every job on a queue no worker polls. An explicitly set `Queues` is never widened.

### Behaviour change: quieter idle — seven background-task intervals relaxed

An idle Warp server had grown noisy. On the recommended `dispatcher-push` configuration it was issuing **2.9 database queries per second doing nothing at all**, against 1.2 q/s measured in May. Per-loop attribution (30s window, 3 runs, every run reproducing the same command totals exactly) found the two biggest contributors were not the newer background tasks but the two oldest cadences:

| Loop | Interval | Commands / 30s | Share of idle traffic |
|---|---|---:|---:|
| `ScheduledJobActivation` | 5s | 24 | 28% |
| `Heartbeat` | 3s | 20 | 23% |
| everything else (11 loops) | — | 43 | 49% |

Together those two were **51%** of all idle database traffic. Seven defaults have been relaxed in total:

| Setting | Was | Now | What gets slower |
|---|---|---|---|
| `PollingInterval` | 1s | **10s** | Backoff **floor** for a worker that just went idle — see below |
| `ScheduledActivationInterval` | 5s | **10s** | Worst-case `ScheduleTime` → eligible-for-pickup latency |
| `MessageRoutingInterval` | 1s | **10s** | Worst-case `IMessage` → child jobs latency (poll-only) |
| `HealthCheckInterval` | 3s | **5s** | Pause propagation; singleton-lease renewal cadence |
| `BacklogSampleInterval` | 15s | **60s** | Refresh rate of the Queues page backlog gauges |
| `ErrorGroupingInterval` | 15s | **60s** | Delay before an error appears as an issue |
| `ExpirationCleanupInterval` | 60s | **5m** | Delay between a row's `ExpireAt` and its deletion |

All seven are ordinary configuration — set any of them back if the old latency matters more to you than the query rate.

**The two that need the most thought:**

- **`PollingInterval` 1s → 10s.** This is the **floor** of the worker's exponential backoff, not a fixed poll rate: the delay grows from this floor toward `MaxPollingInterval` (30s) on consecutive empty polls and **resets to the floor the moment a job is processed**. So this does not slow a busy worker down — it slows the *first* poll after a worker goes quiet. The consequences differ by configuration:
  - **Same-process publishes are unaffected.** A `Kind=Job` row committed in `Enqueued` on the same server fires a local `JobEnqueued` signal that shortcuts the backoff entirely, independent of DB push.
  - **With `UseDatabasePush()`, cross-process publishes are unaffected** — the notification wakes the dispatcher.
  - **Without push, cross-process pickup latency can now be up to 10s instead of 1s.** If you publish from a web app and process on a separate worker process with no push configured, this is the change you will feel. Enable `UseDatabasePush()` or set `PollingInterval` back.
- **`MessageRoutingInterval` 1s → 10s.** Same shape: routing is signal-driven within a process and push-driven across processes, so this is the poll-only backstop. Note that `UseDatabasePush()` bumps this to 30s when it is still at the default — that check previously compared against a hardcoded `1s` and would have **silently stopped applying** once the default moved, leaving push deployments polling 3× more often than intended. The default is now a named constant that both sides read.

**The rest, briefly:**

- **`ScheduledActivationInterval` 5s → 10s.** This interval *is* the worst-case latency between a job's `ScheduleTime` and it becoming eligible for pickup — the task is time-driven and deliberately does not participate in DB-push wake-up, so push cannot shorten it. It has no correctness coupling: the only cost is latency. **A scheduled job may now start up to 10s after its scheduled time instead of 5s**, and the same bound applies to rate-limit `Wait`-mode reschedules and to webhook retry backoff (which was already documented as "delay + activation latency + worker pickup", not a precision scheduler).
- **`HealthCheckInterval` 3s → 5s.** The binding constraint here is `BackgroundServiceLease` renewal — the heartbeat must tick comfortably inside the 30s lease TTL, and 5s still leaves a 6× margin. The visible cost is that **pause propagation is now bounded by 5s rather than 3s**: `PauseServer`/`PauseWorkerGroup` stamps `PausedAt`, and each server stops fetching at its next heartbeat.
- **`BacklogSampleInterval` 15s → 60s.** Backlog depth and oldest-age are point samples, so a backlog spike shorter than the sampling interval can now be missed entirely. Queue-*wait* is unaffected — it is measured per claim on the hot path, not sampled.
- **`ErrorGroupingInterval` 15s → 60s.** An error now takes up to a minute to show up on the Issues page, and occurrence-inbox rows live correspondingly longer before being drained. No occurrences are lost — the drain is exactly-once by construction regardless of cadence.
- **`ExpirationCleanupInterval` 60s → 5m.** Expired rows are deleted up to five minutes late. Retention windows become correspondingly fuzzy at the edge; nothing is retained less than configured.

Four loops were measured at **exactly zero** idle cost and were left alone (`SloEvaluator`, `StatisticRollup`, `CounterAggregator`, `ExpirationCleanup`, `Orchestrator`) — their intervals are long enough, or their guards short-circuit before touching the database.

**Also fixed: `ErrorGroupAggregator` no longer pays for an idle tick.** It ran its cardinality-guard `GROUP BY` over `ErrorGroup` *before* draining the occurrence inbox — so every tick on an idle server paid for a group-count query guarding against an overflow that could not happen (measured at ~10 of 87 commands per 30s, third behind the two oldest loops). It now probes the inbox with a single `AnyAsync` and returns before loading the guard, making an idle tick one cheap `SELECT`. Behaviour when there *is* work is unchanged.

#### Measured result

Idle database commands per second, same harness as before (an `ActivityListener` on Npgsql's activity source, so every command is counted including raw `DbCommand` ones), 3 runs per scenario with every run reproducing identical totals:

| Scenario | May (2026-05-14) | Before (30s window) | After (120s window) |
|---|---:|---:|---:|
| `workers-poll` *(the default configuration)* | 6.4 | 10.1 | **3.6** |
| `workers-push` | 3.1 | 4.8 | **2.4** |
| `dispatcher-poll` | 4.5 | 8.3 | **2.9** |
| **`dispatcher-push`** *(recommended)* | 1.2 | 2.9 | **2.1** |

**The before/after columns are not a clean comparison and should not be quoted as one.** The "before" numbers came from a **30s** window, and the old polling backoff took roughly 31s to first reach its 30s ceiling — so that window was partly measuring the ramp rather than steady-state idle, inflating the "before" figures for the polling scenarios. The "after" numbers use a 120s window. **`dispatcher-push` (−28%) is the fairest row**, having the least polling in it and therefore the least ramp contamination; treat the other three deltas as directional only.

#### Known and not fixed: loop bookkeeping is ~47% of what remains

The per-statement census on `dispatcher-push` (30s) reads: 14× `UPDATE server_task` (one per server-task tick), 8× `INSERT server_log`, 7× advisory lock acquire, 6× heartbeat CTE, 3× scheduled activation, and assorted single-digit probes.

That means **roughly 47% of the remaining idle traffic is the loop machinery reporting on itself** — the per-tick `server_task` row update, plus `ServerLog` rows written by tasks that did no work: `ScheduledJobActivation` ×3, `RecurringJobScheduler` ×2, `StaleJobRecovery` ×1, `MessageRouting` ×1, `ServerCleanup` ×1 per 30s.

This is **deliberately not fixed here.** Skipping the bookkeeping write on a no-op tick would roughly halve idle traffic again, but it changes what the dashboard's server-task history means — a task that ran and found nothing would become indistinguishable from one that did not run at all — so it needs its own change and its own UI decision. Recorded here so it is not re-derived from scratch.

### Fixed: `DefaultQueue` was ignored on publish

`WarpConfiguration.DefaultQueue` is documented as the queue used when a caller names none, and `BatchPublisher` honoured it — but `Publisher` resolved `queue ?? "default"` on both its job and message paths. A deployment that set `DefaultQueue` and pointed its worker group at that queue had batch children routed correctly while ordinary publishes went to `"default"`, where nothing was polling: those jobs sat `Enqueued` and never ran. Both paths now consult `DefaultQueue`. Explicit queue arguments still win, and deployments that never set it are unaffected.

### Fixed: the dashboard showed "Unknown" job states in hosts that configure their own JSON options

The dashboard API is minimal APIs returning POCOs, so it serialized with the host application's `ConfigureHttpJsonOptions` — process-wide options a host sets for its **own** API. A host that registers a `JsonStringEnumConverter` (a common choice) silently reshaped Warp's payloads: `currentState` arrived as `"Failed"` instead of `5`, so the state badge read **Unknown** on every page, the Requeue/Delete buttons vanished from job detail (they test `kind === 1`), and the "Cancelling…" badge could never render. A `PropertyNamingPolicy` change broke it the same way.

The dashboard API and the bundled dashboard ship together as one closed contract, so Warp now pins its own response format — camelCase names, numeric enums — for everything under `{RoutePrefix}/api`, extension routes included. **No host change is needed and none is possible to get wrong:** your own endpoints keep whatever JSON options you configured. Request bodies were never affected (`JsonStringEnumConverter` reads numbers as well as names).

## 3.10.0

*2026-08-03*

Additive minor release — no breaking API changes. Three features: in-box **dropped-record visibility** and **metrics retention tiers** (both no migration — new rows in the existing `Statistic`/`Counter` tables) and **SLO / error budget** (two new tables, `slo_definition` / `slo_evaluation`, via a standard `dotnet ef migrations add`).

### Dropped-record visibility

Warp's lossy recording pipelines (outbound adapters, inbound endpoints, client events) drop records when their bounded channel saturates. Until now that was counted only on an OpenTelemetry meter — invisible unless you'd wired up an OTel backend, which defeats the point of the in-box dashboard. Now a saturated pipeline is visible and alertable **without OTel**:

- A **Dropped (24h)** tile on the dashboard turns red when any pipeline has dropped records recently (windowed, so it clears itself once drops stop). The count is folded into the durable `warpsys:records-dropped` stat via the same retention tiers as every other metric — bounded storage, no per-drop database write on the failure path.
- A throttled **`RecordsDropped`** operational event fires through the notifier seam (Slack/email/PagerDuty) when a pipeline is dropping, at most once per pipeline per 5-minute window, so you're alerted rather than having to go looking.

Per-process by design (each process reports the records it itself dropped), and idle — no database work when nothing has been dropped.

### Metrics retention tiers

Warp's time-series metrics — per-type/handler execution, queue-wait, adapter/endpoint call stats, browser events, error-group trends — used to be kept at a single hourly resolution and then **deleted** after 7 days. This release turns that into a real multi-resolution store: recent data at **5-minute** resolution, rolled up to **hourly** then **daily** as it ages, with old buckets **summed into the coarser tier before deletion** instead of dropped.

- **Fine → hourly → daily rollup.** The write path emits at the fine (5-min) tier — the same number of counter rows, just a finer stamp. A new `StatisticRollup` server task sums 5-min buckets into their hour (after 6h), hourly into their day (after 7d), and prunes daily (after 90d). It sums-then-deletes inside its lock transaction, so a crash can't double-count, and it **replaces** the old delete-only hourly prune.
- **Explicit tiers.** Keys carry an `m5` / `h1` / `d1` marker (`…:hist:{token}:m5:{stamp}`), with a matching `pcth` latency-histogram so windowed percentiles are possible. Lifetime totals and the all-time `pct` histogram are untouched.
- **Bounded storage, coarse long history.** Each dimension keeps a fixed number of buckets instead of accumulating — and old history is *retained* at daily resolution rather than lost. `DailyStatisticsRetention = null` keeps daily forever.
- **One family-agnostic implementation.** The rollup keys purely on the trailing tier suffix, so it downsamples `jobstat`, `qwait`, adapter, endpoint, client-event, and error-group trends alike — and **migrates every pre-existing hourly row** to the new scheme automatically. The dashboard's counters/stats-history graphs read across the tiers unchanged.

```csharp
services.AddWarp<AppDb>(opt =>
{
    opt.UsePostgreSql();
    opt.FineResolutionMinutes = 5;                          // fine bucket width (must be >= 1)
    opt.FineResolutionRetention = TimeSpan.FromHours(6);    // fine → hourly age
    opt.HourlyStatisticsRetention = TimeSpan.FromDays(7);   // hourly → daily age (was a delete age pre-3.10)
    opt.DailyStatisticsRetention = TimeSpan.FromDays(90);   // daily prune; null keeps daily forever
});
```

This is the storage foundation the **SLO / error-budget** work in this release builds on — 5-minute resolution is what fast-burn alerting needs. See **[Metrics retention tiers](./features/metrics-retention.md)**.

> Migration note: the retention tiers are **additive with no migration** — all tiers are new rows in the existing `Statistic`/`Counter` tables, and legacy hourly keys migrate to the tiered scheme automatically on the rollup's normal schedule.

### SLO / error budget

Warp already folds every health signal it needs into durable aggregates — execution, queue-wait, backlog, deadline attainment. This release turns those into **promises**: declare an objective (a target over a rolling window) and Warp continuously computes attainment, the remaining **error budget**, and a multi-window **burn rate**, surfaces them on the dashboard, and alerts on a burn — all off the worker hot path.

- **Five objective kinds** — success-rate and deadline-attainment (windowed error budget), execution/queue-wait latency percentiles (windowed via the new `pcth` histogram), and backlog depth (current gauge). Scoped per job-type / queue, optionally per executor application.
- **Real fast-burn** — the short window is the objective's window ÷ 12 floored to 5 minutes, and it's genuinely populated because it reads the **5-minute fine tier** from the metrics retention tiers. Every objective reports a fast (recent) and a slow (full-window) burn rate.
- **Off the hot path** — a periodic `SloEvaluator` reads the already-folded aggregates and upserts one status row per objective; the only new hot-path write is the deadline-miss counter (§8.7) at finalization.
- **Alerting** — a healthy→breaching edge fires `WarpEventType.SloBreached` through the notifier seam (`BacklogBreached` for depth objectives), once per edge, suppressed while acknowledged. Warp raises the event; the host routes it.
- **Seed + edit** — define objectives in code with `opt.AddSlo(o => o.AddObjective(...))` (insert-if-absent, DB wins) or manage them in the dashboard **SLOs** page; the read/command services are registered by `AddWarp`, so a dashboard-only host serves them.

```csharp
services.AddWarpServer<AppDb>(opt =>
{
    opt.UsePostgreSql();
    opt.AddSlo(o =>
    {
        o.AddObjective(SloKind.SuccessRate, "MyApp.Jobs.SendEmail", target: 0.995);
        o.AddObjective(SloKind.QueueWaitLatency, "default", target: 30_000, percentile: 95);
    });
});
```

See **[SLO / error budget](./features/slo-error-budget.md)**.

> Migration note: the SLO half adds two tables (`slo_definition`, `slo_evaluation`) — a standard `dotnet ef migrations add` / `database update`. Disable with `SloEvaluationInterval = null` or by not calling `AddSlo()`.

## 3.9.0

*2026-07-28*

Additive minor release — no breaking API changes. Two new tables (`error_group`, `error_occurrence`), picked up by a standard `dotnet ef migrations add` / `database update`. Always on unless you disable it.

### Error grouping — Issues

Warp already persists every error signal it produces — failed-job exceptions in `JobLog`, 5xx in `EndpointCallLog`, failed outbound calls in `AdapterCallLog`, browser errors in `ClientEventLog`. This release folds all four into **issues**: one durable row per real problem, not per occurrence, with a count, first/last-seen, a trend, a sample, and an `Unresolved / Resolved / Ignored` lifecycle. Sentry-lite, on the same lossy-fold → durable `Counter` pipeline as everything else — so the trends **survive raw-row cleanup**.

It's an **always-on Core feature** (no addon to enable). Set `ErrorGroupingInterval = null` to turn it off.

```csharp
services.AddWarp<AppDb>(opt =>
{
    opt.UsePostgreSql();
    opt.ErrorGroupingInterval = TimeSpan.FromSeconds(15);   // default; null disables grouping
});
```

- **Zero hot-path cost**: instead of scanning (and indexing) the hot log tables, each source appends one `ErrorOccurrence` inbox row — jobs inside the finalization save they were already doing, endpoint/adapter/client in their existing paths — and a new `ErrorGroupAggregator` server task **drains-and-deletes** the inbox off the hot path, computes the fingerprint, and upserts the group. No fingerprint CPU on the worker, no new index.
- **Fingerprint**: `hash(source + exception-type + locus)`, with the message **normalized out of identity** (digits/GUIDs/hex/quotes → placeholders) so message-varying errors group and the normalized message is a PII-safe title. Fine-grained — stack-bearing sources group on the **top in-app stack frame**, so two bugs in one handler are two issues.
- **Broader than exceptions**: jobs count **every** attempt (retry + terminal), so flaky handlers show up; endpoint **4xx** become `status + route` groups (default-filtered, kept off the reliability SLI); adapters count `Failed` only.
- **Lifecycle**: a new issue gets a UI badge (not an alert); Resolve/Ignore via `IErrorGroupCommandService.SetStatus`; a resolved issue re-opens only on a genuinely new occurrence and fires a `WarpEventType.IssueRegressed` operational event through the notifier seam. Ignored never auto-re-opens.
- **Bounded + durable**: raw groups are trimmed on age and count; the hourly trend folds into `Counter → Statistic` and survives. A `MaxDistinctErrorGroups` cap (2000/source) collapses overflow into `{other}` — important for the public client ingest source.
- **Sink- and app-aware**: `Otel`-only sources write no rows (so no issues from them, jobs excepted); issues are attributed to the **executor** application under a disjoint `errorgroup` counter namespace.
- **Built to diagnose**: the fingerprint **unwraps** reflection/aggregate wrappers, so the title shows the real `TimeoutException`, not the `TargetInvocationException` the mediator throws — and skips JIT reflection stubs so one handler stays one issue. Each group records the **version it was first seen in and the latest still producing it** (plus environment) to tie an issue to a deploy, and keeps a rolling **recent-occurrences timeline** (message + version + a per-occurrence trace link) so one issue becomes a walkable list of concrete failures. Culprits are the short type name, not the assembly-qualified string.

A new always-shown **Issues** dashboard page (`/issues` + `/issues/:fingerprint`) surfaces the grouped list with source badges, trend sparklines, and Resolve/Ignore, and the detail links out to the unified trace view (per occurrence) and to the failed jobs behind a job issue. `GET {prefix}/api/issues`, `GET .../issues/{fingerprint}`, `POST .../issues/{fingerprint}/status` serve the same data in any `AddWarp` process. See **[Error grouping / Issues](./features/error-grouping.md)**.

> Migration note: 3.9.0 is **additive** — two new tables (`error_group`, `error_occurrence`), picked up by a standard `dotnet ef migrations add` / `database update`. Set `ErrorGroupingInterval = null` to disable the feature entirely.

## 3.8.0

*2026-07-26*

Additive minor release — no breaking API changes. One new table (`client_event_log`), picked up by a standard `dotnet ef migrations add` / `database update`. No behavior change unless you opt in.

### Client (frontend) observability

The browser-side complement to Warp's server-side observability (adapters, endpoints, jobs): a public **ingest endpoint** your frontend posts to, so unhandled **errors**, **Core Web Vitals**, explicit **logs**, and custom **events** land in Warp attributed to an application — Sentry-lite, on the same lossy-ingest → flusher → rows + durable `Counter` fold pipeline as everything else.

```csharp
services.AddWarp<AppDb>(opt =>
{
    opt.UsePostgreSql();
    opt.AddClientObservability(o =>
    {
        o.AddIngestKey("shop-web", "pk_live_abc123");   // public write-only DSN key -> trusted app name
        o.AllowedOrigins.Add("https://shop.example.com");
    });
});

app.UseRouting();
app.MapWarpClientObservability();   // POST /warp/ingest  +  GET /warp/ingest/client.js (shipped script)
```

Warp ships the browser script (served at `{ingestPath}/client.js`): include it with a `data-key` and it auto-captures errors + web vitals, keeps a breadcrumb trail, and exposes `window.warp.log(...)` / `window.warp.track(...)`, batching via `fetch(keepalive)` / `sendBeacon`.

- **Public endpoint, guarded**: a public write-only **DSN key** maps to a trusted application name (unknown → 401), a CORS **origin allowlist** (else 403), an **in-memory** per-key rate limit (never touches the DB on the request path), and hard size/batch caps. Recording is lossy — the browser is never blocked.
- **Never inflates the DB**: raw rows are trimmed on **age and count**; error/vital/event **trends** fold into `Counter → Statistic` and **survive raw-row cleanup**, with browser-controlled names collapsed to `{other}` beyond a cardinality cap. Web vitals report **p75** (Google's Core-Web-Vitals percentile).
- **PII-aware** (§1.2): caller IP off by default; property maps redacted + truncated; consent is the host's responsibility.
- **Sink-respecting**: `Database` (default) / `Both` write rows; `Otel` skips the DB, the `warp.client.*` meters carry it.
- **Unified client↔server session timeline**: the shipped script propagates a W3C `traceparent` (per-request trace id) *and* `baggage: session.id=…` (the OTel session id) on same-origin calls. The API stamps the session onto `EndpointCallLog` plus a `session.id` span attribute on the request span. The dashboard's **session timeline** merges a browser session's client events with the server endpoint calls they triggered, in order, with drill-down into the unified trace view. One session, client and server, on one page — and it lights up in any OTel backend too.

A new always-shown-when-enabled **Client** dashboard page surfaces error rate, Core Web Vitals (colored by Google good/needs-improvement/poor), top errors, and a filterable event stream. See **[Client observability](./features/client-observability.md)**.

### Unified trace view

A single screen showing **everything that happened for one trace** — the browser request, the server endpoint it hit, the jobs that endpoint spawned, and the outbound adapter calls those jobs made — built entirely from rows Warp **already** persists. The insight: a `Job`, an `EndpointCallLog`, an `AdapterCallLog`, and a client `Request` event are each already a span (they all carry a trace id, a timestamp, and a duration). So the trace view **unions those existing rows on their shared trace id** — no new span table, no collector, nothing added to the worker hot path.

The `/trace/{traceId}` page now renders a time-ordered **waterfall** (client → server → jobs → outbound, on one shared axis, with source badges, error highlighting, and per-span drill-down) **above** the existing job-DAG graph. It's reachable from the session timeline and from any job / endpoint / adapter detail. Save the whole picture locally for a near-Jaeger experience on your own database; switch to an external collector once your data outgrows it (Warp's OTel spans are always emitting). Served by `GET {prefix}/api/traces/{traceId}`.

> Migration note: 3.8.0 adds `client_event_log` plus one nullable column (`EndpointCallLog.Session`) — additive, picked up by a standard `dotnet ef migrations add` / `database update`.

## 3.7.0

*2026-07-26*

Additive minor release — no breaking API changes, no schema change. Warp now tracks **queue-wait latency** and **backlog depth** — the two health signals a job system needs beyond per-job execution time.

### Queue metrics — queue-wait & backlog

Warp already tracked how long jobs *run*; it now tracks how long they *wait*. **Queue-wait latency** is measured at the worker claim site (`claim − ScheduleTime`) as a single Counter write batched into the "Processing" `JobLog` save — the hot path gains no query and no extra round-trip. **Backlog depth + oldest-age** per queue are sampled off the hot path by a new `BacklogSampler` server task (one grouped query, served by the existing `(Kind, CurrentState, Queue, ScheduleTime)` index — no new index). Both are **always on**, no addon opt-in.

New always-on meters `warp.job.queue.wait` (histogram), `warp.job.queue.depth` and `warp.job.queue.oldest_age_seconds` (observable gauges), tagged `queue` + `application` (when set). Queue-wait folds a Counter→Statistic duration-sum + latency histogram, so **avg / p95 / p99 survive raw-row cleanup**. Respects `JobMetricsSink` (`Otel` skips the Counter writes; the meter still carries the data). Sliced by executor application under a disjoint counter-key namespace when `ApplicationName` is set.

A new always-shown **Queues** dashboard page surfaces per-queue backlog depth, oldest-age, and queue-wait percentiles; `GET {prefix}/api/queues/metrics` serves the same data in any `AddWarp` process.

```csharp
services.AddWarp<AppDb>(opt =>
{
    opt.UsePostgreSql();
    opt.BacklogSampleInterval = TimeSpan.FromSeconds(15);   // default; the only knob
});
```

See **[Queue metrics](./features/queue-metrics.md)**.

## 3.6.0

*2026-07-26*

Additive minor release — no breaking API changes. A new operational-event notifier seam, plus three fixes (one a 3.5.0 regression). No schema change.

### Operational notifications — `IWarpNotifier`

Warp hands operational events it already detects — a webhook delivery exhausting, a saga force-completed, an application instance or worker server going down — to a host-implemented `IWarpNotifier`, **post-commit** and as a **redaction-safe snapshot** (identity/metadata only, never a payload body). The host decides what to do (Teams, Slack, email, page, log); Warp ships **no** channel integrations — it's a pure seam, the mirror of `IWebhookDeliveryExhaustedHandler`. Alerting (Warp telling *you* something is wrong) is distinct from webhooks (your app telling *external subscribers* about domain events).

```csharp
services.AddWarp<AppDb>(opt =>
{
    opt.UsePostgreSql();
    opt.AddNotifier<TeamsNotifier>();   // several coexist; each receives every event; none registered ⇒ inert
});
```

Events are **not persisted** (no notification outbox) — delivery to your sink is best-effort (dropped on a crash in the commit→dispatch window, or if the notifier is down); only `WebhookDeliveryExhausted` is re-emitted on the executor's crash-recovery. A new default-no-op `IServerTask.OnCommittedAsync(ct)` hook lets server tasks dispatch strictly post-commit. See **[Operational notifications](./features/operational-notifications.md)**.

### Fixed

- **`UsePostgreSql()` now prefers a DI-registered `NpgsqlDataSource`.** When the DbContext carries only a connection string but an `NpgsqlDataSource` is registered in DI (Aspire `AddNpgsqlDataSource` / `AddAzureNpgsqlDataSource`, AWS RDS IAM, Cloud SQL, client-cert setups), Warp's lock / semaphore / notification / server-context connections now inherit it instead of silently opening from a raw connection string that drops those auth + SSL settings.
- **Webhook executor no longer breaks `dotnet ef` / ASP.NET Core startup in Development (3.5.0 regression).** `AddWarp` wires the always-on webhook executor, which resolves `IHttpClientFactory`; Core now calls `AddHttpClient` so a plain `AddWarp` process (no `AddAdapters`) passes `ValidateOnBuild` instead of failing to construct the handler.
- **`IWarpNotificationTransport.ListenerReady` is now a default interface member.** It was added as a *required* member in an earlier release (source-breaking for custom transports); it now defaults to `Task.CompletedTask`, so an external transport implementation compiles without it. The built-in Postgres / SQL Server transports keep their real readiness signal.

## 3.5.0

*2026-07-25*

Additive minor release — no breaking API changes, no schema change. Everything Warp records per call (adapter calls, inbound endpoint requests) and per job (execution metrics) can now be routed to your **database** (default), to **OpenTelemetry**, or to **both** — so a high-throughput deployment can take the diagnostics firehose off its database.

### Observability sinks — `RecordingSink`

`RecordingSink { Database = 1, Otel = 2, Both = 3 }` (`Warp.Core.Observability`), default `Database` ⇒ byte-for-byte current behavior.

- **`opt.AddAdapters(o => o.Sink = …)`** and **`opt.AddEndpointObservability(o => o.Sink = …)`** — `Database` writes call-log rows + `Counter`→`Statistic` aggregates (unchanged); `Otel` writes **neither** and instead enriches the span Warp already emits with the captured detail as span attributes (`warp.adapter.*` on the outbound `Client` span, `warp.endpoint.*` on the ambient inbound request span); `Both` does both.
- **`WarpConfiguration.JobMetricsSink`** — the equivalent switch for per-job-type/handler execution metrics: `Otel` skips their `jobstat` `Counter` writes on the finalization path (the perf win), since the meters carry the same data.
- **Meters added / extended** (always-on, null-listener, low-cardinality tags): `warp.endpoint.calls` / `warp.endpoint.duration`, `warp.job.execution.total` / `warp.job.execution.duration`, and an `application` tag on `warp.adapter.*`.

Detail rides the span, **not** a parallel log stream: span attributes are set only when the span is sampled in (`Activity.IsAllDataRequested`), so one consistent trace-sampling decision governs the whole call, and captured payloads travel on the trace exporter only — never the `ILogger` provider chain (§1.2). The always-on meters are never sampled, so counts / error-rate / latency stay exact regardless. See **[Observability sinks](./features/observability-sinks.md)**.

## 3.4.0

*2026-07-24*

Additive minor release — no breaking API changes, no schema change. Saga ergonomics + an outbox diagnostic, from a saga-feature trial.

- **`SagaTestHarness<TContext>`** (`Warp.Core.Sagas.Testing`) — exercise saga correlation / create / converge / complete / dead-letter / timeout **without a worker**, in the fast test tier (SQLite in-memory). `DispatchAsync` → `SagaDispatchOutcome`; `GetSagaAsync` / `CountAsync` for assertions.
- **`InProcessLockProvider` + `opt.UseInProcessLock()`** — a single-process `IWarpLockProvider` that satisfies `AddSagas()` without a DB provider (tests + single-process / mediator-only hosts; not for multi-server).
- **`WarpConfiguration.WarnOnUnsavedStagedJobs`** (default on) — Publisher / BatchPublisher warn when a scope stages jobs via `IPublisher` but ends without `SaveChangesAsync` (the silent outbox footgun). Skips worker handler scopes; count-only; never throws.

## 3.3.0

*2026-07-24*

Additive minor release. Multi-application observability for **shared-database** deployments — opt-in via `WarpConfiguration.ApplicationName` (null ⇒ unchanged behavior). Distinguish and filter by which application created a job, made an adapter call, owns an endpoint, or sent a webhook, and see every process (server or not) in one **Applications** view — without changing execution or routing.

:::warning[Schema change — generate a migration]
This release adds two tables (`application_instance`, `application_instance_log`) and seven nullable columns. It is **100% additive** — no drops or renames — picked up by the standard `dotnet ef migrations add / database update`. Legacy rows read as "(unassigned)"; rolling-deploy safe (old processes ignore the new columns/tables).
:::

- **Application registry:** `ApplicationInstance` (non-server processes, via a lightweight `AddWarp` heartbeat host) + `Application` / `Version` / `Environment` on `Server`. Unified dashboard `InstanceView` (servers ∪ non-server instances) — the renamed **Applications** page.
- **Provenance:** nullable `Application` on `Job` (the publishing app, preserved on requeue), `AdapterCallLog`, `EndpointCallLog`, `WebhookDelivery`; a global `application` filter on Jobs / Adapters / Endpoints.
- **Per-app metrics:** adapter + endpoint metrics under disjoint `adapter-app` / `endpoint-app` counter namespaces, and per-job-**type** + per-**handler** execution metrics attributed to the **executor** app — all fold to `Statistic` and survive raw-row cleanup.
- **DB-push listener moved to `Warp.Core`** (via the `IDispatcherWake` seam) so non-server dashboard / publisher processes receive cross-process events and drive realtime push.
- `warp.application` OTel span attribute; `IApplicationQueryService` + `/api/applications*`. See **[Applications](./features/applications.md)**.

## 3.2.0

*2026-07-22*

Additive minor release — no breaking API changes. Three new observability surfaces turn Warp into a one-stop shop for HTTP traffic in both directions, plus durable outbound webhook delivery. Ships two new packages (`Moberg.Warp.Adapters.Http`, `Moberg.Warp.Adapters.Refit`); inbound endpoint observability lands inside the existing `Moberg.Warp.Http`, and durable webhook delivery is built into `Moberg.Warp.Core` (always on, no opt-in). Adds new dashboard sections.

:::warning[Schema change — generate a migration]
This release adds new tables (`AdapterDefinition`, `AdapterCallLog`, `WebhookDelivery`, `EndpointCallLog`). They are added to the model **unconditionally** (so the migration story doesn't depend on which hosts opt into which feature) and sit empty until a feature is enabled. Run `dotnet ef migrations add` against your `DbContext` and apply it when upgrading from 3.1.x.
:::

### Outbound adapters — observe the calls you make to other services

`Warp.Adapters` makes every call your app *makes to* an external dependency (a vendor API, a SOAP service, a payment gateway) first-class: named, timed, telemetered, and captured on failure. The protocol-agnostic core (`Warp.Core.Adapters`) exposes a call-scope API usable for any transport; `Warp.Adapters.Http` auto-scopes `IHttpClientFactory` clients via a `DelegatingHandler`, and `Warp.Adapters.Refit` derives operation names from Refit interfaces.

**Telemetry is unconditional** (null-listener, zero cost without a listener) — every completed call emits a `Client` Activity plus `warp.adapter.*` meters. **Only DB recording is gated by `opt.AddAdapters()`**, which wires the bounded, lossy call-log channel + flusher. The differentiator is a **cluster-shared rate limiter** (DB-backed token leasing on `RateLimitBucket`) that per-process Polly cannot provide — same adapter name across the fleet shares one limit, first-writer-wins on the persisted policy.

```csharp
services.AddWarp<AppDb>(opt =>
{
    opt.AddAdapters();
    opt.AddAdapter("acme-payments", a =>
    {
        a.Recording.CaptureResponseBodies = CaptureMode.OnFailure;
        a.UseSharedRateLimit(perSeconds: 1, limit: 10);
    });
});
```

Observe-first is the recommended rollout: register with no resilience/rate-limit policy (the passive observing handler alone is zero behavioural change), read the data, then add policy per adapter once it justifies the split. Dashboard at **/warp/adapters**.

### Durable webhooks — delivery as a Warp feature

Durable outbound webhook delivery is now **built into Core** (`Warp.Core.Webhooks`) and **always on** — no package, no opt-in. `AddWarp` wires the dispatcher/executor/signer and every `AddWarpServer` worker drains the `warp:webhooks` queue, so a delivery staged by any process is executed by any server (the old "server without the webhooks package silently doesn't drain" footgun is gone). The host owns subscriptions, fan-out, and payload building; Warp owns everything after `IWebhookDispatcher.SendAsync` — delivery lifecycle, retries, signing, redelivery, exhaustion, and the dashboard. **The delivery, not the job, is the state machine**: the executor always completes; webhook failures never surface as failed jobs or pollute the Jobs UI. Each attempt is recorded as an `AdapterCallLog` row through the `warp-webhooks` adapter when `AddAdapters()` is enabled (the per-attempt timeline); the delivery state, retries, and exhaustion work regardless. `opt.AddWebhooks(...)` remains only for optional config — a custom `IWebhookSigner` or an exhausted-delivery callback.

```csharp
opt.AddWebhooks(w => w.UseCustomSigner<MySigner>());
// ...later, inside your transaction:
var deliveryId = await dispatcher.SendAsync(new WebhookSend
{
    Url = endpoint.Url,
    EventType = "order.created",
    Payload = json,
    Signing = WebhookSigning.StandardWebhooks,
    Secret = endpoint.Secret,
    RetrySchedule = null, // built-in [1m, 10m, 1h, 6h]; [] = single attempt
});
```

Retries ride `ScheduledJobActivation` (no timers/scans) — a backoff, not a precision scheduler. Signing supports `StandardWebhooks` (HMAC-SHA256) or a custom `IWebhookSigner`; declaring custom signing without a signer throws at `AddWebhooks` time. Secrets are self-contained on the row but redacted on every read surface. A settled delivery can be redelivered via `IWebhookCommandService.Redeliver`. Requires a worker somewhere to drain the `warp:webhooks` queue. Dashboard at **/warp/webhooks**.

### Inbound endpoint observability — the mirror of adapters

`Warp.Http` gains `opt.AddEndpointObservability(...)` + `app.UseWarpHttpObservability()`: adapters observe calls the app *makes to* other services; this observes requests *made to* your **Warp HTTP endpoints** (handlers exposed via `MapWarpHttp`). Identity is HTTP method + route **template** (`GET /orders/{id}`) — already bounded, no path-cardinality heuristic. It captures caller IP / user-agent / authenticated user (PII, redactable), duration, status, and request/response bodies + headers on failure or always. The middleware no-ops for anything that isn't a Warp endpoint.

```csharp
opt.AddEndpointObservability(o =>
{
    o.CaptureResponseBodies = CaptureMode.OnFailure;
    o.GroupSelector = ctx => ctx.Request.Headers["X-Client"].FirstOrDefault();
});
// after UseRouting():
app.UseWarpHttpObservability();
```

4xx is counted as success (client error, keeps the server-health error rate meaningful); `Failed` is reserved for 5xx or an unhandled exception. Dashboard at **/warp/endpoints**.

### Log retention is now age *and* count

Adapter call logs, webhook deliveries, and endpoint call logs are each cleaned on **both** a time cap and a row-count cap, whichever trims first. New `int?` count caps on `WarpConfiguration` (`AdapterCallLogRetentionCount`, `WebhookDeliveryRetentionCount`, `EndpointCallLogRetentionCount`, all null = off) sit beside the existing `*Retention` `TimeSpan`s; adapters also take a per-adapter `WarpAdapterOptions.CallLogRetentionCount` override. Webhook count-trim excludes `Pending` (live work).

### Aggregate metrics survive log deletion

Counts, error rate, **and average latency** now come from `Counter`→`Statistic` aggregates (a per-dimension duration-sum counter backs the average), so they persist after the raw call-log rows are swept. Only last-failure timestamps and recent-call lists read raw rows and degrade gracefully to empty/null once logs are deleted.

### Performance hardening

- **Counter aggregation** drains in bounded id-ordered batches with a single `Statistic` batch-load per batch, instead of materialising the entire `Counter` table and doing a per-key lookup — bounds memory and round-trips under a hot-adapter write backlog.
- **Body capture** reads only a bounded prefix rather than materialising a whole response/request body into a string just to truncate it.
- **Detail pages** scope their stat load to the single adapter/route instead of loading every adapter's rows.
- **Capture truncation** cuts on a UTF-8 character boundary (no `U+FFFD` from a split multibyte char).
- Indexed `WebhookDelivery.CreatedAt` for the count-based cleanup sweep.

### Token-bucket rate limiting

`RateLimitStyle` gains a third shape, `TokenBucket`, alongside `Fixed` and `Sliding`. Where the other two enforce a **ceiling** (reject/defer once the count is hit in a window), token-bucket enforces a **steady rate**: tokens refill continuously at `count / perSeconds` per second up to a burst capacity of `count`, and each start consumes one. A fresh key starts full; when empty, a `Wait`-mode start is rescheduled to the moment the next token refills, so a backlog trickles out at the refill rate instead of releasing a full window at once. Use it against a downstream that wants smooth traffic rather than a hard cap. Reschedules ride `ScheduledJobActivation` like the other styles (DB push does not accelerate `Wait`). See [Rate Limiting](/docs/features/rate-limit).

### Dashboard quality-of-life

- **Cancel a batch from the dashboard** — a batch detail page can cancel the whole batch in one action. Cancellation is transitive: every non-terminal descendant (children *and* pending continuations reached through already-finished children) is gracefully cancelled; terminal jobs are left untouched.
- **Job detail leads with the type, not the GUID** — the detail page headline is now the job type (a clickable link to that type's list), with the id demoted to a subline. The job list and detail surface addon-metadata chips (`[Mutex]`, `[Retry]`, `[Timeout]`, …) so you can see a job's applied policies at a glance.
- **Jobs-by-type list** — click a job type anywhere it appears to get a filtered list of every job of that type, with an optional state filter.
- **Large trace fan-outs collapse** — a message/batch that spawns hundreds of children no longer renders an unusable trace graph; child slots are capped with a "+N more" affordance.
- **Host-configurable branding** — `UseWarpUI` accepts an instance name, logo URL, and a portal back-link (label + URL) so a shared dashboard can identify which environment it is and link back to your own portal. See [Dashboard Overview](/docs/dashboard/overview).

### Bug fixes

- **Addon attributes on handler classes are rejected at startup** — `[Timeout]`, `[Mutex]`, `[Semaphore]`, and `[RateLimit]` belong on the request/job type, not the handler implementation (the pipeline reads them off the request). Misplacing one used to silently no-op; `AddWarp` now throws a clear startup error pointing at the offending handler. Self-handling jobs (where the request *is* the handler) are exempt.
- **Retry no longer shadows the `[Retry]` attribute** — `RetryPublishBehavior` stamped the global default retry policy into metadata even when the job type carried its own `[Retry]` attribute, masking the per-type policy. It now stamps the type's attribute when present and falls back to the default otherwise.
- **Child jobs no longer inherit parent metadata** — spawned children started with a copy of the parent's metadata (addon keys, retry policy), causing unintended policy bleed. Children start clean.
- **npm supply chain** — cleared all 37 npm Dependabot alerts across `src/ui` and `website` via transitive lockfile bumps.

## 3.1.0

*2026-06-29*

Additive minor release — no breaking changes, no schema changes, drop-in from 3.0.x. Headlined by native binary I/O in `Warp.Http`: file uploads and file/stream responses now flow through ordinary `[WarpHttp*]` handlers instead of forcing you to hand-write a Minimal API endpoint. Also folds in the `dotnet ef` design-time fix for the 3.0 server context.

### Binary HTTP — file uploads and file/stream responses

`Warp.Http` endpoints used to be JSON-only: requests bound from route/query/header/JSON-body, and every response was JSON-serialized. Binary payloads — uploading a file, streaming a download, returning a bodyless `404` — didn't fit the envelope, so you had to drop to a hand-written `MapPost`/`MapGet`. Both directions are now first-class on a `[WarpHttp*]` handler.

**Responses — return `IResult`.** A handler whose response type is `Microsoft.AspNetCore.Http.IResult` owns the full HTTP response; the JSON writer detects it and skips serialization. Use the built-in `Results.Stream` / `Results.File` / `Results.Bytes` / `Results.NotFound` / `Results.Ok`:

```csharp
public sealed record GetAvatar([FromRoute] long Id) : IRequest<IResult>;

[WarpHttpGet("/api/users/{id}/avatar")]
public sealed class GetAvatarHandler(IBlobStore blobs) : IRequestHandler<GetAvatar, IResult>
{
    public async Task<IResult> HandleAsync(GetAvatar request, CancellationToken ct)
    {
        var blob = await blobs.GetAsync(request.Id, ct);

        return blob is null ? Results.NotFound() : Results.Stream(blob.Content, blob.ContentType);
    }
}
```

**Requests — bind from a multipart form.** Request members typed `IFormFile`, `IFormFileCollection`, or `IFormCollection` (or carrying `[FromForm]`) bind from `multipart/form-data` alongside any `[FromRoute]`/`[FromQuery]` members. The generated endpoint advertises `multipart/form-data` and disables antiforgery, matching a hand-written `MapPost` with an `IFormFile` parameter:

```csharp
public sealed record UploadDoc([FromRoute] long FolderId, IFormFile File, [FromForm] string Title)
    : IRequest<IResult>;

[WarpHttpPost("/api/folders/{folderId}/docs")]
public sealed class UploadDocHandler : IRequestHandler<UploadDoc, IResult> { /* … */ }
```

A request cannot bind both a multipart form and a JSON `[FromBody]` parameter — Minimal API reads the body once, so the combination is now a compile-time error, **WHTTP006**.

### `dotnet ef` no longer sees the Warp server context

The internal **Warp server context** introduced in 3.0 is now hidden from EF Core's design-time tooling. Because `AddWarpServer` registers `WarpServerContext<TContext>` in DI, `dotnet ef` discovered it alongside your own `DbContext` and failed every command with *"More than one DbContext was found"* unless you passed `--context YourDbContext`. The server context is a runtime-only implementation detail you can never migrate, so the tooling should never have offered it as a target. `AddWarpServer` now strips the design-time discovery hook (the non-generic `DbContextOptions` forwarder EF enumerates), so `dotnet ef` resolves cleanly to your context with no `--context` flag. Runtime resolution of the server context is unchanged.

## 3.0.0

*2026-06-26*

Isolates Warp's autonomous server-internal database work onto a dedicated, internal **Warp server context** so it stops polluting your application's command logs. No consumer API changes — you still call `AddWarp` / `AddWarpServer` exactly as before — but the internal blast radius (the worker, every server task, and the background-service host now resolve a separate context) makes this a major.

### Quiet server logging

All of Warp's server-internal database work — the **job worker** (fetch/execute/complete), `Heartbeat`, `Orchestrator`, `MessageRouter`, `ScheduledJobActivation`, `RecurringJobScheduler`, `StaleJobRecovery`, `CounterAggregator`, the cleanups, and the background-service host — now runs on an internal server context whose EF Core command logging is demoted to `Debug`. At a default `Information` level, **that SQL no longer appears in your logs, and your own `DbContext`'s command logging is unaffected.** Zero configuration; opt back in with `opt.EnableServerCommandLogging = true`.

The server context is a runtime-only mirror of the Warp model: it maps to the same physical tables as your `DbContext` (column/table names pulled from your model, so naming conventions are honoured) and is excluded from migrations — your context remains the schema owner. It exists only under `AddWarpServer`, with its connection supplied by the provider (`UsePostgreSql` / `UseSqlServer`).

The only DB work left on your `DbContext` is the **outbox** (the publisher staging job rows in your transaction) and your **handler's own code** — exactly what you'd want logged. See [EF Core Integration → Server-internal logging](./operations/ef-core-integration.md#server-internal-logging--the-warp-server-context).

### Cross-assembly handler discovery (source generator)

The mediator source generator now registers a handler whose message/request **contract lives in a referenced assembly** — the shared-contract layout where contracts sit in one project (e.g. `Contracts.dll`) and handlers in another (a separate worker or API). Discovery used to be driven only by message/request types *declared in the compilation being built*, so a handler such as `FooHandler : IMessageHandler<FooMessage>` whose `FooMessage` came from a referenced assembly was never DI-registered or routed, and the worker failed the job with `No handlers registered for message type FooMessage`. It only worked when the message and its handler lived in the same assembly.

Discovery is now **handler-driven**: each assembly registers the handlers it declares, keyed by the message/request type read off the handler interface — regardless of where that type is declared. Only locally-declared handlers are registered (each assembly emits its own registration), so co-located handlers still register exactly once and a referenced assembly's handlers are not re-registered by a consumer. Applies symmetrically to `IJobHandler`, `IMessageHandler`, `IRequestHandler`, and `IStreamRequestHandler`.

Generated mediator member names (wrapper fields, dispatch methods) are now derived from the fully-qualified type name, so two request/job types that share a simple name across different namespaces or assemblies no longer produce colliding members.

## 2.1.0

*2026-06-25*

Additive minor release — no breaking changes, no schema changes, drop-in from 2.0.x. Smooths over several EF-integration and testability pain points: an explicit way to contribute Warp's model, a fail-fast check when it's missing, an in-memory publisher for tests, and an HTTP binding fix for bodyless commands. Also rolls up the dependency/security fixes that were staged after 2.0.1.

### `ApplyWarpModel` — explicit, design-time-friendly model registration

`AddWarp` still wires Warp's EF model onto your `DbContext` automatically, but that wiring lives on `DbContextOptions` — so a separate migrator or design-time host that builds the context differently can end up with a model that doesn't match your runtime, producing empty or drifting migrations. You can now declare Warp's model in your context's own `OnModelCreating`:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ApplyWarpModel(schema: "warp"); // null = database default schema
}
```

When the model is declared this way, every host — your API, your workers, a standalone migrator, `dotnet ef` — sees an identical model with no `DbContextOptions` divergence. `ApplyWarpModel` is idempotent, so it composes safely with the implicit `AddWarp` wiring (whichever runs first wins; the other is a no-op). This is now the recommended pattern for dedicated migration / Aspire-style hosts. See [EF Core Integration](./operations/ef-core-integration.md).

### Fail-fast when the Warp model is missing

Publishing against a context that never received Warp's model used to fail deep inside EF Core with the cryptic `Cannot create a DbSet for 'Job'`. Warp now validates the model **at host startup** (a hosted service that runs before any worker, server task, or request) and throws a clear, actionable error naming both fixes — call `AddWarp<TContext>` or `ApplyWarpModel`. A matching guard on the `Publisher` / `BatchPublisher` constructors backstops non-hosted (raw `ServiceProvider`) usage.

### `InMemoryPublisher` — test publish-side code without a database

Handlers and application code that call `IPublisher` (or `IBatchPublisher`) are now unit-testable without standing up the Warp store. `InMemoryPublisher` (in `Warp.Core.Testing`) records every publish in memory:

```csharp
using Warp.Core.Testing;

var publisher = new InMemoryPublisher();
services.AddSingleton<IPublisher>(publisher);

// … exercise the handler …

var published = publisher.Published.ShouldHaveSingleItem();
published.Payload.ShouldBeOfType<SendEmailJob>();
```

It implements both `IPublisher` and `IBatchPublisher`; recorded calls land in `Published` and `Batches`, and `SaveChangesCount` tracks `SaveChangesAsync`. No `Job` DbSet, no migrations, no container required.

### Bodyless `POST` / `PUT` / `PATCH` commands now bind (`Moberg.Warp.Http`)

A handler whose request type has no body members — an empty record or a command bound entirely from route/query/header values (e.g. `POST /api/auth/logout`) — was classified as whole-body and bound the request as a required `[FromBody]`, so a request with no body returned **400** before the handler ran. Zero-member requests now bind via `[AsParameters]` (the same shape empty `GET` requests already use) and a bodyless request succeeds.

### Dependency & security maintenance

Rolls up the dependency bumps merged after 2.0.1, clearing all open Dependabot alerts across the bundled dashboard (`Moberg.Warp.UI`) and the repo's build/docs tooling (notably `ws`, `form-data`, `react-router`, `hono`, `vite`, `launch-editor`, `shell-quote`, `joi`).

## 2.0.1

*2026-06-12*

Security maintenance release. No API changes, no schema changes — drop-in upgrade from 2.0.0. Clears all open Dependabot alerts across the bundled dashboard and the docs-site tooling.

### Dashboard dependency fixes (`Moberg.Warp.UI`)

The dashboard bundle shipped in `Moberg.Warp.UI` is rebuilt against patched front-end dependencies:

- **react-router 7.13.2 → 7.17.0** — clears four advisories: an unauthenticated RCE via vendored turbo-stream deserialization (`GHSA-49rj-9fvp-4h2h`, high), two denial-of-service vectors (unbounded `__manifest` path expansion `GHSA-8x6r-g9mw-2r78` and reflected single-fetch input `GHSA-rxv8-25v2-qmq8`, both high), and a protocol-relative open redirect (`GHSA-2j2x-hqr9-3h42`, medium).
- **hono → 4.12.25** (transitive) — clears four medium advisories: JWT middleware accepting any auth scheme, IPv6 deny-rule bypass, `app.mount()` prefix-stripping on percent-encoded paths, and `Set-Cookie` injection via unsanitized cookie attributes.

### Build tooling (docs site only — not shipped)

Repo-only dependency bumps in the Docusaurus docs site, with no effect on any published package:

- **shell-quote → 1.8.4** — `quote()` not escaping newlines in object `.op` values (`GHSA-w7jw-789q-3m8p`, critical).
- **joi → 18.2.1** (forced via `overrides`) — uncaught `RangeError` on deeply nested input through recursive `link()` schemas (`GHSA-q7cg-457f-vx79`, medium).

## 2.0.0

*2026-06-09*

First major after 1.0. One breaking, mechanical rename — the executing-host entry point and its config/builder types — plus a new service-only deployment mode. The upgrade is a find-and-replace; see the migration steps below.

### `AddWarpServer` — one entry point for the worker and background services

A process registers a **server**; the job worker is one component of it. The executing-host entry point is now `AddWarpServer<TContext>(opt => ...)`, which runs the worker by default. Call `opt.DisableWorker()` for a service-only server that runs `WarpBackgroundService` instances (and the supporting heartbeat/cleanup tasks) but processes no jobs.

```csharp
// Full server (worker runs)
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.AddBackgroundService<EmailPump>();
});

// Service-only server (no job worker)
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.DisableWorker();
    opt.AddBackgroundService<EmailPump>();
});
```

### Breaking changes & migration

The old worker-centric names are **removed** (not deprecated) in 2.0 — rename them:

| 1.x | 2.0 |
|---|---|
| `services.AddWarpWorker<T>(...)` | `services.AddWarpServer<T>(...)` |
| `WarpWorkerConfiguration` | `WarpServerConfiguration` |
| `WarpWorkerBuilder<T>` | `WarpServerBuilder<T>` |
| `IOptions<WarpWorkerConfiguration>` | `IOptions<WarpServerConfiguration>` |

- The `opt => ...` lambda is otherwise unchanged — config fields (`opt.WorkerCount`, `opt.Queues`, addon methods, `opt.UsePostgreSql()`, …) keep their names and behavior. `AddWarpServer()` with no `DisableWorker()` call behaves exactly like the old `AddWarpWorker()`.
- These are hard renames: references to the old names are **compile errors** in 2.0, so the compiler points you at every site to change. There is no silent runtime change.

### Service-only servers

`opt.DisableWorker()` runs a server with background services and the supporting infrastructure (registration, heartbeat, lease renewal, cleanup) but no job worker — no worker hosts, no job-orchestration server tasks, no `Worker`/`WorkerGroup` rows. A provider (`UsePostgreSql`/`UseSqlServer`) is still required.

To run a server with no job processing, call `opt.DisableWorker()` — **don't** set `opt.WorkerCount = 0` and leave the worker enabled. `AddWarpServer` **throws at registration** for that contradiction (worker enabled but zero total workers), since it would otherwise produce a server that runs job orchestration but never executes any jobs.

## 1.0.1

*2026-06-03*

Bug-fix release. No API changes, no schema changes — drop-in upgrade from 1.0.0.

### Fix: ServerCleanup foreign-key crash when reaping a stale server that runs background services

`ServerCleanup` removes servers whose heartbeat has lapsed — deleting their `BackgroundServiceInstance` and `BackgroundServiceLease` child rows and then the server row in one transaction. It locked the server rows with a mode (`FOR NO KEY UPDATE` on Postgres, `UPDLOCK` on SQL Server) that is *compatible* with the lock a child `INSERT` takes on its parent for the foreign-key check. So a server that had only just lapsed — a GC pause or a slow loop — but was still running its `BackgroundServiceHost` could insert a fresh `BackgroundServiceInstance` row for itself between cleanup's child-delete and its server-delete. That orphaned the foreign key and aborted cleanup with `23503` (Postgres) / `547` (SQL Server); the task then failed on every tick and stale servers were never reaped.

The cleanup lock is now exclusive (`FOR UPDATE` on Postgres, `XLOCK` on SQL Server), which conflicts with the FK-check lock: a concurrent instance insert for a server under cleanup now blocks until cleanup commits, then fails cleanly because the server is gone (a still-alive server simply re-registers on its next loop). Regression tests on both providers assert that the cleanup lock blocks the concurrent insert.

## 1.0.0

*2026-06-03*

The first stable release. Warp has been running the same unified job/message/request model across the 0.x line for months; 1.0.0 draws the line and commits to it.

### Stability commitment

From 1.0.0 onward, Warp follows [semantic versioning](https://semver.org/) as a contract, not just a number scheme:

- **Public API is stable.** The surfaces you build against — `IPublisher`, `IMediator`, `IJob` / `IMessage` / `IRequest<T>` / `IStreamRequest<T>` and their handlers, the `AddWarp` / `AddWarpWorker` builders, the addon methods (`AddRetry`, `AddConcurrency`, `AddTimeout`, `AddRateLimit`, `AddSagas`, `UseDatabasePush`, `AddDashboardPush`), and the `Warp.Http` attributes — will not break within 1.x. Additive changes only.
- **Database schema is stable.** The `warp` schema (jobs, logs, servers, counters, statistics, recurring jobs, addon tables, background-service tables) will not see breaking migrations within 1.x.
- **Breaking changes are reserved for 2.0.** Anything that would force a code or schema change waits for the next major.

Upgrading from 0.17.2 is **drop-in**: no schema migration, no required code changes for typical applications. Two things to be aware of:

- **`Warp.Core` no longer pulls in the ASP.NET Core shared framework** (see below). Worker- or publisher-only projects that used `Microsoft.AspNetCore.*` types *transitively through Warp.Core* must now add `<FrameworkReference Include="Microsoft.AspNetCore.App" />` themselves. Projects that reference `Warp.Dashboard` / `Warp.Http`, or that are ASP.NET apps already, are unaffected.
- **A new `WHTTP005` build warning** (see below) may surface on existing `Warp.Http` GET/DELETE handlers. Builds with `TreatWarningsAsErrors` will need the one-line nullable fix it points to.

### HTTP: all handler-class attributes forwarded to endpoint metadata (#220)

`MapWarpHttp` previously forwarded only `[Authorize]` / `[AllowAnonymous]` from a handler class to its generated endpoint; every other attribute was silently dropped. Now **every** attribute on the handler class is forwarded as ASP.NET endpoint metadata (via `EndpointBuilder.WithMetadata`), excluding only Warp's own `[WarpHttp*]` routing markers. So `[EnableRateLimiting("policy")]`, `[Tags]`, `[OutputCache]`, `[ProducesResponseType]`, and any custom metadata attribute now compose with their middleware exactly as on a hand-written Minimal API endpoint.

### `Warp.Core`: dropped the ASP.NET Core framework reference (#221)

`Warp.Core` replaced its `<FrameworkReference Include="Microsoft.AspNetCore.App" />` with granular `Microsoft.Extensions.*` package references (DI, logging, options, configuration). Core, the worker, and the providers no longer drag the entire ASP.NET Core shared framework into hosts that don't need it — only `Warp.Dashboard` and `Warp.Http` depend on ASP.NET now. See the upgrade note above for the rare case this affects.

### `Warp.Http`: the `[AsParameters]` required-query-param trap is now a build warning (#222)

On a non-body verb (GET / DELETE), `Warp.Http` binds the request via ASP.NET's `[AsParameters]`, which makes any non-nullable value-typed property a **required** query parameter and ignores its C# default. A bare request then returns 400 instead of falling back to the default — a silent, easy-to-ship bug. The source generator now emits **`WHTTP005`** for exactly this shape (non-nullable value-typed query param carrying a C# default), so it's caught at build time. Make the property nullable and apply the default in the handler. The binding docs now cover this and the mixed route + `[FromBody]` PATCH pattern, and the diagnostics table is complete (`WHTTP001`–`WHTTP005`).

### Developer experience (#222)

- **Accurate README & XML docs.** Removed stale `AddHandlers(...)` / `AddPipelineBehaviors(...)` calls from the README — handlers and pipeline behaviors are auto-registered by the source generator. Added a package-id ↔ namespace cheat-sheet (`Moberg.Warp.*` packages, `Warp.*` namespaces) and version-pinning guidance. Added XML-doc summaries to the core public surface (`IPublisher`, `IMediator`, `AddWarp`, the `Warp.Http` verb attributes) so IntelliSense shows signatures.
- **Smaller dashboard bundle.** The dashboard is now route-code-split: the initial JS payload dropped from ~510 KB to ~296 KB gzip, and the trace-graph and chart stacks load only on the routes that use them. Consolidated on a single date library.
- **Build resilience.** The embedded dashboard SPA is now collected after the build-time `npm run build`, so dependency bumps no longer break the build with a stale-resource error.

## 0.17.2

*2026-06-02*

Bug-fix release. No API changes, no schema changes — just deterministic ordering on dashboard queries.

### Fix: stable ordering for servers, server tasks, and other dashboard lists

Several dashboard query paths fetched collections without a fully-specified `ORDER BY`, so the database was free to return rows in any order. Because the UI renders rows in API order and refetches every ~10s, lists visibly reshuffled between refreshes.

- **Server tasks** (`GetServerTaskSummaries`) had no ordering at all — now ordered by task name.
- **Servers** (`GetServers`) were ordered only by `StartedTime`; servers in a cluster can share a start instant, leaving the tie unresolved. An `Id` tiebreaker now keeps the order stable. Worker groups are derived from the already-deterministic worker query (`WorkerGroupId`, then worker `Id`), so they were unaffected.
- **Failed-job type counts** (`GetFailedJobTypeCounts`) were ordered by count only; equal counts now break ties by type name.
- **Recurring jobs** (`GetRecurringJobs`) were ordered by `NextExecution` only; equal schedules now break ties by name.

## 0.17.1

*2026-05-26*

UI polish on top of 0.17.0. No API changes, no schema changes — just dashboard ergonomics.

### Fix: history-panel error rows render red end-to-end

The job-detail history panel previously colored only `EventType = "Failed"` rows red. Rows like a `Deleted` event with an attached `TimeoutException` (e.g., `TimeoutMode = Delete` capturing the timeout reason) showed a neutral card with just the inner stack-trace `<pre>` block painted red — visually confused.

The color rule now keys off `event.exception`: any history row carrying an exception payload paints the whole card red (border, background, header text). Rows without an exception fall back to the event-type-based color map. `Failed` events without an exception (a pipeline behavior that short-circuits via `Outcome.State = Failed` with no exception attached) still render red as a fallback.

### Fix: dashboard content centered on wide displays

`MainLayout`'s main content area previously had no max-width constraint — on 1920px+ displays the cards floated against the left edge with empty whitespace on the right. The `<Outlet/>` is now wrapped in `max-w-screen-2xl mx-auto` (1536px, matching the convention most modern admin dashboards converge on). Section sidebars (Jobs / Batches / Messages) stay outside the wrapper so they continue to hug the viewport edge.

### Feature: collapse/expand toggle on Payload and Metadata blocks

Job-detail Payload and Metadata blocks have a clamped height (`max-h-40`, ~160px) with overflow-scroll for big JSON documents. Useful for keeping the page navigable, but reading a multi-line metadata dict required scrolling inside a 160-pixel window.

Both blocks now have a small "Expand" toggle next to the heading that removes the clamp and switches the `<pre>` to `whitespace-pre-wrap` so the full content reads inline. "Collapse" puts it back. Default state is unchanged from 0.17.0 (clamped).

### Internal

- Marketing screenshot pipeline bumped from 1280×800 to 1920×1080 viewport with full-page capture on every entry — the recurring page's Actions column, list-page right-side controls, and job/batch detail pages were being horizontally / vertically cropped. New `22-message-detail.png` entry was missing from the suite.
- Demo `/addons` adapter reports the addon-conditional nav items (Concurrency, Rate Limits, Sagas) as off so the top nav stays compact in marketing screenshots. The dedicated pages still render via direct URL — only the nav links are suppressed.

---

## 0.17.0

*2026-05-25*

External adopter feedback drove most of this release. Addon entities are now part of the base schema (no more mirroring opt-ins across hosts), `AddWarp` fails fast on misconfigured DbContext registration, and the source generator's multi-project ergonomics are fixed. The worker's "Requeued" log row is split into discrete `Failed` + `Scheduled`/`Enqueued` rows; job list pages sort by finished time on terminal states; metadata persists enums as strings instead of integers; the dashboard's history panel reduces color noise; and destructive UI actions now go through a confirmation dialog.

### Feature: addon entities always in the schema

`opt.AddConcurrency()` / `AddCircuitBreaker()` / `AddRateLimit()` / `AddSagas()` previously contributed their EF entities (`ConcurrencyLimit`, `CircuitBreakerState`, `RateLimitBucket`, `RateLimitOverride`, `SagaState`, `SagaJobLink`) only when the host called the opt-in. In a multi-host deployment (API + Workers + BackOffice + Migrations all built from the same monorepo), every host had to declare the same addon set or the migrations job would skip tables a downstream host needed at runtime — manifesting as `relation "warp.concurrency_limit" does not exist` on the first attribute-decorated handler invocation.

`WarpModelCustomizer` now registers all six addon entities unconditionally. The opt-in methods still gate runtime behavior (pipeline behaviors, admin services, dashboard endpoints) — the schema is just always there. One migration covers every deployment shape, and operators don't need to remember which addons each host declares.

Trade-off: six tables exist in deployments that don't use the addons. Each is an empty B-tree with no inserts and one indexed `Name` / `GroupKey` column; the overhead is cosmetic. If you actively need to avoid the tables (very strict multi-tenant schema discipline), file an issue.

### Feature: `opt.ExcludeHandlersFromAssembly(...)` for multi-host solutions

The Warp source generator scans handlers transitively across project references and auto-registers everything it finds. In a single-host solution that's convenient; in a multi-host one (API + Workers built from a shared `Domain` project that transitively pulls each other's handlers) it causes scope-validation explosions — the API host can't satisfy worker-only DI dependencies on handlers it doesn't intend to invoke.

```csharp
builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.ExcludeHandlersFromAssembly(typeof(WorkerOnlyMarker).Assembly);
});
```

The exclusion is per-host (configured on the `AddWarp` / `AddWarpWorker` lambda) and runs after `WarpGeneratedHandlerRegistry.ApplyAll` to scrub `IRequestHandler<,>` / `IJobHandler<>` / `IMessageHandler<>` / `IStreamRequestHandler<,>` registrations whose implementation type lives in the excluded assembly. Pipeline behaviors and other DI registrations are unaffected.

### Feature: `AddWarp` fails fast on misconfigured DbContext registration

Adopters using `AddDbContextFactory<T>` (Blazor render-scoped contexts, design-time tooling) without also calling `AddDbContext<T>` previously saw silent failures — empty migrations from `dotnet ef migrations add` and runtime `Unable to resolve service for type 'AppDbContext'` errors after their handlers had already partially executed.

`AddWarp<TContext>` now checks the service collection for a Scoped `TContext` registration and throws at startup with an actionable message:

```text
AddWarp<AppDbContext>() requires AppDbContext to be registered via
services.AddDbContext<AppDbContext>(...). If you're using
AddDbContextFactory<AppDbContext>(...) (e.g. for Blazor / design-time
tooling), also call AddDbContext<AppDbContext>(...) so Warp's scoped
services can resolve the context.
```

### Feature: split `"Requeued"` worker log into `Failed` + `Scheduled`/`Enqueued`

The worker auto-retry path previously wrote one `JobLog` row with `EventType = "Requeued"` that combined the exception detail and the next-attempt timestamp. Operators on the dashboard couldn't visually separate the failure from the requeue, and the row had to render in a hybrid yellow color that didn't communicate "this attempt failed."

The worker now emits two log rows on retry-after-error:

- **`Failed`** with the exception, error message, and per-attempt duration. Renders red.
- **`Scheduled`** (or **`Enqueued`** for immediate retry) with `Message = "Retry scheduled for <ISO timestamp>"`. Renders neutral.

Single-row emission is preserved for the non-retry paths (terminal Completed/Failed/Deleted, or addon-driven requeues like Mutex Wait / Rate-Limit Wait — those still emit one row with `EventType` matching the literal state). `JobCommandService.RequeueJob` (admin "Requeue" button) and `StaleJobRecovery` (crash recovery) continue to emit `"Requeued"` — those are user-driven actions, not retry-after-failure.

### Feature: finished-time sort on terminal-state job lists

Job list pages for terminal states (Completed, Failed, Deleted, including failed-by-type) now sort by the latest `JobLog` terminal-event timestamp descending, falling back to `CreateTime` when no terminal log exists. The Completed page shows the most recently finished jobs at the top, which is what operators expect from "newest first."

Non-terminal pages (Enqueued, Processing, Scheduled, Awaiting) sort by `CreateTime` directly — there is no terminal log row to find, so the subquery would be wasted work.

A composite index on `job_log (job_id, event_type, timestamp)` is added to support the correlated subquery; the previously-existing single-column `job_log (job_id)` index is removed (the composite is a superset).

### Feature: metadata enums persisted as strings

`JobParameters().WithMutex("k", ConcurrencyMode.Skip)` previously wrote the integer enum value (`1`) into `Job.Metadata`. The dashboard rendered the raw JSON, so operators saw `"ConcurrencyMode": 1` and had to mentally map the integer back to the enum name.

`MetadataSerializer` now adds `JsonStringEnumConverter` to its options. New rows write `"ConcurrencyMode": "Skip"`; `MetadataConvert.To<TEnum>` was extended with a `string → enum` branch using `Enum.TryParse(ignoreCase: true)`. Applies to all enum metadata properties — `ConcurrencyMode`, `RateLimitMode`, `RateLimitStyle`, `TimeoutMode`, `TimeoutScope`, `CancellationMode`.

### Feature: UI confirmation dialogs on destructive actions

Delete, Requeue, Trigger, and Disable buttons across the dashboard now open a confirmation dialog before firing the mutation. Coverage:

- **Job list page**: single Delete + single Requeue + bulk Delete + bulk Requeue + by-type Delete-all + by-type Requeue-all.
- **Job detail page**: Delete, Requeue, Cancel (running job).
- **Recurring jobs list**: Trigger, Remove.
- **Recurring jobs detail**: Trigger, Delete, Disable. Enable stays immediate (harmless to re-enable).

A new `<ConfirmDialog>` component wraps `@base-ui/react`'s `AlertDialog`. The dialog states the action, the resource (job ID, count, name), and uses the destructive variant for irreversible actions (delete, disable).

### Feature: dashboard history panel — color noise reduction

The job detail page's history panel previously colored every event type (Created blue, Processing purple, Completed green, Failed red, Requeued yellow, Deleted grey). With the `Failed` + `Scheduled` split adding more rows per retry, the timeline became visually noisy.

Only two event types are now colored:

- **`Failed`** — red border + background + text.
- **`Completed`** — green border + background + text.

Everything else (`Processing`, `Created`, `Scheduled`, `Enqueued`, `Requeued`, `Deleted`) renders neutral. The exception detail still gets its dedicated red `<pre>` block on Failed rows. The policy is documented in source so future event types fall through to neutral by default.

### Feature: `Activated` → `Enqueued` rename in `ScheduledJobActivation`

The log row written when `ScheduledJobActivation` transitions a job from `Scheduled` to `Enqueued` was previously `EventType = "Activated"`. Operators reading the dashboard had to mentally translate "Activated" → "is now Enqueued."

The row is now `EventType = "Enqueued"` with message `"Enqueued from Scheduled — was scheduled at <ISO timestamp>"`. Lines up with the literal state and reduces the event-type vocabulary by one.

### Fix: source generator `WarpMediatorServiceExtensions` is now `internal`

`Warp.SourceGenerator` emits a `WarpMediatorServiceExtensions` class in every consuming project. Previously this class was `public`, which caused `CS0436` "duplicate type" warnings across project references in multi-project solutions — under `TreatWarningsAsErrors`, the build failed.

The emitted class is now `internal`. Each assembly's copy is callable from within that assembly (the `[ModuleInitializer]` wiring path is unchanged), but referenced projects don't see it. CS0436 is gone for this type.

### Fix: `JobOutcome` short-circuit documentation

`JobOutcome` has `init`-only properties; pipeline behaviors that want to short-circuit (skip retry, mark deleted) have to construct a new instance rather than mutating an existing one. The previous XML doc didn't make this clear and external adopters hit `CS8852`. The doc now includes a worked example showing the canonical pattern.

### Documentation

Three new pages under `operations/`:

- **EF Core integration** — `AddDbContext` vs `AddDbContextFactory`, design-time tooling, addon entity always-on contract, naming conventions.
- **Multi-project source generation** — CS0436 fix explained, `ExcludeHandlersFromAssembly` usage, `IJob`-as-HTTP-body rejection, instance-class requirement.
- **Migrating from Wolverine** — translation table (`InvokeAsync` → `Send`, cascade return values → explicit Publish + SaveChanges, static handlers → instance, etc.), with the auth-policy diagnostic checklist.

`llms-full.txt` updated to match — stale `services.AddWarpRetry` / `AddJobHandlers` references removed, install snippet includes the provider NuGet, addon opt-ins documented on the builder lambda parameter.

### Breaking changes

- **`"Requeued"` worker log → `Failed` + `Scheduled`/`Enqueued` split.** Code that queries `JobLog` for `EventType = "Requeued"` to count retries no longer matches the worker's emissions. Switch to counting `Scheduled` + `Enqueued` rows where `Level = "Information"` and `Message.StartsWith("Retry scheduled for")`. `JobCommandService.RequeueJob` and `StaleJobRecovery` continue to emit `"Requeued"` — those are admin / crash-recovery actions, not retry-on-failure.
- **`"Activated"` → `"Enqueued"`.** Same shape applies for any code keyed off the literal `"Activated"` event type.
- **`Job.Metadata` JSON shape: enum values are now strings.** Code that reads metadata directly via SQL (`metadata->>'ConcurrencyMode'::int` in Postgres) breaks. Reading via the EF model + `IConcurrencyMetadata` / `IRateLimitMetadata` accessors continues to work — `MetadataConvert.To<TEnum>` handles both formats.
- **`WarpMediatorServiceExtensions` is `internal`.** Code that explicitly called `Warp.Core.Handlers.Generated.WarpMediatorServiceExtensions.AddWarpMediator(services)` from a different assembly stops compiling. The cross-assembly registration path goes through `[ModuleInitializer]` + `WarpGeneratedHandlerRegistry.ApplyAll` — no direct call is needed. Intra-assembly calls (in your test fixtures) continue to work.
- **`AddWarp<T>` throws when TContext isn't registered as Scoped.** Hosts that previously got away with `AddDbContextFactory<T>` (without also calling `AddDbContext<T>`) now fail at startup with a clear error. Add `AddDbContext<T>` to the registration chain.
- **Removed: `WarpConfiguration.EntityConfigurators` is no longer used by in-tree addons.** The list itself remains as a public extension point for third-party / provider-package addons.

### Migration

Run `dotnet ef migrations add UpgradeWarp_0_17_0` and apply. The migration is mostly additive:

- `CREATE TABLE` for any addon entity your host wasn't previously opting into.
- `CREATE INDEX warp.ix_job_log_job_id_event_type_timestamp` on `job_log (job_id, event_type, timestamp)`.
- `DROP INDEX warp.ix_job_log_job_id` (the single-column index is now redundant).

On large `job_log` tables the composite index build can take a while — schedule the migration accordingly.

---

## 0.16.0

*2026-05-25*

`WarpBackgroundService` is now a base part of Warp instead of an opt-in addon, plus automatic cleanup of orphaned service definitions. Message routing is rewritten around an atomic batch-claim + single-transaction commit, and bare workers now wake on local in-process enqueues without needing `UseDatabasePush()`. Activation and routing pickup are now per-row audited in `JobLog`, the dashboard surfaces toast notifications and an error boundary, and a long-standing saga serialization hang on SQL Server is fixed.

### Feature: bare workers wake on local in-process enqueues

`WarpWorker` (non-dispatcher mode) used to sit on its exponential-backoff sleep — up to `MaxPollingInterval` (30s default, 5 min with push enabled) — between empty polls, missing in-process enqueues from `Publisher.Publish`, `MessageRouter` routing, `ScheduledJobActivation`, and handler outboxes on the same server.

Each `WarpWorker` now subscribes to a new `ServerTaskSignal.JobEnqueued` channel on `ServerTaskSignals<TContext>`. Anywhere a `Kind=Job` row commits in `Enqueued`, the local signal fires; the worker bypasses its backoff and re-polls immediately. The behaviour is independent of `UseDatabasePush()` — push remains the cross-process / cross-server wake mechanism, but same-process wakes no longer round-trip through the DB. When push is enabled, the listener fires the same signal on incoming notifications, so multi-server deployments converge on the same wake-up path.

No configuration changes are required to opt in. Tuning `MaxPollingInterval` to the long end (the default 30s, or 5min with push) is now safe — that ceiling is only ever reached when there is genuinely no work, and signal wake-up shortcuts it the moment new work appears.

### Feature: `MessageRouter` batch-claim + atomic transaction

`MessageRouter` previously locked one message row at a time and called `SaveChangesAsync` once per message inside the for-loop. With `ServerTaskBatchSize = 100` and ~10ms commit latency, the steady-state ceiling was around 100 messages/s per routing server.

The router now does:

1. One atomic `ClaimEnqueuedMessagesAsync(N)` round-trip — `UPDATE ... RETURNING` (PG) / CTE + `UPDATE ... OUTPUT INSERTED.*` (SQL Server) — flips up to `N` rows from `Enqueued → Processing` and streams them back as tracked entities.
2. Handler discovery + child-job creation in-memory across all claimed messages.
3. One `SaveChangesAsync` + commit at the end of the iteration.

All three steps run inside one explicit transaction opened in `MessageRouter.ExecuteAsync`, so a process crash anywhere mid-batch rolls everything back: messages stay `Enqueued` and the next router tick re-routes them. The new `IWarpSqlQueries<TContext>.ClaimEnqueuedMessagesAsync` replaces `LockNextEnqueuedMessageAsync` — provider implementations are required to update.

`WarpWorkerConfiguration.ServerTaskBatchSize` default is raised from `100 → 1000` to take advantage of the per-batch commit. The trade-off is multi-server fairness: a router server now holds the routing advisory lock ~10× longer per iteration (still bounded — a few hundred milliseconds in practice). Tune down if you run many routing servers against the same DB and observe one server monopolising work.

### Feature: per-row `Activated` and `Routed` `JobLog` entries

`ScheduledJobActivation` previously flipped `Scheduled → Enqueued` in one bulk `UPDATE` with no per-row audit — operators reading the dashboard saw "Requeued at X" then "Processing at Y" with a one-second gap and nothing between them. `MessageRouter` had the same shape: children got a `Created` log entry on routing, but the parent `Message` row got nothing, so per-row routing latency was invisible.

Both paths now write one `JobLog` per affected row, committed atomically with the state flip:

- **`Activated`** — written by `ScheduledJobActivation` for every job that transitions `Scheduled → Enqueued`. Message records the previous `ScheduleTime`.
- **`Routed`** — written by `MessageRouter` for every successfully-routed message, recording the handler count (`"Routed to N handler(s)"`). Failure paths (unknown message type, no registered handlers) intentionally skip this log; those paths still write their existing `Failed` entry.

`IWarpSqlQueries<TContext>.ActivateScheduledJobsAsync` now returns `(Id, Queue, ScheduleTime)` instead of just `Queue` so the caller can materialize one `Activated` log per row — both shipped providers are updated, custom provider implementations need to project the two additional columns.

### Breaking: `ServerTaskSignal` enum values renumbered

`ServerTaskSignal` previously used implicit values (`JobFinalized = 0, MessageEnqueued = 1`). Project guideline §8.11 ("Enums always start at 1") plus the new `JobEnqueued` member made this the right moment to fix that pre-existing violation:

```csharp
// 0.15.x (implicit)
JobFinalized = 0
MessageEnqueued = 1

// 0.16.0 (explicit)
JobFinalized = 1
MessageEnqueued = 2
JobEnqueued = 3   // new
```

In-process the values are routing tokens only — not persisted to the DB and not exposed over the wire — so the rename is transparent for the vast majority of consumers. The exception is callers that **serialize** `ServerTaskSignal` values as integers (config files, custom event payloads, JSON dumps): those need to be re-saved under the new mapping. Code that uses the named members (`ServerTaskSignal.JobFinalized`, `.MessageEnqueued`) is unaffected.

### Breaking: public constructor surface for Core publishers

`Publisher<TContext>`, `BatchPublisher<TContext>`, `JobCommandService<TContext>`, `RecurringJobService<TContext>`, and `SagaStore<TContext>` (plus worker-side `MessageRouter<TContext>`, `ScheduledJobActivation<TContext>`, `WarpWorker<TContext>`) gain a required `ServerTaskSignals<TContext>` constructor parameter. Users who let DI resolve these via `IPublisher` / `IBatchPublisher` / `IJobCommandService` / etc. see no change — the registration is updated and the new dependency is available from `AddWarp`. Code that hand-rolls these types via `new` (subclassing, direct test instantiation) needs to pass `serviceProvider.GetRequiredService<ServerTaskSignals<TContext>>()` (or `new ServerTaskSignals<TContext>()` for a no-op in tests).

`Publisher` / `BatchPublisher`'s previously-optional `IWarpNotificationTransport? notificationTransport = null` parameter is also now required (no implicit `NullNotificationTransport` fallback) — pass `serviceProvider.GetRequiredService<IWarpNotificationTransport>()` or an explicit instance.

### Breaking: `AddBackgroundService<TContext, T>()` → `AddBackgroundService<T>()`

The two-type-parameter form was needed when the registration baked `TContext` into a generic query service. The query service has moved to `AddWarp<TContext>` (where `TContext` is already known from the receiver), so the user-facing call drops one type parameter:

```csharp
// 0.15.x
opt.AddBackgroundService<AppDbContext, KafkaDrainService>();

// 0.16.0
opt.AddBackgroundService<KafkaDrainService>();
```

No backwards-compat overload is shipped — the old form is a compile error. A one-line replace per call site is all that's needed.

### Schema: four BG-service tables now ship with every install

`BackgroundServiceDefinition`, `BackgroundServiceInstance`, `BackgroundServiceLease`, `BackgroundServiceLog` are now added unconditionally by `AddWarp<TContext>()` via `WarpModelCustomizer` — previously they were added conditionally by `AddBackgroundService<T>()`. Existing deployments that previously called `AddBackgroundService<T>()` see no schema change. Deployments that **didn't** previously call it will get those four tables on the next `dotnet ef migrations add`. The tables stay empty until a `WarpBackgroundService` is registered — no runtime cost, just a one-time migration.

If you bypass `WarpModelCustomizer` (e.g., a unit-test `DbContext` that calls `modelBuilder.AddOutboxStateEntity(schema)` directly in `OnModelCreating`), the four entities are now included in `AddOutboxStateEntity` and no additional calls are needed — you can delete any explicit `AddBackgroundServiceDefinitionEntity`/`...InstanceEntity`/`...LeaseEntity`/`...LogEntity` calls in your override.

### Feature: orphaned `Definition` rows are cleaned up automatically

Renamed or removed services left a permanent row in `BackgroundServiceDefinition` (the dashboard's "Services" list would keep showing the old name forever). `ExpirationCleanup` now sweeps orphan Definitions on its existing 60-second cadence — a row is deleted when no live `BackgroundServiceInstance` references its name **and** the row's `LastSeenAt` is older than `WarpConfiguration.BackgroundServiceDefinitionOrphanGrace` (default 2 minutes). The grace window covers the rolling-deploy gap between server A's exit and server B's startup; tune it up if your deploys take longer.

### Dashboard: `Services` nav is always shown

The `Services` flag was removed from `GET /api/addons`; the dashboard nav entry is always present. The list page is simply empty when no `WarpBackgroundService` is registered — same shape as the Jobs / Recurring / Servers tabs.

### Worker heartbeat: BG-service CTEs run unconditionally

The provider-package heartbeat SQL (`HeartbeatAsync`) previously branched on whether the addon was registered. Both branches collapsed to the BG-service-aware variant — two extra `UPDATE` statements piggyback on every heartbeat round-trip. For deployments with no registered service the UPDATEs target empty tables and are no-ops; no measurable perf change. The `else` branch (lighter SQL) is removed along with the `HasBackgroundServiceTables` flag.

### Fixed: saga serialization could hang for 20s on SQL Server under contention

`SagaHandlerProxy` and `SagaCommandService` used `IWarpSemaphoreProvider` with `maxCount = 1` — semantically a mutex, but routed through Medallion's `SqlDistributedSemaphore` row-based protocol. Under SQL Server's lock-based MVCC, that protocol's `TryAcquireAsync(TimeSpan.Zero)` did not reliably fast-fail when another transaction held the semaphore-state row: subsequent contenders blocked on the configuration row lock for the full operation budget instead of returning `null` immediately.

Both call sites now use `IWarpLockProvider`, which wraps Medallion's `SqlDistributedLock` (`sp_getapplock` on SQL Server, `pg_try_advisory_lock` on Postgres). Native distributed locks with timeout zero reliably fast-fail without taking row locks, so busy-saga contenders now requeue with a jittered `Busy` outcome (§8.17) in single-digit milliseconds rather than wedging for ~20s. Both sites had to switch together because they share the same lock name (`warp:saga:{type}:{key}`); `AddSagas` registration now validates that `IWarpLockProvider` is present instead of `IWarpSemaphoreProvider`. Both provider packages already register both primitives, so no provider-side change is required.

### Dashboard: toast notifications, error boundary, and per-domain hooks

The dashboard's mutation surfaces — job requeue/delete, bulk job operations, recurring-job actions, server pause/resume, concurrency/rate-limit upserts — previously either failed silently or showed ad-hoc inline UI on failure. Every mutation now flows through a centralized hook layer that emits a `sonner` toast on success and on error, so an operator who clicks "Requeue" on the dashboard reliably sees what happened.

A hand-rolled `<ErrorBoundary>` (no extra dependency) now wraps the app — a crashed page no longer takes the whole dashboard with it.

Internally, the ten list pages (Jobs, Messages, Batches, Recurring, Servers, Sagas, Counters, Concurrency Limits, Rate Limits, Background Services) are migrated to `@tanstack/react-query` with a single `QueryClient`, per-domain `useX` hooks, and a single `useRealtimeInvalidation` bridge that routes SignalR hub events into cache invalidation — replacing the per-page `useState + useEffect + axios + useRefreshKey + useRealtimeRefetch` pattern. Tabular pages share a new `<DataTable>` built on `@tanstack/react-table` for consistent pagination, empty/loading/error states, and column metadata. Detail pages are intentionally left on the legacy pattern for a follow-up; `useRefreshKey` and `useRealtimeRefetch` remain in place to support them. No design changes.

Bundle size grows from ~470 kB gzip to ~487 kB gzip (~17 kB for `react-query` + `react-table` + `sonner`). Build remains analyzer-clean.

### Demo mode: clock is now pinned for deterministic screenshots

`npm run dev -- --mode demo` now pins `Date.now()` to `2026-05-25 11:00 UTC` before the demo module loads, and `formatRelativeTime` uses `Date.now()` as the "now" baseline. The result is that "X ago" labels in demo mode are stable across runs, and `npm run screenshots` is now deterministic enough to use as a visual-regression check — untouched pages diff at 0 px, migrated pages at \<0.2% pure subpixel noise. The screenshot baselines under `website/static/img/screenshots/` are regenerated against the pinned clock and the new dashboard pages.

## 0.15.3

*2026-05-22*

One performance fix to the bulk job operations behind the dashboard's "Delete" and "Requeue" buttons. No public API changes; no behavior changes on the single-row paths.

### Fixed: bulk delete/requeue scaled linearly with per-row DB round-trips

`IJobCommandService.BulkDeleteJobs` and `BulkRequeueJobs` — and the per-type variants `DeleteFailedJobsByType` / `RequeueFailedJobsByType` that loop over them — were implemented as a `foreach` over the input ID array calling the single-row `DeleteJob` / `RequeueJob` once per item. Each iteration opened its own transaction, took a row lock via `LockJobByIdWaitAsync`, ran a separate `UPDATE`, two `INSERT`s (`JobLog`, `Counter`), and a `COMMIT` — roughly 6 round-trips per row. A 20,000-row dashboard "Delete all" landed ~120k serial round-trips at the DB and took minutes on cloud Postgres / SQL Server.

Both methods are now chunked (500 IDs/chunk, sized to stay under SQL Server's 2,100-parameter limit) and use a single conditional `ExecuteUpdateAsync` per source-state group inside one transaction per chunk. `JobLog` inserts are batched via the change tracker; `Counter` rows are aggregated to one row per state-group instead of one row per affected job. For `BulkRequeueJobs`, parents are locked once per unique parent and `JobCount` is bumped by the total affected children, replacing N×`LockJobByIdWaitAsync` calls when many children share a `Batch` / `Message` parent.

For the 20k-row scenario the round-trip count drops from ~120k to a few hundred — minutes become seconds.

### Concurrency semantics

The conditional UPDATE uses `WHERE CurrentState = sourceState` (the source state from the chunk's snapshot) to make the bulk path a tie-breaker against concurrent single-row Delete/Requeue calls on the same job:

- Whichever writer commits first wins the row's transition.
- The loser's UPDATE re-evaluates the predicate against the post-commit state, finds the row excluded, and reports it as `Skipped` in the `BulkResultModel`.
- The loser writes **no** `JobLog`, **no** `Counter` increment, **no** half-update — exactly one of `Delete` or `Requeue` ever lands per row.

`BulkRequeueJobs` Phase 1 (children) runs before Phase 2 (parent lock), matching the child-then-parent lock order used by single `RequeueJob` to prevent cross-caller deadlock with a single-row requeue racing for the same parent. Both methods sort their target IDs and `BulkRequeueJobs` sorts parents by PK before iteration, so two concurrent `BulkRequeueJobs` callers cannot acquire parent locks in opposing orders — the only remaining deadlock cycle in this code path is eliminated by construction rather than relying on DB-level detection.

### Notification fanout

`BulkRequeueJobs` previously fired one `JobEnqueued` notification per requeued job — for a 20k-row requeue that meant 20k publishes through the notification transport. The method now fires one `JobEnqueued` per **distinct queue** touched, after all chunks commit. Workers are queue-scoped (§2.9), so per-queue wake-up is sufficient. Bulk requeue across one default queue now produces exactly one notification instead of 20,000.

### Behavior preserved

- Per-chunk atomicity: each chunk is one transaction; mid-chunk failures roll back fully.
- `Processing` jobs still receive `CancellationMode = Graceful` rather than being deleted directly — workers detect via `RunJobMonitor`, same contract as single-row `DeleteJob`.
- Already-`Deleted` rows count as `Succeeded` (no-op), phantom IDs count as `Skipped`, `Succeeded + Skipped == jobIds.Length`.
- Duplicate IDs in the input array are deduped at the entry point and credited as no-op `Succeeded`, matching the 1-by-1 behavior where the second call sees `state == Deleted` / `Enqueued` and returns silently.

No action required on upgrade.

## 0.15.2

*2026-05-18*

Two bug fixes — one correctness fix in `ExpirationCleanup`, one supervisor behavior change that stops silently dropping `BackgroundService` state writes. No public API changes.

### Fixed: `ExpirationCleanup` foreign-key violation when batch splits a parent from its children

`ExpirationCleanup.RunCleanupAsync` and `RunCountBasedCleanupAsync` selected expired jobs whose children were all expired and then `ExecuteDeleteAsync`-ed the batch in one statement. When `Take(ExpirationBatchSize)` (default 100) cut off mid-tree — parent included, some expired children outside the batch — the DELETE intermittently violated the self-FK `fk_job_job_parent_job_id`:

```
23503: update or delete on table "job" violates foreign key constraint
       "fk_job_job_parent_job_id" on table "job"
```

The fix tightens both predicates to delete only **leaves** (`!x.ChildJobs.Any()`). An expired job with any child rows still pointing at it stays in place; on the next cleanup tick its (already-expired) children are gone and the parent itself becomes a leaf and is deleted. Trees of expired jobs drain one level per tick — a 3-level chain takes 3 ticks of `ExpirationCleanupInterval` (default 5 minutes) to fully clear, but never violates the FK.

Behavior preserved:
- Failed jobs still never auto-expire (`ExpireAt = null`, §8.2). An expired ancestor of a `Failed` descendant remains uncleanable until an operator requeues/deletes the failed leaf — same as before.
- Sibling successes still expire and clean up independently of failed siblings — also the same as before. Trace context for failure investigations should come from your OTel export, not the operational DB.

No action required on upgrade.

### Changed: supervisor no longer silently swallows DB write failures

`BackgroundServiceSupervisor` previously caught and logged any DB exception from its own state writes (`SetStatus`, `RecordFault`, `ResetRestartCount`) and continued as if the write had succeeded. Under DB contention (pool exhaustion, command-timeout under load) this meant the dashboard timeline could quietly stop matching reality — the service would still run, but the row's `Status` and the lifecycle log would diverge from the actual supervisor state. Observers never fired for the dropped transition, so anyone watching `IBackgroundServiceStatusObserver` would just see gaps.

The supervisor now lets those exceptions propagate to a single outer iteration-level `try/catch` that treats the failure exactly like a faulted service: emits `LogSupervisorFault` (a new `Lifecycle / Error` log entry distinct from `LogFaulted`, which is reserved for user-code faults), increments `warp.background_services.faulted` (tagged with `exception_type`), waits out the next entry in the backoff sequence on real wall-clock time, and re-runs the iteration. `RestartCount` is **not** incremented for supervisor-side faults — that counter remains reserved for user-code faults.

The trade-off this codifies: service execution is now gated on the supervisor's ability to persist its status. A `BackgroundService` whose own `ExecuteAsync` doesn't touch the DB at all will be briefly paused (1s+ backoff) during a Warp-DB blip rather than running with a stale dashboard reading. This was judged the better default — silent staleness on a thrashing service is worse to diagnose than a delayed-but-visible fault.

Operator-facing changes:
- Lifecycle log now has a new entry type `Supervisor faulted: <ExceptionType>: <message>` (Lifecycle / Error) — distinct from `Service faulted: …` which is still emitted for user-code throws.
- `warp.background_services.faulted` counter is now incremented for supervisor-side faults too. If you alert on this counter, expect a small bump under DB contention; the `exception_type` tag will distinguish infrastructure faults (`NpgsqlException`, `SqlException`) from user faults.
- For deployments using `WarpBackgroundService` with no scoped DB dependencies, expect occasional brief restart-backoff cycles during DB pressure rather than silent execution.

No public API changes.

## 0.15.1

*2026-05-18*

One packaging fix to `Moberg.Warp.Core`. No public API changes.

### Fixed: source generator missing from the NuGet package

The mediator/job dispatch source generator (`Warp.SourceGenerator`) was wired up as a project-level analyzer in `Warp.Core.csproj` but never packed into `Moberg.Warp.Core.nupkg`. In-tree consumers (Warp's own tests, demos, benchmarks) reference Core via `<ProjectReference>` so the analyzer flowed through normally — masking the gap. Downstream NuGet consumers got the runtime DLL but no generator, so `[ModuleInitializer]`-driven `WarpGeneratedHandlerRegistry` registrations never ran. `AddWarpWorker` then registered nothing and the first `IMediator.Send(...)` threw `"No handler registered for {RequestType}"`.

The bug has been present since handler auto-registration shipped in 0.10.0 (2026-04-27). It surfaced for consumers with more than a trivial number of handlers, where the manual `services.AddScoped<IRequestHandler<,>, ...>()` workaround stopped scaling.

The fix is one block in `Warp.Core.csproj` mirroring what `Warp.Http.csproj` has had since day one — embed the generator DLL into `analyzers/dotnet/cs/`:

```xml
<ItemGroup>
  <None Include="..\Warp.SourceGenerator\bin\$(Configuration)\netstandard2.0\Warp.SourceGenerator.dll"
        Pack="true" PackagePath="analyzers/dotnet/cs/" Visible="false" />
</ItemGroup>
```

No action required on upgrade beyond bumping the `Moberg.Warp.Core` version. Consumers that worked around the bug with reflection-based handler scanning can drop the workaround once on 0.15.1 — `AddWarpWorker` / `AddWarp` will pick handlers up automatically.

## 0.15.0

*2026-05-17*

One new opt-in addon — `WarpBackgroundService` — dashboard-visible analog of .NET's `BackgroundService` that runs outside the worker pool. No breaking changes; no public API removals.

### New: `WarpBackgroundService` addon

Opt-in via `opt.AddBackgroundService<T>()`. Lets you register a long-lived background loop that Warp manages — restart-with-backoff, optional cluster-singleton coordination via lease, captured `ILogger<T>` output in the dashboard. Migration from plain `BackgroundService` is one line — replace the base class.

```csharp
public sealed class KafkaDrainService : WarpBackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<KafkaDrainService> _logger;

    public KafkaDrainService(IServiceScopeFactory scopes, ILogger<KafkaDrainService> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public override ServiceScope Scope => ServiceScope.Singleton;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // ... drain a batch, commit offsets, etc.
            _logger.LogInformation("Drained {Count} messages", count);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }
}

services.AddWarpWorker<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.AddBackgroundService<KafkaDrainService>();
});
```

**Scope:**

- `ServiceScope.PerServer` (default) — every server with the service compiled in runs an independent instance. Matches plain `BackgroundService` semantics.
- `ServiceScope.Singleton` — exactly one instance across the cluster, coordinated by a lease in `background_service_lease`. The lease has a 30 s TTL, renewed every 3 s on the existing `Heartbeat` server task. On hard-kill, failover takes ≤ 30 s; on graceful shutdown, the holder deletes the lease row before exit so a waiter acquires immediately.

**Lifecycle is always-on:** if `ExecuteAsync` throws — or returns without the cancellation token being signalled — the supervisor records the fault, applies exponential backoff (1 → 2 → 4 → 8 → 16 → 30 s, capped), and re-invokes. A successful run of ≥ 5 minutes resets the counter. There is no stop button in v1 — to disable a service you remove the registration and redeploy.

**Log capture out of the box:** a per-instance `ILoggerProvider` is wired up automatically; user `ILogger<TService>` calls flow into both the normal log stack AND a `background_service_log` table that the dashboard renders. Volume guardrails: level filter (`MinLogLevel` defaults to `Information`, override per-service), 100 entries/sec rate cap with a 10 s drop window, 4 KB message truncation, retention of 1 000 rows per instance / 7 days (both global-configurable). Lifecycle events (`Started`, `LeaseAcquired`, `LeaseLost`, `Faulted`, `Restarting`, `Stopped`, `ConfigurationMismatch`) share the same table with `Source = Lifecycle`.

**Configuration-mismatch detection:** each server stamps its declared `Scope` onto its instance row. If a rolling deploy ships a version where `Scope` changed (e.g., `PerServer → Singleton`), the new instances detect the disagreement against the existing `background_service_definition` row, write `Status = ConfigurationMismatch`, and refuse to run user code until the deploy completes. The dashboard surfaces the mismatch loudly so split-brain across the transition window is impossible.

**Dashboard:** new `/warp/services` nav, gated by the existing `/api/addons` discovery flag (`services: true`). List view aggregates per service name; detail view shows per-instance tabs with status, captured exception, lease panel (singleton only) with TTL countdown, and a log tail filterable by source and level.

**Lifetime contract:** registered as singleton. Inject `IServiceScopeFactory` and create scopes per work unit — same pattern recommended for plain `BackgroundService`. `ValidateScopes = true` in Development catches the captive-scoped-dependency foot-gun (e.g., taking `DbContext` directly in the ctor) at startup.

**Telemetry:** four OTel counters — `warp.background_services.started`, `warp.background_services.faulted` (tagged `service_name` + `exception_type`), `warp.background_services.restarts`, `warp.background_services.lease_lost`.

### Schema change

If you manage your Warp migrations manually, opt-in users will need to add four new tables and two indexes (note the second index is the one for the cross-server dashboard log tail — easy to miss):

```sql
CREATE TABLE warp.background_service_definition (...);
CREATE TABLE warp.background_service_instance   (...);
CREATE TABLE warp.background_service_lease      (...);
CREATE TABLE warp.background_service_log        (...);

CREATE INDEX ix_background_service_log_per_instance
    ON warp.background_service_log (server_id, service_name, id);
CREATE INDEX ix_background_service_log_by_service
    ON warp.background_service_log (service_name, id DESC);
```

EF Core auto-migration produces these from the model when `opt.AddBackgroundService<T>()` triggers the entity configurators. Deployments that do **not** call `AddBackgroundService<T>()` see no schema change — the entities are absent from the model and the cleanup tasks (`ExpirationCleanup`, `ServerCleanup`, `WarpServerRegistration.StopAsync`) guard with `Model.FindEntityType(...) != null` before touching them.

### Stats

- ~9 500 lines of source + tests across 106 files
- 1 931 tests (PostgreSQL + SQL Server) — zero skipped, zero failures
- Full feature documentation at `features/background-services.md`

### Links

- [GitHub Release](https://github.com/moberghr/warp/releases/tag/0.15.0)

---

## 0.14.1

*2026-05-16*

Two patch-level fixes to the dashboard surface. No public API changes.

### Fixed: dashboard timestamps off by the client's UTC offset

The dashboard rendered `Started`, `Heartbeat`, and other server/job timestamps in the client's local timezone but advertised them as the UTC moment — a server that started 5 minutes ago appeared as "about 2 hours ago" on a `UTC+2` client. The root cause was on the backend: SQL Server `datetime2` (and Postgres `timestamp` without timezone) columns carry no `DateTimeKind` info, so EF Core materialized values with `Kind=Unspecified`. `System.Text.Json` then serialized the resulting `DateTime` without a `Z` suffix, and the browser's `new Date(...)` parsed the unmarked string as local time.

A new `ValueConverter` applied via `WarpModelCustomizer` stamps `Kind=Utc` on every `DateTime` / `DateTime?` property read from `Warp.Core`-assembly entities. The convention is assembly-scoped (not namespace-prefixed), so a user's entity sharing the same DbContext is never touched. Any property the user has already attached their own converter to is left alone.

No action required on upgrade — the fix takes effect after a redeploy. Production code that already wrote `Kind=Utc` (everything routed through `TimeProvider.GetUtcNow().UtcDateTime` per [§5.7](https://moberghr.github.io/warp/docs/) and Warp itself) continues to behave identically.

### Changed: addon-discovery probes consolidated into `/api/addons`

The dashboard previously discovered opt-in addons by firing one `GET` against each addon's data route (`/api/concurrency`, `/api/ratelimits`, `/api/dashboard/push/probe`) and treating the 404 as the "addon not enabled" signal. That worked, but it surfaced three red 404s in DevTools every session and made the network tab noisy when triaging unrelated issues.

`GET /api/addons` replaces all three with one always-200 response:

```json
{ "concurrency": true, "rateLimits": false, "push": true, "sagas": false }
```

The booleans are computed from DI service presence. The dashboard makes one round-trip per session, decides nav visibility from the flags, and uses `push` to gate the SignalR connect. A one-shot retry on transient failure keeps a single network blip from hiding all addon nav for the rest of the session.

The legacy `/api/dashboard/push/probe` route was removed in this release. `/api/concurrency` and `/api/ratelimits` still 404 when the corresponding addon isn't registered — they're the data endpoints — but the bundled dashboard no longer probes them speculatively.

External integrations that were polling `/api/dashboard/push/probe` should switch to `/api/addons` and read the `push` boolean.

## 0.14.0

*2026-05-14*

Two new addons (`[Timeout]` and `[RateLimit]`), realtime dashboard updates over SignalR, opt-in handler-reported progress bars, and a major idle-query-rate reduction on the server-task path. One small but pointed PG provider fix (honour `NpgsqlDataSource`) makes Aspire / Managed Identity / Vault setups work without manual wiring. Two breaking surfaces — a server-task default flip and a cross-addon `IXxxMetadata` property rename — fall out of this work; both are spelled out below.

### New: `[Timeout]` addon

Opt-in via `opt.AddTimeout()`. Caps how long a handler is allowed to run; on deadline, the worker cancels the handler's `CancellationToken`.

```csharp
opt.AddRetry();    // optional, but MUST come before AddTimeout
opt.AddTimeout(o => { o.Default = TimeSpan.FromMinutes(10); });

[Timeout(seconds: 30)]                                            // Delete, PerAttempt
[Timeout(seconds: 30, Mode = TimeoutMode.Fail)]                   // throws TimeoutException → retried by AddRetry
[Timeout(seconds: 30, Mode = TimeoutMode.Fail, Scope = TimeoutScope.Total)]   // bounds the entire retry chain
public class CallSlowApi : IJob { }

// or per-publish
await publisher.Enqueue(new GenerateReport(),
    new JobParameters().WithTimeout(TimeSpan.FromMinutes(5)));
```

Two modes (`TimeoutMode`):

- **`Delete`** (default) — pipeline sets `Outcome { State = Deleted }`. **Not** retried by `AddRetry` (the outcome path bypasses retry's `catch`). Use when "kill it and move on" is the right answer.
- **`Fail`** — pipeline throws `TimeoutException`, which `AddRetry` catches and reschedules. Without `AddRetry`, the job ends `Failed`. Use when a slow upstream may succeed on retry.

Two scopes (`TimeoutScope`):

- **`PerAttempt`** (default) — each attempt gets a fresh budget.
- **`Total`** — `DeadlineUtc` stamped on publish; once past the deadline, every attempt's timer fires immediately. Bounds total wall-clock to roughly `TimeoutSeconds` plus retry backoff. Only useful with `Mode = Fail`.

Cooperative cancellation only — handlers that ignore the token complete normally, and the timeout doesn't fire after-the-fact. See [the Timeout feature page](features/timeout) for the full breakdown.

**Pipeline ordering rule:** `AddRetry()` MUST be called before `AddTimeout()`. DI insertion order is outer→inner; retry has to wrap timeout to see the `TimeoutException`. `TimeoutAddonOrderingTests` pins this.

### New: `[RateLimit]` addon

Opt-in via `opt.AddRateLimit()`. Throttle jobs sharing a key to N starts per window.

```csharp
opt.AddConcurrency();  // optional, but MUST come before AddRateLimit
opt.AddRateLimit();

[RateLimit("sendgrid", count: 10, perSeconds: 60)]                              // Fixed, Skip (defaults)
[RateLimit("sendgrid", count: 10, perSeconds: 60, Mode = RateLimitMode.Wait)]   // requeue surplus
[RateLimit("crm", count: 100, perSeconds: 60, Style = RateLimitStyle.Sliding)]  // rolling window
public class SendEmail : IJob { }

// or per-publish
new JobParameters().WithRateLimit("sendgrid", 10, TimeSpan.FromSeconds(60));
```

Two styles (`RateLimitStyle`):

- **`Fixed`** (default) — wall-clock window floor-aligned to global UTC ticks. Cheap, predictable bursts at boundaries.
- **`Sliding`** — rolling window over the last N starts, defensively trimmed. Smoother distribution; slightly more storage churn per check.

Two outcome policies (`RateLimitMode`):

- **`Skip`** (default) — surplus jobs end `Deleted`.
- **`Wait`** — surplus jobs are rescheduled via `JobOutcome.RescheduledState` with 100–500 ms jitter on lock contention.

Live state lives in a new `RateLimitBucket` entity; admin overrides in `RateLimitOverride`. Both are contributed only when `AddRateLimit()` is registered. `perSeconds` is capped at 7 days (`MaxWindowSeconds`). The pipeline lock is released after check-and-increment — **not** held during handler execution (unlike `[Mutex]`).

Dashboard CRUD lives at `/warp/ratelimits` and follows the hide-on-404 nav probe.

**Caveats:**

- DB push does **not** accelerate `Wait`-mode reschedules — they land in `State.Scheduled` and depend on `ScheduledJobActivation` polling.
- Don't put PII in the key — keys appear in `JobLog.Message` and on the dashboard.
- **Pipeline ordering rule:** `AddConcurrency()` before `AddRateLimit()`. Mutex/Semaphore rejection should not waste a rate-limit token; reversing the order causes the wasted-token bug until the next window rollover.

See [the Rate Limit feature page](features/rate-limit) for the matrix and tuning notes.

### Breaking: cross-addon `IXxxMetadata` property rename

`IConcurrencyMetadata` properties were unprefixed (`Key`, `Limit`, `Mode`) in 0.13.0. All `IXxxMetadata` interfaces share a single backing `Dictionary<string, object>` per job, so bare names silently collided when a job carried both `[Mutex]` and the new `[RateLimit]`. The fix renames every metadata property to its addon namespace:

- `IConcurrencyMetadata.Key` → `ConcurrencyKey`
- `IConcurrencyMetadata.Limit` → `ConcurrencyLimit`
- `IConcurrencyMetadata.Mode` → `ConcurrencyMode`
- `IRateLimitMetadata` ships with `RateLimitKey` / `RateLimitCount` / `RateLimitWindowSeconds` / `RateLimitMode` / `RateLimitStyle`.

The attribute and fluent surfaces (`[Mutex("k")]`, `[Semaphore("k", N)]`, `WithMutex(...)`, `WithSemaphore(...)`) are unchanged — only direct callers of `IConcurrencyMetadata` need updating. Custom pipeline behaviours, test fakes, or third-party integrations that read or set these properties must rename to the prefixed form.

### New: realtime dashboard push (SignalR)

Opt-in via `opt.AddDashboardPush()`. Registers a `WarpDashboardHub` at `${RoutePrefix}/api/hub` plus a `DashboardBroadcaster<TContext>` `BackgroundService`. The broadcaster subscribes to `ServerTaskSignals<TContext>` (third consumer after `Orchestrator` and `MessageRouter`) and emits `JobFinalized` / `MessageEnqueued` events to connected dashboards. Each broadcast carries the current `DashboardStatistics` DTO as the SignalR payload, so N connected clients no longer trigger N × `GET /api/status` refetches.

```csharp
builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.UseDatabasePush();    // required for multi-server fanout
    opt.AddDashboardPush();
});
```

Coalesce window defaults to 100 ms (`WarpDashboardPushConfiguration.CoalesceWindow`) — burst signals (a 50-job batch finalising) collapse to one broadcast per kind per window.

**Caveats:**

- Multi-server fanout reuses `UseDatabasePush()`. Without it, each server's broadcaster only sees signals from its own workers; clients connected to server A miss events originating on server B until the 30 s safety-net poll.
- Per-view data (filtered job lists, job detail, logs) stays on event-driven REST refetch. Push is invalidations + the stats DTO, not per-view payloads.
- Frontend probes `${RoutePrefix}/api/dashboard/push/probe` once at boot and falls back to 30 s polling when the addon is absent (hide-on-404 mirroring `/api/concurrency`).

Auth piggybacks on the existing `WarpDashboardMiddleware` — both the SignalR negotiate and the WebSocket-upgrade HTTP requests pass through `/api/`, so an auth-protected dashboard requires no extra wiring.

See [the Dashboard Push feature page](features/dashboard-push) for telemetry hooks and tuning.

### Breaking: `ServerTaskSignals<TContext>` moved namespace

`ServerTaskSignals<TContext>` and `ServerTaskSignal` enum moved from `Warp.Worker.Services` to `Warp.Core.Events` so addons can subscribe without taking a dependency on the worker assembly. `Subscribe()` is promoted to `public IDisposable`. Anyone reaching into these types directly (rare — most consumers use the addon surface) needs to update their `using` directive.

### New: `IJobContext.ReportProgress(name, percent)`

```csharp
public class GenerateReport : IJobHandler<GenerateReportRequest>
{
    private readonly IJobContext _context;

    public GenerateReport(IJobContext context) => _context = context;

    public async Task HandleAsync(GenerateReportRequest message, CancellationToken ct)
    {
        for (var i = 0; i < total; i++)
        {
            // ... process row i ...
            _context.ReportProgress("rows", (i * 100) / total);
        }

        _context.ReportProgress("upload", 0);
        await UploadAsync(ct);
        _context.ReportProgress("upload", 100);
    }
}
```

Percent is clamped to `0..100`. Multiple named bars per job are supported — pass an empty name (or use the `ReportProgress(int percent)` overload) for the single-bar case. The detail page renders one bar per name in the right column above History/Logs; the card is hidden entirely when a job reported no progress. Reporting is **opt-in per handler** — jobs that don't call `ReportProgress` incur zero overhead and produce no rows.

`IJobContext.ReportProgress` writes to an in-memory `JobProgressCollector` (one per running job, mirrors the existing `JobLogCollector`). The worker's existing `RunJobMonitor` loop drains the collector every ~1 s during handler execution and on the terminal commit. Each *changed* bar emits one row; unchanged bars emit nothing, so a stalled bar at 47% doesn't churn rows every second. Final values land in the same `SaveChangesAsync` as the terminal `JobLog` row.

Progress is **display telemetry, not state** — it never participates in the state machine, the orchestrator, or worker scheduling.

### Breaking: `IJobContext` gained two abstract members

```csharp
void ReportProgress(string name, int percent);
void ReportProgress(int percent);
```

Custom `IJobContext` implementations (test fakes, third-party pipeline integrations) need to add these two members. Both can be empty bodies if the fake doesn't care about progress. The concrete `JobContext` shipped in `Warp.Core` implements them via an internal collector reference.

### Perf: server-task idle query rate down ~92%

With `UseDispatcher = true` + `UseDatabasePush()` and default intervals, idle query rate drops from ~10–15 q/s to ~1.2 q/s — measured by `Warp.PerfTest --mode idle` against PG with an `ActivityListener` on the Npgsql source. See [perf-results.md](https://github.com/moberghr/warp/blob/main/docs/perf-results.md#idle-queries-per-second-server-task-overhead) for the full matrix.

### Breaking: server-task default changes

The query-rate work changes three defaults. Most users won't notice — the bookkeeping these defaults gate is internal — but anyone tuning intervals or implementing custom `IServerTask`s should review:

- **`IServerTask.LocksWithTransaction` defaults to `true`.** Server tasks now serialize via xact-scoped advisory locks (`pg_try_advisory_xact_lock` / `sp_getapplock` with `@LockOwner='Transaction'`) — auto-released on commit/rollback rather than held via a session-scoped Medallion lock. Cuts the per-iteration lock chatter from 3 round-trips (acquire/release + work) to 1 fold. Custom server tasks that need the **session-scoped** Medallion behaviour (e.g., tasks that span multiple transactions, or call `SaveChangesAsync` more than once per `ExecuteAsync`) must opt out by overriding `LocksWithTransaction => false`. `MessageRouter` does this — it commits once per routed message.
- **`CounterAggregationInterval` defaults to `60s`** (was `5s`). Counter rows are still written immediately by hot paths; only the aggregation roll-up cadence is relaxed. Dashboard `Statistic` cards will be at most 1 min stale instead of 5 s. If you rely on fresh aggregated counters, set it back: `opt.CounterAggregationInterval = TimeSpan.FromSeconds(5);`.
- **`MaxPollingInterval` auto-bumps to 5 min when `UseDatabasePush()` is called and the value is still at its default.** Push notifications cover work activation; the long polling fallback exists only to backstop missed notifications, which the listener already drains on reconnect. Explicit overrides on `opt.MaxPollingInterval` are respected — the auto-bump only fires when the value is still the class default. `MessageRoutingInterval` and `OrchestrationInterval` follow the same pattern.

### New: bounded server-task batching

Orchestrator, MessageRouter, ScheduledJobActivation, and StaleJobRecovery now bound their per-iteration work via `WarpWorkerConfiguration.ServerTaskBatchSize` (default `100`). This prevents a single iteration from churning through a multi-thousand-row backlog while holding the orchestration lock; subsequent iterations drain the remainder via `RerunImmediately = true`. Tune up if you've sized your DB to swallow larger batches.

### Fix: PG provider honours `NpgsqlDataSource`

`Warp.Provider.PostgreSql` previously opened raw `NpgsqlConnection`s from the EF connection string for its distributed lock, semaphore, and LISTEN/NOTIFY transport. That bypassed any `NpgsqlDataSource` attached to the `DbContext` options — Aspire's `AddAzureNpgsqlDataSource` against Postgres Flexible Server with Managed Identity, custom `NpgsqlDataSourceBuilder` config (Vault-issued passwords, custom cert validation, channel binding), and similar setups all broke with a `28000 / no pg_hba.conf entry` from the first `AddOrUpdateRecurringJob` call.

`UsePostgreSql<TContext>` now reads `NpgsqlOptionsExtension.DataSource` off the `DbContextOptions<TContext>` and threads it through to `PostgresLockProvider`, `PostgresSemaphoreProvider`, and `PostgresNotificationTransport` — lock + semaphore via Medallion's `PostgresDistributedSynchronizationProvider(DbDataSource)`, transport via `dataSource.OpenConnectionAsync`. When the data source isn't present (plain `UseNpgsql(connectionString)`), behaviour is unchanged.

No public-surface breaking changes — all new entry points are additive ctors plus a private resolver.

### Schema additions

Two new tables (contributed only when `AddRateLimit()` is registered):

- `RateLimitBucket` — live per-key window state
- `RateLimitOverride` — admin runtime overrides

Two new nullable columns on `JobLog` (always present):

- `Name` (`nvarchar(100)?` / `varchar(100)?`) — progress bar name; null for all non-`Progress` rows
- `Value` (`smallint?`) — percent `0..100`; null for all non-`Progress` rows

No new indexes — the existing `(JobId)` index serves the progress detail-page read; rate-limit reads are keyed by bucket name. Existing deployments need a one-step EF migration to add the two `JobLog` columns plus the two new tables (the latter only when opting into `AddRateLimit()`); no data backfill required.

### Dependencies

`@microsoft/signalr@^9.0.6` added to the UI for the new dashboard-push transport. Eleven transitive Dependabot alerts cleared via lockfile bumps (no direct upgrades).

## 0.13.0

*2026-05-11*

Concurrency-focused release: the Mutex addon generalizes into a unified Mutex + Semaphore primitive with a runtime-editable admin layer, OpenTelemetry coverage broadens to cover producer / receive / mediator / server-task spans, and `CompletionBatch` gets transient-deadlock retry. Mutex Wait mode is new. The OTel span rename and the addon namespace rename are both breaking.

### Breaking: Mutex addon renamed to Concurrency

The Mutex addon is generalized into a unified concurrency primitive that backs both `[Mutex]` (limit = 1) and the new `[Semaphore]` (limit > 1) over a single pipeline behavior and metadata contract. The rename is mechanical but breaking:

- Namespace `Warp.Core.Mutex` → `Warp.Core.Concurrency`
- `opt.AddMutex()` → `opt.AddConcurrency()`
- `MutexMode` → `ConcurrencyMode`
- `IMutexMetadata` → `IConcurrencyMetadata`
- Distributed lock-key prefix `warp:mutex:` → `warp:concurrency:`

`[Mutex("key")]` and `WithMutex("key", ...)` continue to work — they're now thin wrappers over the unified primitive with `limit = 1`. No database migration. The lock-key prefix flip means any in-flight locks held under the old prefix won't be observed by the new code at upgrade — locks are short-lived, but don't deploy a rolling restart mid-burst on the same hot key.

### New: `[Semaphore("key", N)]` attribute

The companion to `[Mutex]` for `limit > 1`. Same pipeline, same metadata interface, same admin layer — just exposes the limit. Default `Mode` is `Wait` (`[Mutex]` defaults to `Skip`).

```csharp
[Semaphore("sendgrid", 10)]
public class SendEmail : IJob { }
```

Backend implementations differ — documented on [the semaphore feature page](features/semaphore):

- **PostgreSQL** — N distinct named advisory locks (`warp:concurrency:k:0` … `warp:concurrency:k:{N-1}`) over `pg_try_advisory_lock`. Per-process slot cache with random start offset.
- **SQL Server** — delegates to Medallion's `SqlDistributedSemaphore`.

The two backends construct lock names differently at `limit = 1`, so `[Mutex("k")]` and `[Semaphore("k", N)]` against the same key are independent on PG but share the slot pool on SQL Server. **Pick one or the other per key** — mixing both attributes against the same key is a portability footgun. CLAUDE.md and the feature docs spell this out.

### New: Mutex Wait mode

`[Mutex]` now supports a `Mode` option. The existing default `Skip` short-circuits the duplicate to `Deleted`. The new `Wait` mode requeues the duplicate with `ScheduleTime = now` and writes a `Requeued` audit-log entry — mutual exclusion without dropping work.

```csharp
[Mutex("payment:123", Mode = ConcurrencyMode.Wait)]
public class ChargeOrder : IJob { }
```

Or fluent: `new JobParameters().WithMutex("payment:123", ConcurrencyMode.Wait)`.

Caveats are promoted to the top of [the mutex feature page](features/mutex):

- **Best-effort order across requeued jobs**, not strict FIFO. The wait set is not a queue; on lock release, whichever requeued copy a worker fetches first wins.
- **No fairness.** A hot publisher against the same key can starve a long-blocked job indefinitely. If you need ordering, build a job-per-stream chain instead of relying on Wait.

### New: `IConcurrencyLimitManager` — runtime-editable limits

Attribute and fluent limits are compile-time defaults. `IConcurrencyLimitManager.AddOrUpdateLimit("key", N)` lets you raise or lower a key's effective limit at runtime; the override is persisted on a new `ConcurrencyLimit` entity and takes precedence. Resolver precedence: `admin row > attribute > 1`.

Surfaced as a new dashboard page at `/warp/concurrency` (visible only when `AddConcurrency` is registered — the SPA probes `/api/concurrency` and hides the nav entry on 404). Five REST endpoints: list / get / set / clear / clear-all.

### New: `stats:requeued` counter + `/counters` dashboard page

Both the new Mutex Wait outcome and the existing Retry behavior produce requeue events. A new `stats:requeued` (and `stats:requeued:{hour}` for the rolling 7-day window) counter row is emitted by `WarpWorkerService` / `WarpDispatcherWorker` for any `Enqueued`/`Scheduled` outcome — so retry rate now has visibility for free.

These — and any addon-defined counter keys — surface on a new **Counters** dashboard page at `/warp/counters`. The page has two parts:

- **Hourly history chart** — every counter whose key suffix parses as `yyyy-MM-dd-HH` becomes a series. 24h / 7d toggle, Chart.js legend toggle, fixed colors for built-ins (`succeeded` green / `failed` red / `deleted` gray / `requeued` amber), deterministic hash-derived colors for addon series.
- **Rolled-up table** — non-hourly keys sorted lexicographically. Hourly variants are filtered out so the table stays readable.

`ExpirationCleanup` now prunes any `Statistic` row whose key suffix parses as `yyyy-MM-dd-HH` and is older than 7 days — generalized from the prior per-prefix logic (which also had a latent bug where `stats:succeeded:*` rows were never actually cleaned because the `CompareTo` bound was anchored to `stats:failed:`). Addon-defined hourly metrics get the same retention treatment for free.

### Breaking: consumer span renamed `Warp.Execute` → `process <queue>`

The job-execution span emitted on `WarpTelemetry.ActivitySource = "Warp"` is now named `process <queue>` per OTel messaging-spans convention (e.g. `process default`, `process critical`). The legacy `Warp.Execute` name no longer appears.

**If you matched on the literal `Warp.Execute` span name** (in exporter rules, alerting queries, dashboard filters), update those matchers. Prefer the OTel-native filter `messaging.operation.name = process` — that's stable across renames and matches every queue.

### Behavioural change: `Activity.Current` inside handlers without a listener

Previously, the worker's consumer activity was always allocated and `Activity.Current` was non-null inside every handler — even in deployments that never wired up `tracerBuilder.AddSource("Warp")`. This was a per-job allocation tax with no observable benefit for non-OTel users.

Now, when no `ActivityListener` is attached for the Warp source, the worker skips the allocation and `Activity.Current` is `null` inside the handler. Handlers that read `Activity.Current` to extract trace context (e.g. to forward to a downstream HTTP call) must either attach a listener (`tracerBuilder.AddSource("Warp")`), tolerate null, or use `JobExecutionContext.Current.TraceId` — which carries the job's trace id regardless of listener state.

### Adds: producer + receive + mediator + server-task spans

`Publisher.Enqueue` / `Publish` / `Schedule` and `BatchPublisher.StartNew` now emit a Producer-kind `send <queue>` activity per publish. Critically, `Job.ParentSpanId` still references the *caller's* span (the HTTP request, parent handler) — the producer span is a sibling event marker on the caller's trace, not the consumer's parent. Tests pin this invariant.

The worker emits a Client-kind `receive <queue>` span around post-fetch / pre-handler bookkeeping (mark ownership, log "Processing", commit). Receive precedes the consumer span and is a sibling under the caller's trace.

`IMediator.Send(TRequest)` and `IMediator.CreateStream(TRequest)` emit Internal-kind `process <RequestType>` spans wrapping the full pipeline + handler (or pipeline + stream enumeration). The stream activity lives across the entire `await foreach` and closes via `try/finally` even on early break or exception.

`ConcurrencyPipelineBehavior` (the unified Mutex+Semaphore behavior) emits a child `warp.concurrency_acquire` Internal-kind span around the acquire attempt with `warp.concurrency.key`, `warp.concurrency.limit`, and `warp.concurrency.acquired` tags.

Each `ServerTaskLoop` iteration (Heartbeat, Orchestrator, MessageRouter, RecurringJobScheduler, …) emits a `warp.server_task <Name>` Internal-kind span tagged with `warp.task.lock_held` and `warp.task.message`.

### Adds: `messaging.operation.type` and `messaging.message.conversation_id` on consumer span

OTel messaging conventions split the operation verb into `messaging.operation.name` (free-form, was already set) and `messaging.operation.type` (low-cardinality, now set alongside). The consumer also gains `messaging.message.conversation_id = job.TraceId`, `error.type` on failure, `warp.job.attempt`, `warp.worker.id`, and `messaging.batch.message_count` for batch jobs.

### Adds: mediator metrics

Two new instruments on `WarpTelemetry.Meter = "Warp"`:

- `warp.mediator.duration` — Histogram, ms, tags `kind` (`request`/`stream`), `request_type`, `status` (`succeeded`/`failed`/`cancelled`).
- `warp.mediator.in_flight` — UpDownCounter, tags `kind`, `request_type`.

### Wiring (no change)

```csharp
services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Warp"))
    .WithMetrics(m => m.AddMeter("Warp"));
```

Single source + single meter, both named `"Warp"`.

### Fix: production deadlock retry in `CompletionBatch.FlushRangeAsync`

Under dispatcher mode (`UseDispatcher = true`) the completion batch occasionally hit a transient deadlock (SQL Server 1205, Postgres `40P01` / `40001`) on the parallel statistics + job-row update, which previously fell straight through to the existing split-on-failure path (slow, and lost the natural batch). Now `FlushRangeAsync` retries on transient deadlock with 50/100/200 ms exponential backoff before splitting.

Detection lives on a new `IDatabaseExceptionClassifier.IsTransientDeadlock` with provider-specific implementations in `Warp.Provider.PostgreSql` and `Warp.Provider.SqlServer` — exposed as a stable extension point.

### Fix: "Processing" log row no longer orphaned under dispatcher shutdown

`WarpDispatcher.FetchAndDistribute` wrote the `Processing` `JobLog` row *before* delivering the job to a worker's channel. If the channel write got cancelled during host shutdown, the row was orphaned (no `Completed` / `Failed` / `Cancelled` follow-up) and the dashboard showed a job stuck mid-flight that never actually ran. Moved to `WarpDispatcherWorker.MarkWorkerOwnership`, which runs after the worker actually starts processing the job. The log row now also carries the actual `WorkerId`, matching single-worker mode.

## 0.12.0

*2026-05-07*

### New: Moberg.Warp.Http

Optional package that exposes Warp `IRequest<TResponse>` and `IStreamRequest<TResponse>` handlers as ASP.NET Minimal API endpoints. Annotate the **handler class**, call `services.AddWarpHttp()` + `app.MapWarpHttp()`, and the endpoint is live. Source-generated dispatch (no per-request reflection); independent of `Moberg.Warp.UI`.

#### Quick start

Install `Moberg.Warp.Http` next to `Moberg.Warp.Core`, then tag handlers:

```csharp
using Microsoft.AspNetCore.Mvc;          // [FromRoute], [FromQuery], [FromHeader], [FromBody]
using Warp.Core.Handlers;
using Warp.Http;

public sealed record GetOrder([FromRoute] Guid Id) : IRequest<OrderDto>;

[WarpHttpGet("/orders/{id}")]
public sealed class GetOrderHandler : IRequestHandler<GetOrder, OrderDto>
{
    public Task<OrderDto> HandleAsync(GetOrder request, CancellationToken ct) =>
        Task.FromResult(new OrderDto(request.Id, "pending"));
}
```

Wire it up in `Program.cs` — independent of `Warp.Dashboard`, composes with anything you already have:

```csharp
builder.Services.AddWarpHttp();

var app = builder.Build();
app.MapWarpHttp();      // null-group handlers
app.Run();
```

`GET /orders/{id}` is now live. The handler runs through the same `IPipelineBehavior<TRequest, TResponse>` pipeline as `IMediator.Send` — anything you've registered for cross-cutting concerns (auth, logging, validation, telemetry) applies automatically.

#### Binding leans entirely on ASP.NET Minimal API

No custom parser. `IParsable<T>`, `TryParse`, query arrays, nullable types, route constraints, content negotiation — all of it works because the source generator emits a Minimal API delegate that hands `TRequest` to ASP.NET:

```csharp
public sealed record ListOrders(
    [FromQuery] int Page,
    [FromQuery] int PageSize,
    [FromQuery] string[] Tags,                 // ?Tags=a&Tags=b → string[]
    [FromHeader(Name = "X-Trace-Id")] string TraceId)
    : IRequest<ListOrdersResponse>;

[WarpHttpGet("/orders")]
public sealed class ListOrdersHandler : IRequestHandler<ListOrders, ListOrdersResponse> { ... }
```

```csharp
public sealed record GetOrderTyped([FromRoute] Guid Id) : IRequest<OrderDto>;

[WarpHttpGet("/orders/{id:guid}")]                 // route constraint rejects non-GUIDs at routing time
public sealed class GetOrderTypedHandler : IRequestHandler<GetOrderTyped, OrderDto> { ... }
```

For mixed route + body shapes, declare a class with `[FromRoute]` / `[FromBody]` properties:

```csharp
public sealed class SubmitOrder : IRequest<OrderDto>
{
    [FromRoute(Name = "tenantId")] public Guid TenantId { get; set; }
    [FromBody]                     public SubmitOrderBody Body { get; set; } = new(string.Empty);
}

[WarpHttpPost("/orders/{tenantId}/submit")]
public sealed class SubmitOrderHandler : IRequestHandler<SubmitOrder, OrderDto> { ... }
```

A whole-body POST DTO without per-property attributes also just works — ASP.NET binds `TRequest` from the JSON body directly.

#### Streaming becomes Server-Sent Events

`IStreamRequest<T>` handlers turn into `text/event-stream` endpoints. `HttpContext.RequestAborted` propagates to the handler's enumerator, so a client disconnect ends the loop:

```csharp
public sealed record OrderFeed([FromQuery] int Count) : IStreamRequest<OrderEvent>;

[WarpHttpGet("/orders/feed")]
public sealed class OrderFeedHandler : IStreamRequestHandler<OrderFeed, OrderEvent>
{
    public async IAsyncEnumerable<OrderEvent> HandleAsync(
        OrderFeed request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 0; i < request.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            yield return await NextEventAsync(ct);
        }
    }
}
```

Each `yield return` becomes one `data: {...}\n\n` SSE frame.

#### "Submit a job via HTTP"

`IJob` and `IMessage` cannot be HTTP-exposed directly — the source generator rejects them at compile time with `WHTTP001`. The recommended pattern is a thin `IRequest<Guid>` wrapper whose handler calls `IPublisher.Enqueue`. Explicit, debuggable, no framework magic:

```csharp
public sealed record EnqueueReport(Guid TenantId) : IRequest<Guid>;

[WarpHttpPost("/reports/generate")]
public sealed class EnqueueReportHandler(IPublisher publisher)
    : IRequestHandler<EnqueueReport, Guid>
{
    public async Task<Guid> HandleAsync(EnqueueReport req, CancellationToken ct)
    {
        var jobId = await publisher.Enqueue(new GenerateReportJob(req.TenantId));
        await publisher.SaveChangesAsync(ct);
        return jobId;                              // returns 200 with the job id JSON
    }
}
```

#### Auth, status codes, groups

`[Authorize]` / `[AllowAnonymous]` on the handler class surface as endpoint metadata, so group-level `RequireAuthorization(...)` composes naturally:

```csharp
[Authorize(Policy = "OrdersWrite")]
[WarpHttpPost("/orders/cancel")]
public sealed class CancelOrderHandler : IRequestHandler<CancelOrder, Unit> { ... }
```

```csharp
app.MapGroup("/api/public")
   .RequireAuthorization("publicPolicy")
   .MapWarpHttp("public");                        // only handlers with Group = "public"
```

Customize the response shape (status code, `Location` header) by implementing `IHttpResponseShape` on the response type — keeps the handler signature clean and the framework coupling localized:

```csharp
public sealed record CreatedOrder(Guid Id) : IHttpResponseShape
{
    public void Apply(HttpContext ctx)
    {
        ctx.Response.StatusCode = StatusCodes.Status201Created;
        ctx.Response.Headers.Location = $"/orders/{Id}";
    }
}
```

Multi-attribute is supported for versioning aliases (each attribute needs `Name = "..."`):

```csharp
[WarpHttpPost("/v1/orders", Name = "CreateOrderV1")]
[WarpHttpPost("/v2/orders", Name = "CreateOrderV2")]
public sealed class CreateOrderHandler : IRequestHandler<CreateOrder, OrderDto> { ... }
```

#### Compile-time diagnostics

| Code      | Trigger                                                            |
|-----------|---------------------------------------------------------------------|
| `WHTTP001` | Handler is invalid (request type implements `IJob` / `IMessage`, or handler doesn't implement a recognized request/stream interface). |
| `WHTTP002` | Multi-attribute on a single handler without `Name = "..."` on every attribute. |

#### Response semantics

| Handler kind            | Status | Body                                       |
|-------------------------|--------|--------------------------------------------|
| `IRequest<TResponse>`   | 200    | JSON of `TResponse`                        |
| `IRequest<Unit>`        | 204    | empty                                      |
| `IStreamRequest<T>`     | 200    | `text/event-stream` (one `data:` per item) |

Full docs at [features/http](features/http). Shipped in [#154](https://github.com/moberghr/warp/pull/154).

### Test Suite Improvements

- **HTTP request-isolation suite** — five concurrency tests bombard the in-memory test app with 200 parallel requests (50 for streaming) and assert per-request DI scope (N requests → N distinct `ScopeProbe` constructions), no `AsyncLocal<T>` bleed between handlers, no request-payload crossover, pipeline behaviors observe per-request inputs, and concurrent `IStreamRequest` endpoints emit only their own block of items.

## 0.11.0

*2026-05-06*

Stability release. No breaking API changes. Several latent product bugs surfaced as flakes during a test-infrastructure refactor and are fixed here; pause's "not instant" semantics are now spelled out in the public API surface.

### Improvements

- **Pause is documented as heartbeat-driven** — `IServerCommandService.PauseServer` / `PauseWorkerGroup` only stamp `PausedAt` on the DB row. Each server's worker pool keeps fetching until that server's next `Heartbeat` tick (cadence `HealthCheckInterval`, default 3s) refreshes its in-memory `PauseStateHolder`, and an in-flight worker iteration that already passed its pause check will still complete its current claim. Treat pause as "no new fetches after up to one heartbeat", not as a synchronous barrier — callers needing hard quiesce semantics combine pause with a wait of `HealthCheckInterval + PollingInterval`. The previous docs implicitly suggested instant propagation; the type docs now match the actual behavior.
- **`HealthCheckInterval` is now nullable** — `WarpWorkerConfiguration.HealthCheckInterval` is `TimeSpan?`. Set it to `null` to disable the auto `Heartbeat` loop entirely (the task stays DI-resolvable for manual invocation). Useful for tests that need to drive heartbeat ticks deterministically; existing values continue to work unchanged.
- **MIT LICENSE file** — repository root now ships a proper `LICENSE` file alongside the `MIT` `PackageLicenseExpression` already present in NuGet metadata, and the `README` has a license section pointing at it ([#149](https://github.com/moberghr/warp/pull/149)).

### Bug Fixes

- **Dispatcher shutdown is now exception-safe** — `WarpDispatcher.ExecuteAsync` wraps its loop in `try/finally` so the channel writer is always completed and the per-host registration disposed, even when an unexpected exception escapes the loop body. Without this, a non-`OperationCanceledException` slipping through the catch could leave dispatcher workers blocked on `WaitToReadAsync` until `IHostOptions.ShutdownTimeout` (default 30s) fired, masking the real failure. Closes the `DispatcherShutdownIntegrationTests` flake from [#151](https://github.com/moberghr/warp/pull/151).
- **`WarpServerRegistration.StopAsync` cleanup uses a fresh CTS** — the cancellation token passed to `StopAsync` is often already cancelled by the time host shutdown reaches the registration's stop method; reusing it left the cleanup queries (delete `Worker` / `WorkerGroup` / `Server` rows for this server id) in `(canceled)` state, leaving orphan rows for `ServerCleanup` to find on the next host's tick. Now uses a bounded fresh `CancellationTokenSource` (10s) so graceful cleanup completes regardless of upstream cancellation.
- **`ServerTaskLoop` survives transient SQL hiccups** — `EnsureRegisteredAsync` and the main iteration are now wrapped in `try/catch` with a short backoff. Previously a transient `SqlException` (e.g., a "session busy" / "severe error" under load) escaping these methods would crash the whole `ServerTaskHost` because `BackgroundServiceExceptionBehavior=StopHost` is the .NET default. Errors are logged and retried on the next iteration.
- **`MessageRouter` fires push notifications for routed children** — when a `Kind=Message` job fans out into N `Kind=Job` children, the router now captures the pending `JobEnqueued` notifications and fires them after `SaveChanges`. The dispatcher (when `UseDatabasePush()` is enabled) wakes immediately instead of waiting for the next poll. Idle-to-burst pickup latency for messages with many handlers drops from ~`PollingInterval` to &lt;50ms.
- **`DeleteJob` / `RequeueJob` no longer race the worker keep-alive** — `IWarpSqlQueries` previously had two lock-by-id variants: `LockJobByIdAsync` (with `READPAST` / `SKIP LOCKED`) for user commands and `LockJobByIdWaitAsync` (blocking) for orchestration. The `READPAST` variant raced the worker's brief keep-alive UPDATEs and would falsely return "job not found" while the row was being touched. The two methods are now unified onto the blocking `LockJobByIdWaitAsync`; the wait is bounded by the keep-alive's own commit, so it's microseconds in practice.
- **Per-host `DispatcherRegistry` replaces process-wide static** — `WarpDispatcher`'s notification-wakeup signal list was previously a `static List<>` on the class. With multiple `IHost`s in one process (typical in integration tests, possible in some embedded scenarios) the static cross-signaled dispatchers across host boundaries and held references to disposed dispatchers' semaphores. Now a DI singleton scoped to each host's container, registered automatically by `AddWarpWorker`.

### Test Suite Improvements

- **Per-class `IClassFixture` topology** — integration tests no longer share a single `WarpTestServer` per "shard" fixture; each test class gets its own database and each test boots its own server inside the test body. Eliminates whole categories of cross-test interference (leftover `Server` rows poisoning `ServerCleanup`, prior-test mid-flight jobs racing the next test's assertions, SQL Server connection-pool poisoning across server-replacement scenarios). The `[GenerateDatabaseTests(...)]` source generator now emits `[Xunit.IClassFixture<>]` per concrete subclass instead of `[Collection(...)]`.
- **Service Broker is opt-in** — SQL Server Service Broker is no longer always-on for every `_SqlServer` test. Tests that exercise DB push opt in via `[GenerateDatabaseTests(WithPush = true)]`, which routes them to the dedicated `SqlServerPushClassFixture`. Saves significant setup time for the polling-only suite.
- **Diagnostic dump on integration-test failure** — `FixtureDiagnostics.DumpAsync` runs on every failed integration test and prints stuck-job state, recent `ServerTask` / `ServerLog` rows, and a process-wide `ServerLifecycleTrace` of `IHost.StartAsync` / `StopAsync` events. The lifecycle trace is critical because `WarpServerRegistration.StopAsync` deletes its own `Server` row on graceful shutdown, so post-mortem queries against that row return nothing — the in-memory trace is the only source of truth for "did this server actually finish booting / shut down cleanly?" ([#147](https://github.com/moberghr/warp/pull/147), [#151](https://github.com/moberghr/warp/pull/151)).
- **`WarpTestServer.RunHeartbeatOnceAsync`** — test helper that resolves `Heartbeat<TestContext>` in a fresh scope and calls `ExecuteAsync` directly, sidestepping the `ServerTaskHost` auto-loop. Lets tests that disable `HealthCheckInterval` flip `PauseStateHolder` deterministically. Used by the rewritten `PauseServer_JobsStayEnqueued` / `PauseWorkerGroup_JobsStayEnqueued` tests.
- **Full suite stability** — 1,025 tests, ran 5 consecutive full-suite passes with zero flakes (1m 03s – 1m 11s) before tagging this release.

### Website & Docs

- **Enterprise landing page redesign** — new home page with a Moberg-aligned enterprise aesthetic, replacing the prior tagline-driven layout ([#148](https://github.com/moberghr/warp/pull/148), [#150](https://github.com/moberghr/warp/pull/150)).

---

## 0.10.0

*2026-04-27*

The library has been **renamed from Jobly to Warp**. NuGet package IDs change from `Moberg.Jobly.*` to `Moberg.Warp.*`, public types/namespaces from `Jobly.*` to `Warp.*`, default schema from `"jobly"` to `"warp"`, and the dashboard URL from `/jobly` to `/warp`. The old `Moberg.Jobly.*` packages will be deprecated on nuget.org with pointers to the new IDs.

### New Features

- **Auto handler registration** — Handlers and pipeline behaviors register themselves. The `Warp.SourceGenerator` now emits a `[ModuleInitializer]` per consumer assembly that pushes its handler / pipeline-behavior DI registrations into a process-level `WarpGeneratedHandlerRegistry` at assembly load. `AddWarp` replays the registry onto the user's `IServiceCollection` — so nothing else is needed.

  ```csharp
  // before
  services.AddHandlers(typeof(Program).Assembly);
  services.AddPipelineBehaviors(typeof(Program).Assembly);
  services.AddWarp<AppDbContext>(opt => opt.UsePostgreSql());

  // after
  services.AddWarp<AppDbContext>(opt => opt.UsePostgreSql());
  ```

  Works across solution boundaries — each assembly with handlers only needs the `Warp.SourceGenerator` analyzer reference (transitively present via `Moberg.Warp.Core`).

### Improvements

- **Generator covers all behavior kinds** — `IPipelineBehavior<,>` and `IStreamPipelineBehavior<,>` now flow through the source generator alongside `IPublishPipelineBehavior<>` (previously only publish behaviors did, the rest relied on the reflection scan). Open-generic implementations are emitted through the `services.AddTransient(typeof(IFace<>), typeof(Impl<>))` overload, matching the semantics the reflection path provided.
- **`IMessageHandler<T>` multi-handler fix** — The generator's per-message-type handler map was a `Dictionary` that silently overwrote earlier handlers when a message had multiple subscribers. Now it collects them all so pub/sub with N handlers registers N `AddTransient` entries and produces N child jobs — the behavior the reflection path already had, now available to the source-generated path.
- **Scoped behavior scan** — The generator's behavior scan is restricted to the *current* compilation (was walking referenced assemblies via `GetAllTypes`). Core's opt-in addon behaviors (`MutexPipelineBehavior<,>`, `RetryPipelineBehavior<,>`, `CircuitBreakerPipelineBehavior<,>`, `NoRestartPublishBehavior<>`) are still registered only by the explicit `AddMutex` / `AddRetry` / `AddCircuitBreaker` / `AddNoRestart` calls. Core's own compilation short-circuits generation entirely.

### Bug Fixes

- **SQL Server push setup stall is now cancellable** — `SqlServerNotificationTransport.PublishAsync` and `ListenAsync` now await the cached `_setup.Value` via `Task.WaitAsync(ct)` instead of a raw `await`. A stalled broker setup (e.g., schema lock contention on a busy SQL Server) no longer blocks every caller indefinitely — each caller's `CancellationToken` bails out of the wait without invalidating the cached setup task. The next caller with a live token re-awaits and proceeds. This closes the class of intermittent `"Test execution timed out after 30000 milliseconds"` failures in `SqlServerDatabasePushIntegrationTests` under heavy CI contention.
- **Race in `ServerTaskLoop.Signal` fixed** — `Signal()` had a check-then-act TOCTOU on its `SemaphoreSlim(0, 1)`: two threads could both pass `CurrentCount == 0` and both call `Release()`, second throwing `SemaphoreFullException`. Surfaced under dispatcher-mode contention (many workers calling `SignalJobFinalized` concurrently as batches flush) as `"Adding the specified count to the semaphore would cause it to exceed its maximum count"` and cascading downstream failures in the affected task loop. Fixed with a lock around the check-and-release — same pattern `WarpDispatcher.SignalAll` already used. Regression test runs 32 threads × 500 calls concurrently and asserts no exception.

### Test Suite Improvements

- **`TimedFact` default 30s → 10s** — Individual tests should finish in seconds; the 30s default was a band-aid for overly generous inner waits and could hide real hangs. Tests exercising deliberately slow behaviour (retry chains, multi-job integration workloads, two-server orchestration) opt in explicitly with `[TimedFact(N_000)]`. Twenty-three inner-wait timeouts (retry / cancellation / batch / continuation tests) were tightened from 15–30s to 5–10s to match actual runtime, with comfortable headroom for CI jitter.
- **Durability tests for "no job left unprocessed"** — Added three integration tests covering the core recovery guarantees that had no prior coverage:
  - `DispatcherShutdownIntegrationTests.GivenWorkInProgress_WhenServerReplaced_ThenAllJobsEventuallyComplete` — pod-rolling-restart scenario. Server A is disposed mid-flight, server B takes over the same queue; every enqueued job must reach `Completed` via whichever recovery path fires (`UnclaimUndelivered`, channel drain, or `StaleJobRecovery`).
  - `PushFailurePollingBackstopTests.GivenPushEnabledButTransportBroken_WhenJobEnqueued_ThenPollingStillPicksItUp` — proves that when the notification transport is completely broken (both `PublishAsync` and `ListenAsync` throw), polling still delivers the job within a small multiple of `PollingInterval`. Protects the "polling is the correctness backstop for push" invariant.
  - `ListenerReconnectDrainTests.GivenListenerAlwaysFails_WhenJobEnqueued_ThenReconnectDrainStillDelivers` — proves that `NotificationListenerTask.DrainSignals` fires on every reconnect iteration, waking the dispatcher even while the listener connection is permanently down. Jobs enqueued during the listener's offline window are not stranded.
- **`WorkerHostMode` lifecycle smoke tests deflaked** — two `*_CompletesLifecycleWithoutThrowing` tests were occasionally hitting the `TimedFact` budget on SQL Server CI under shared-container contention. Pre-cancel the token passed to `StartAsync` / `StopAsync` so each `BackgroundService.ExecuteAsync` short-circuits on its first `stoppingToken` check — DI wiring + constructors are still exercised, just without the polling loop. Local SQL Server: 360ms → 16ms.
- **SQL Server integration test deflakes** — two test-setup artifacts that surfaced as ~25–50% flake rates on shared SQL Server CI runners. (1) Per-test-server SqlConnection pool isolation: each `WarpTestServer` now gets a unique `Application Name` (which Microsoft.Data.SqlClient includes in the pool key) so a disposed server's cancel-poisoned connections never reach the replacement server's pool — this mirrors production pod-restart, where new process = new pool. Skipped on Npgsql to avoid blowing past `max_connections=100`. (2) The auto `CounterAggregator` 5s sweep was racing test assertions that read `Counter` rows directly; `CounterAggregationInterval` is now `null` in test defaults — every test that needs aggregation already triggers it explicitly via `TestTasks.CreateCounterAggregator`.
- **Full suite runtime** — now **~1m 30s** for 1,024 tests (was ~2m 40s for 947 in 0.8.0), down primarily from the inner-wait tightenings and the shorter `TimedFact` default.

### Migration

Breaking release because of both the rename and the removal of reflection-based registration helpers.

- **Switch to `Moberg.Warp.*` packages** — `Moberg.Jobly.Core` → `Moberg.Warp.Core`, `Moberg.Jobly.UI` → `Moberg.Warp.UI`, `Moberg.Jobly.Worker` → `Moberg.Warp.Worker`, `Moberg.Jobly.Provider.PostgreSql` → `Moberg.Warp.Provider.PostgreSql`, `Moberg.Jobly.Provider.SqlServer` → `Moberg.Warp.Provider.SqlServer`. The old IDs are deprecated on nuget.org but remain restorable.
- **Update namespaces, types, and method calls** — `Jobly.*` → `Warp.*` across all `using` directives and types. `AddJobly` → `AddWarp`, `IJoblyLockProvider` → `IWarpLockProvider`, `IJoblyCredentialValidator` → `IWarpCredentialValidator`, etc. A solution-wide find/replace of `Jobly` → `Warp` (case-sensitive) plus `jobly` → `warp` (lowercase, for env vars / strings) covers it.
- **Database schema** — default schema is now `"warp"` instead of `"jobly"`. Existing deployments must either rename the schema (`ALTER SCHEMA jobly RENAME TO warp;` on PostgreSQL; equivalent on SQL Server) or set `options.Schema = "jobly"` explicitly to keep the old name.
- **Dashboard URL** — `/jobly` → `/warp`. Update any reverse proxy / ingress rules and bookmarked links.
- **Drop the reflection calls** — if your `Program.cs` or test setup calls any of these, delete them:
  ```csharp
  services.AddHandlers(assembly);
  services.AddJobHandlers(assembly);
  services.AddMediatorHandlers(assembly);
  services.AddPipelineBehaviors(assembly);
  ```
  `AddWarp` replaces all of them for consumers that go through the normal DI path.
- **Test harnesses that build `ServiceCollection` manually** — if you construct an `IServiceCollection` directly (e.g. a unit test that doesn't go through `AddWarp`), call `services.AddWarpMediator()` from the generated `Warp.Core.Handlers.Generated` namespace. It stays public as an escape hatch and is idempotent with `AddWarp`.
- **Shared-handler assemblies need the analyzer** — if handlers live in a library that doesn't already reference `Moberg.Warp.Core`, add the source generator as an analyzer so its `[ModuleInitializer]` fires on load:
  ```xml
  <ProjectReference Include="path/to/Warp.SourceGenerator.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  ```
  In practice most consumers already pick this up transitively from `Moberg.Warp.Core`.

---

## 0.9.1

*2026-04-21*

### Bug Fixes

- **Docs site build** — `website/docs/features/db-push.md` was referenced from the 0.9.0 release notes but never added, breaking the Docusaurus production build with `onBrokenLinks: 'throw'`. The page is now present and mirrors the DB Push section of the README.

### Maintenance

- **Dashboard UI dependencies** — `npm audit fix` in `src/ui` patches `vite`, `axios`, `hono`, `@hono/node-server`, and `follow-redirects` (5 advisories, 1 high + 4 moderate). No API-surface changes; dashboard bundle hashes change because Vite re-bundles with updated transitive deps.
- **Docs site dependencies** — Docusaurus 3.9.2 → 3.10.0, added `@docusaurus/faster` (required by 3.10 with `future.v4`), and pinned `serialize-javascript ^7.0.5` via `overrides` to close [GHSA-qj8w-gfj5-8c6v](https://github.com/advisories/GHSA-qj8w-gfj5-8c6v) — the build-chain DoS that Docusaurus's bundler transitively pulled in. `npm audit` now reports 0 vulnerabilities on both frontends.

---

## 0.9.0

*2026-04-21*

### New Features

- **Database Push** — Opt-in push notifications replace polling wake-up for the dispatcher, `MessageRoutingTask`, and `OrchestrationTask`. Uses PostgreSQL `LISTEN`/`NOTIFY` or SQL Server Service Broker natively. Enable via `opt.UseDatabasePush()` inside the `AddWarp` / `AddWarpWorker` lambda. Dispatcher pickup drops from ~500ms to &lt;50ms; burst-and-idle workloads roughly halve wall-clock time. Idle deployments see ~16% fewer SELECTs (empty `FOR UPDATE SKIP LOCKED` fetches during idle go away). Worker-fetch push only wires when `UseDispatcher = true` — individual-worker mode keeps polling to avoid thundering-herd. Zero overhead if you don't opt in. See [DB Push](/docs/features/db-push).
- **`State.Scheduled`** — Future-dated jobs (`Schedule(job, at)`) now land in `State.Scheduled` instead of `State.Enqueued` with a future `ScheduleTime`. `ScheduledJobActivationTask` flips them to `Enqueued` when due and fires a `JobEnqueued` push. Cleans up the worker fetch predicate to a pure `CurrentState = Enqueued` check. Pre-upgrade rows still execute correctly thanks to a defensive `ScheduleTime <= now` filter.
- **Per-database Provider Packages** — Provider-specific code moves out of `Warp.Core` / `Warp.Worker` into two new NuGet packages: `Moberg.Warp.Provider.PostgreSql` and `Moberg.Warp.Provider.SqlServer`. Install the one that matches your database and opt in via `opt.UsePostgreSql()` / `opt.UseSqlServer()` inside the registration lambda. Core now stays fully provider-agnostic — no `Npgsql` or `Microsoft.Data.SqlClient` references.
- **Builder-based DI API** — `AddWarp<TContext>(opt => ...)` / `AddWarpWorker<TContext>(opt => ...)` take a single lambda over `IWarpBuilder<TContext>`. Config fields live on the builder directly (inherits `WarpConfiguration`); addons chain as extension methods (`opt.AddRetry()`, `opt.AddMutex()`, `opt.AddCircuitBreaker()`, `opt.AddNoRestart()`, `opt.UseDatabasePush()`).

### Improvements

- **Server-task architecture refactor (`IServerTask`)** — Every background task (`Heartbeat`, `ServerCleanup`, `StaleJobRecovery`, `CounterAggregator`, `ExpirationCleanup`, `RecurringJobScheduler`, `ScheduledJobActivation`, `Orchestrator`, `MessageRouter`) is now a plain DI-registered `IServerTask` service driven by a single `ServerTaskHost<TContext>`. Previously each task was a `BackgroundService` subclass of `ServerTaskBase` — the split separates domain logic from hosting mechanics. Task inner methods that were `public static` for test access are now `internal` instance methods, closing a class of lock-bypass bugs where tests and operators could accidentally invoke work outside the distributed lock.
- **Disable cleanup tasks at the config level** — `CounterAggregationInterval`, `ServerCleanupInterval`, `StaleJobRecoveryInterval`, `ExpirationCleanupInterval`, and `RecurringJobSchedulerInterval` are now `TimeSpan?`. Set any to `null` and the host won't auto-run that task's loop. Useful for multi-tenant setups where you want only one server running cleanup.
- **Signal plumbing consolidated** — `Orchestrator` and `MessageRouter` wake on push events via a single `ServerTaskSignals<TContext>` singleton with named `SignalJobFinalized` / `SignalMessageEnqueued` methods. Tasks declare their subscriptions via `IServerTask.Signals`. Replaces the old static `_instances` lists. No user-visible behaviour change.
- **Heartbeat no longer writes a `ServerLog` row per run** — under the old `ServerTaskBase` default, every server wrote a heartbeat success row every 3s. Now explicit per task via `LogOnSuccess`; heartbeat opts out. Failed heartbeats still log.
- **Faster CI builds** — Test workflow builds only `tests/Warp.Tests/Warp.Tests.csproj` instead of the full solution. Benchmarks, mutation tests, and demo apps no longer built in the test job; they come in transitively only where tests reference them.
- **Atomic-claim fetch** — Worker and dispatcher fetch are now `UPDATE ... RETURNING` (PG) / `UPDATE ... OUTPUT INSERTED.*` (SQL Server) via new `IWarpSqlQueries<TContext>` implementations in the provider packages. Closes the SELECT→UPDATE race window that produced rare double-claims under concurrent-worker load. The old regex-based `RowLockInterceptor` is retired.
- **Shutdown safety** — Three races that could leave jobs as `State=Processing` orphans on shutdown are fixed: `WarpDispatcher` un-claims rows it fetched but didn't deliver; `WarpDispatcherWorker` drains its channel fully before exiting; post-handler bookkeeping uses `CancellationToken.None` so a job whose handler already ran can't be abandoned mid-finalize.
- **Retry / CircuitBreaker respect `State.Scheduled`** — Delayed retries and circuit-breaker reschedules land in `State.Scheduled` when the target time is in the future. New `JobOutcome.RescheduledState(scheduleTime, now)` helper is shared by both pipeline behaviors. No change for immediate retries.
- **Worker host split** — `WarpWorkerSetup` is replaced by three DI-registered `IHostedService`s: `WarpServerRegistration`, `WarpDispatcherHost`, `WarpSingleWorkerHost`. Each mode no-ops when the other is selected via `UseDispatcher`. State flows via a new `ServerRegistrationState` singleton instead of re-querying.
- **Source layout** — Libraries under `src/core/`, providers under `src/core/providers/`, tests in `src/tests/`, demo apps in `src/demo/`. `Directory.Build.props` scoped to match.

### Bug Fixes

- **Queue-name encoding collision (SQL Server)** — `JobHelper` now rejects queue names containing the unit-separator (`\x1f`) that SQL Server's `STRING_SPLIT` uses internally for encoding. Previously a job published to a `\x1f`-containing queue could be delivered to the wrong worker group.

### Migration

Breaking release because of the provider package split and the DI lambda API.

- **Install a provider NuGet**: add `Moberg.Warp.Provider.PostgreSql` or `Moberg.Warp.Provider.SqlServer` alongside `Moberg.Warp.Core`. The provider package registers the row-lock / atomic-claim queries, the exception classifier, and the notification-transport factory — all of which used to live in Core.
- **Wrap registration in a lambda + call the provider**:
  ```csharp
  // before
  services.AddWarp<MyContext>();
  services.AddWarpDatabasePush<MyContext>();   // if using push

  // after
  services.AddWarp<MyContext>(opt =>
  {
      opt.UsePostgreSql();                      // or UseSqlServer()
      opt.UseDatabasePush();                    // if using push, now chains on the builder
  });
  ```
- **`AddWarpDatabasePush<TContext>()` removed** — call `opt.UseDatabasePush()` on the builder instead. Must be after `UsePostgreSql` / `UseSqlServer`.
- **`State.Scheduled` is new** — Future-dated jobs existing from a previous version still execute correctly (worker fetch has a defensive `ScheduleTime <= now` predicate) but won't show in the dashboard's Scheduled list until their time arrives.
- **Retry / CircuitBreaker reschedules land in `State.Scheduled` when delayed** — dashboard filters and any external tooling that queried `Enqueued + future ScheduleTime` should now also look at `Scheduled`.

---

## 0.8.0

*2026-04-19*

### New Features

- **Exponential Polling Backoff** — Workers and the batch-fetch dispatcher now back off geometrically when queues are idle, reducing database load during quiet periods. Configure via `MaxPollingInterval` (default `30s`, ceiling) and `PollingIntervalFactor` (default `2.0`, multiplier). `PollingInterval` becomes the floor. On any processed job, the delay resets to the floor instantly, so throughput under load is unchanged. Paused workers stay at the floor (no compounding while paused). Available on both top-level `WarpWorkerConfiguration` and per-group `WorkerGroupConfiguration`. Set `PollingIntervalFactor = 1.0` to disable backoff. See [Operations → Configuration → Exponential Polling Backoff](/docs/operations/configuration#exponential-polling-backoff).
- **Retry Jitter** — New `JitterFactor` option on `RetryOptions` applies multiplicative random jitter to each computed retry delay: `delay * (1 + JitterFactor * rand(-1, 1))`. Clamped to `[0, 1]`. Global only — no per-job override. Defaults to `0.0` (no jitter) so existing behavior is unchanged. Use to spread retry attempts and avoid thundering herds when many jobs fail at once (e.g. downstream outage). The actual jittered `ScheduleTime` is recorded in the `Requeued` JobLog entry so operators can diagnose from the dashboard.
- **NoRestart (stale-recovery opt-out)** — New addon `AddWarpNoRestart()` lets specific job types stay `Failed` on worker crash instead of being auto-requeued. Apply with `[NoRestart]` / `[Restart]` attributes on the job class (inherits through the class hierarchy), `.WithRestart(bool)` per-enqueue, or flip the global default with `RestartStaleJobsByDefault = false`. Override chain: per-publish > attribute > global. For non-idempotent work (payments, emails, webhooks). See [NoRestart](/docs/features/no-restart).
- **Circuit Breaker** — New addon `AddWarpCircuitBreaker<TContext>()` stops hammering a failing downstream when failures cross a threshold. Opens after `Threshold` consecutive failures, stays open for `Duration`, then transitions to a **half-open state with an atomic probe gate** — exactly one worker probes while others reschedule, preventing thundering herd on recovery. Customise per-handler via `[CircuitBreaker(Group = "...", Threshold = N)]`. Adds a `CircuitBreakerState` entity to your DbContext (migration required). See [Circuit Breaker](/docs/features/circuit-breaker).
- **Batched Completions (Dispatcher Mode)** — When `UseDispatcher = true`, each worker now buffers job completions in memory and commits them as a single multi-row transaction, collapsing N per-job commits into one. Tune via `CompletionBatchSize` (default `50`) and `CompletionFlushInterval` (default `100ms`); set `CompletionBatchSize = 1` to opt out. Poison-entry isolation: a single bad row in a batch of 50 is dropped via recursive split; the other 49 still commit. SIGTERM mid-flush is safe — `FlushAsync` commits to completion using `CancellationToken.None` internally. Trade-off is at-least-once semantics; pair with `[NoRestart]` for non-idempotent handlers. See [Batched Completions](/docs/features/batched-completions).
- **Configurable Log Flush Interval** — New `LogFlushInterval` on `WarpWorkerConfiguration` (default `1s`) controls how often the job monitor drains handler `ILogger` output into the JobLog table. Lower values surface dashboard logs faster at the cost of more DB writes.

### Improvements

- **Resilient worker/dispatcher exception handling** — `WarpWorker` now catches transient exceptions in its poll loop (matching the dispatcher), so a single DB hiccup or handler pipeline fault no longer silently terminates the BackgroundService. The exception path uses a fixed floor delay instead of compounding the polling backoff, so jobs resume within `PollingInterval` of recovery instead of sitting at `MaxPollingInterval` for 30s.
- **`[NoRestart]` and `[Restart]` attributes are inherited** — Declare the policy on a base class (e.g. `PaymentJobBase`) and every derived concrete job inherits it. A derived class with its own attribute overrides the base — closest direct declaration wins.
- **Circuit breaker exception handling narrowed** — The `DbUpdateException` catch in `CircuitBreakerStore.RecordFailureAsync` now only suppresses unique-constraint violations (Npgsql `23505`, SqlClient `2627`/`2601`). CHECK, FK, and column-length violations propagate instead of being silently swallowed.
- **Test suite 48% faster, flake-free** — Disabled idle-polling backoff inside the test server, tuned `StaleJobRecoveryInterval` for tests only, made `LogFlushInterval` configurable, and bumped the `TimedFact` default from 10s to 30s. Full suite (947 tests) runs in ~2m 39s (was ~5m 05s). Eliminated the latent `TimedFact`/`WaitForJobState` timeout-mismatch class of flakes.

### Bug Fixes

- **Dispatcher SIGTERM completion-loss** — Pre-fix, `CompletionBatch.FlushAsync` drained its buffer before observing cancellation, and a shutdown mid-flush silently dropped the drained batch. Now commits with `CancellationToken.None` internally.
- **Circuit breaker thundering herd on half-open** — Without the new HalfOpen CAS, every worker polling when `OpenUntil` lapsed fired a concurrent probe against the recovering downstream. Fix guarantees exactly one probe fires per recovery window.
- **Retry jitter `ScheduleTime` not logged** — The `Requeued` JobLog entry now includes `(next attempt scheduled: <ISO timestamp>)` so operators can see the actual delay jitter applied.
- **MultiServer cross-test flakiness** — A too-aggressive `StaleJobRecoveryInterval` in the test fixture raced worker keep-alive refreshes under two-server SQL Server load, producing sporadic `DbUpdateConcurrencyException`.

### Migration

- **Circuit Breaker migration** — If you register `AddWarpCircuitBreaker<TContext>()`, a new `CircuitBreakerState` entity is added to your DbContext. Run an EF Core migration to create the table (`warp.circuit_breaker_state` under default schema + snake_case naming).
- **`CompletionBatch.FlushAsync` parameter removal** — If you were calling `CompletionBatch.FlushAsync(CancellationToken)` directly (rare — it's internal to `Warp.Worker`), the parameter has been removed. The method now always commits to completion.
- **`[NoRestart]` / `[Restart]` now inherit** — Behaviour change: a base class decorated with `[NoRestart]` now affects every derived concrete job. If you relied on the pre-release `Inherited = false` behaviour, add `[Restart]` on the specific derived types you want to opt back in.
- **`StaleJobRecoveryTask.RequeueStaleJobs` removed** — Replaced by `RecoverStaleJobs` returning `StaleJobRecoveryResult` (includes `Requeued`, `Failed`, `Deleted` counts). No `[Obsolete]` bridge; callers must migrate to the new signature.

---

## 0.7.0

*2026-04-17*

### New Features

- **Stream Requests** — New `IStreamRequest<TResponse>` pattern for lazy, item-by-item streaming via `IAsyncEnumerable<TResponse>`. Extends `IRequest<IAsyncEnumerable<TResponse>>` to preserve the unified type hierarchy — `IPipelineBehavior` applies automatically at the request level. New `IStreamPipelineBehavior<TRequest, TResponse>` wraps the actual enumeration for per-item concerns (timing, transforms). Resolved via `IMediator.CreateStream()`. Source generator provides zero-allocation dispatch.
- **Addon Architecture** — New `Outcome` on `IJobContext` (formerly `FailureOutcome`) lets pipeline behaviors control what happens on both success and failure. The worker is a generic state machine that applies the pipeline's decision. Combined with typed metadata and publish pipeline behaviors, this enables building composable addons (retry, mutex, dead letter queue, circuit breaker) entirely on top of Warp's public API. See [Building Addons](https://github.com/moberghr/warp/blob/main/docs/guides/building-addons.md).
- **Retry Addon** — Retry logic extracted from the worker into an opt-in module at `Warp.Core.Retry`. Declare retry policy with `[Retry(3)]` on either the handler or the job class, override per-enqueue with `new JobParameters().WithRetry(maxRetries: 5)`, or set global defaults via `services.AddWarpRetry(o => { o.MaxRetries = 3; o.Delays = [15, 60, 300]; })`. Priority: per-enqueue metadata > handler attribute > job attribute > global options.
- **Mutex Addon** — Mutex extracted from the worker hot path into an opt-in module at `Warp.Core.Mutex`. Register via `services.AddWarpMutex()`. Set keys with `new JobParameters().WithMutex("payment:123")` or `[Mutex("payment-processing")]` on the job class. Uses the new `IWarpLockProvider` abstraction for distributed locking.
- **Typed Metadata** — Access job metadata through strongly-typed interfaces. Define an interface extending `IJobMetadata`, and read it in handlers via `ctx.GetMetadata<IMyMetadata>()` or configure it at publish time with `new JobParameters().Configure<IMyMetadata>(m => m.CustomerName = "John")`. The source generator produces dictionary-backed implementations. `MetadataSerializer` uses native JSON deserialization for round-trip fidelity (integers stay as `long`, arrays as `List<object>`).
- **Recurring Job Enable/Disable** — Disable a recurring job to temporarily stop it from creating new jobs. The scheduler still fires on schedule but records a "Skipped" entry in the execution history. Re-enabling resumes from the next natural cron occurrence with no catchup burst. API: `POST /api/recurring/{id}/enable|disable`. Dashboard shows Enabled/Disabled badges and Skipped entries in history.
- **Worker Scope Isolation** — Worker and handler now use separate DI scopes. The handler's DbContext lives in its own scope — on failure, the scope is disposed and tracked entities are discarded. No partial handler work leaks into the worker's save. On success, handler changes are committed first (outbox pattern), then Warp state.
- **Extensible Dashboard UI** — New `IWarpUIExtension` interface lets external NuGet packages extend the dashboard without forking. Extensions ship an ES-module as an embedded resource, served at `/warp/_ext/{name}/`. The SPA dynamically imports each module and calls `install(warp)`. Extensions target `data-warp-slot` elements with `mount` / `append` / `insertBefore` / `insertAfter` operations, or register whole new pages via `addPage()`. React, ReactDOM, Axios, and shadcn components are exposed on `window.Warp` so extensions don't bundle them. The built-in `RetryDashboardExtension` is the reference implementation — renders a retry progress card with attempts/max and next-delay info on the job detail page.

### Improvements

- **Handler Registration Split** — `AddHandlers(assembly)` replaces the old `AddJobHandlers`. New granular methods: `AddJobHandlers` (job + message handlers only), `AddMediatorHandlers` (request + stream handlers only). `AddHandlers` calls both.
- **Dispatcher Split** — `JobDispatcher` (worker job execution) and `MediatorDispatcher` (in-memory request/stream dispatch) are now separate classes with independent method caches.
- **xUnit v3 + Microsoft Testing Platform** — Test suite migrated to xUnit v3 with `UseMicrosoftTestingPlatformRunner`. New `[TimedFact]` / `[TimedTheory]` attributes enforce a 10-second default timeout per test, surfacing deadlocks and hangs globally.
- **Server Memory Benchmarks** — New benchmark project at `src/benchmarks/Warp.ServerBenchmarks/` with four benchmarks (`ScopeMemoryBenchmark`, `WorkerMemoryBenchmark`, `ServerMemoryBenchmark`, `MemoryStressTest`) and a custom `TotalAllocatedDiagnoser` that tracks allocations across all threads. Baseline: ~50 KB per job regardless of scale; 100K-job stress test shows 0.3 MB retained growth (no leak) at 420–496 jobs/sec steady throughput. Documented in [Operations → Benchmarks](/docs/operations/benchmarks).
- **Mutation Testing** — New `Warp.Tests.Mutation` project with an in-memory SQLite fixture runs 293 tests in ~10 seconds, enabling a full Core mutation run in ~30 minutes via `dotnet-stryker`. Baseline scores: **Core 99.60%** (743 killed / 3 survived), Worker 51.53%. Fixed a `RecurringJobPublisher` race condition surfaced during mutation analysis — `AddOrUpdateRecurringJob` now uses `IWarpLockProvider` to prevent duplicate inserts on concurrent calls.
- **.slnx Solution Format** — Migrated from `src/Warp.sln` to `src/Warp.slnx` (XML-based solution format).

### Bug Fixes

- **Recurring job race on concurrent update** — `RecurringJobPublisher.AddOrUpdateRecurringJob` could insert duplicate rows when called concurrently with the same name. Now uses `IWarpLockProvider` for exclusive access during the upsert.
- **Trace page group node highlighting** — Fixed group node highlighting and edge behavior in the trace visualization page.

### Migration

This is a large release with several breaking changes. Plan the upgrade accordingly.

- **Retry is opt-in** — Add `services.AddWarpRetry()` to enable retries. Without it, failed jobs go directly to `Failed`. Replace the removed `maxRetries` publisher overloads and `WarpConfiguration.RetryCount` with `[Retry(n)]` attributes, `new JobParameters().WithRetry(n)`, or the global options callback.
- **Mutex is opt-in** — Add `services.AddWarpMutex()` to enable mutex enforcement. The `JobParameters.Mutex` property is removed — use `.WithMutex("key")` or `[Mutex("key")]` instead. The `ConcurrencyKey` column on the `Job` entity is removed (keys now live in metadata).
- **Typed metadata API** — `IJobContext<T>` / `JobContext<T>` are removed. Read typed metadata via `ctx.GetMetadata<IMyMetadata>()` and configure at publish via `new JobParameters().Configure<IMyMetadata>(m => ...)`.
- **Reduced public surface** — `JobHelper`, `JobDispatcher`, `MetadataSerializer`, and EF interceptors are now `internal`. The Retry and Mutex addons demonstrate that everything needed to build addons is available through the public API — no `InternalsVisibleTo` needed.
- **Database migration required** — New `DisabledAt` column on `RecurringJob`, `Skipped` column on `RecurringJobLog`, `ConcurrencyKey` dropped from `Job`. Run an EF Core migration after upgrading.
- **Solution file renamed** — Update build scripts and IDE shortcuts from `Warp.sln` to `Warp.slnx`.

### Stats

- ~770 tests (PostgreSQL + SQL Server) + 293 SQLite mutation tests
- Core mutation score: 99.60% (746 mutants, 743 killed)

---

## 0.6.1

*2026-04-13*

### Bug Fixes

- **Scoped service resolution in lock provider** — `IDistributedLockProvider` singleton factory resolved `DbContextOptions<TContext>` from the root provider, but `AddDbContext` registers it as scoped. This threw `InvalidOperationException` when scope validation is enabled (e.g. `WebApplication.CreateBuilder()` in Development). Fixed by creating a scope inside the factory.

### Code Quality

- **Fix all 401 build warnings** — Zero warnings across the entire solution. Fixes include: regex DoS hardening (NonBacktracking), collection expression simplification, constructor formatting, CancellationToken propagation, string.Equals usage, and async call consistency. All rule suppressions via `.editorconfig` — no `#pragma` or `[SuppressMessage]` attributes.

---

## 0.6.0

*2026-04-12*

### New Features

- **OpenTelemetry Distributed Tracing** — Every job execution creates a `System.Diagnostics.Activity` with W3C-format TraceId, SpanId, and ParentSpanId. Trace context is automatically propagated through job chains: when a handler enqueues a child job, the child's `ParentSpanId` links back to the handler's span. Message routing and batch creation also propagate span context. New `ParentSpanId` column on the Job entity stores the spawner's span ID.
- **Span Attributes** — Job execution spans include OTel semantic convention tags (`messaging.system`, `messaging.destination.name`, `messaging.operation.name`, `messaging.message.id`) and Warp-specific tags (`warp.job.type`, `warp.job.kind`, `warp.job.status`, `warp.job.duration_ms`, `warp.job.retry_count`). Failed spans are marked with `ActivityStatusCode.Error`.
- **Span Events** — Key lifecycle moments recorded as events on the span: `warp.job.completed`, `warp.job.failed` (with exception info), `warp.job.retried` (with retry/max counts), `warp.job.cancelled`.
- **OTel Metrics** — Four `System.Diagnostics.Metrics` instruments via a `Meter` named `"Warp"`: `warp.job.duration` (histogram, ms), `warp.job.active` (up-down counter), `warp.job.completed` (counter with status tag), `warp.job.enqueued` (counter with kind tag). All tagged by queue and type for filtering.
- **Automatic Log Correlation** — `AddWarpWorker` configures `ActivityTrackingOptions` so TraceId, SpanId, and ParentId appear in log output by default. No additional configuration needed.

### Integration

All features are on by default with zero configuration. To export to OTel backends:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Warp"))
    .WithMetrics(m => m.AddMeter("Warp"));
```

### Migration

This release adds a new nullable `ParentSpanId` column to the Job table. Run an EF Core migration after upgrading.

### Bug Fixes

- **Distributed lock credential stripping** — Connection string resolution now reads from `DbContextOptions` RelationalOptionsExtension instead of `Database.GetConnectionString()`, which strips passwords via Npgsql `PersistSecurityInfo=false`. Also handles `NpgsqlDataSource` configurations.
- **Server status indicators** — Dashboard servers page now shows heartbeat-based status dots: green (active), red (stale >30s), amber (paused). "Inactive" badge shown when heartbeat is stale.

### Stats

- 658 tests (310 PostgreSQL + 310 SQL Server + 38 unit)

---

## 0.5.0

*2026-04-09*

### New Features

- **Job Metadata** — Attach key-value metadata to jobs at publish time via `JobParameters.Metadata`. Metadata is inherited by child jobs, accessible in handlers via `IJobContext`, and visible in the dashboard. New `IPublishPipelineBehavior<T>` interface for cross-cutting metadata (e.g., adding tenant ID to every job automatically).
- **Pause / Resume** — Pause and resume job processing at the server or worker group level via dashboard or API. Paused workers stop picking up new jobs; in-progress jobs continue to completion.
- **Real-time Handler Logs** — Handler `ILogger` output is now flushed to the database every ~1 second during execution, instead of only after the handler completes. Logs are visible in the dashboard while the job is still processing.
- **Multi-server Integration Tests** — 16 new tests (8 per database) verify distributed coordination: row locks, advisory locks, orchestration, message routing, and mutex enforcement across two independent servers sharing one database.
- **Deterministic Query Ordering** — Job and message fetch queries now use explicit ordering by queue and schedule time, ensuring predictable behavior in multi-server deployments.
- **Naming Convention Support** — Entity configurations respect EF Core naming conventions (e.g., `UseSnakeCaseNamingConvention()`). All Warp tables default to the `warp` schema, configurable via `WarpConfiguration.Schema`.
- **Configurable Handler Logging** — `EnableHandlerLogging` option (default true) to suppress handler `ILogger` output from the JobLog table when not needed. Lifecycle events are always recorded.
- **AI-friendly Documentation** — Added `llms.txt` and `llms-full.txt` for LLM/agent consumption, following the llms.txt convention.

### Improvements

- Sidebar reorganized into logical groups: Patterns, Features, Operations, Dashboard
- Dashboard shows metadata alongside job payload as formatted JSON
- NuGet badges added to README
- Deterministic query ordering for predictable multi-server behavior

### Stats

- 632 tests (316 PostgreSQL + 316 SQL Server)

---

## 0.4.0

*2026-04-08*

### New Features

- **Source Generator** — Zero-allocation mediator and worker dispatch via compile-time source generation. Replaces runtime reflection in `JobDispatcher` for handler discovery and execution.

### Links

- [GitHub Release](https://github.com/moberghr/warp/releases/tag/0.4.0)

---

## 0.3.0

*2026-04-07*

### New Features

- Initial public release with core job processing, message queue, in-memory mediator, dashboard, recurring jobs, batches, cancellation, mutex, crash recovery, and tracing.

### Links

- [GitHub Release](https://github.com/moberghr/warp/releases/tag/0.3.0)
