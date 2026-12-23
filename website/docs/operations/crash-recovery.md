---
sidebar_position: 2
---

# Crash Recovery

Warp uses a **sliding invisibility timeout** to detect and recover from worker/server crashes.

## How It Works

1. When a worker picks up a job, it sets `LastKeepAlive = now` on the job row.
2. During execution, the worker group's `RunningJobMonitor` refreshes `LastKeepAlive` every `CancellationCheckInterval` (default 5 seconds).
3. If the worker crashes, the keep-alive stops. After 5 minutes, the job's `LastKeepAlive` becomes stale.
4. The health manager detects stale jobs and requeues them automatically.

## Key Properties

- **Per-job detection**: Unlike server-level heartbeats, this detects individual worker crashes within a live server.
- **No lost retries**: Crash requeues do NOT count against `MaxRetries`. The job didn't fail — the server died.
- **Long-running jobs are safe**: The keep-alive refreshes continuously, so a job running for hours won't be falsely requeued.
- **Concurrent safety**: Row locking prevents multiple health managers from double-requeuing the same job.
- **A handler that outlived its claim is stopped**: a worker that is alive but missed its keep-alives (a long pause, a lost connection) can have its job requeued and claimed by another worker while its handler still runs. Its next keep-alive finds the row no longer its own and cancels the handler's `CancellationToken`; the attempt ends without writing anything, since the job now belongs to the other run. A handler that ignores its token runs to its end, and then writes nothing either. This is best effort: if the takeover is noticed only after the worker has checked, the attempt's write is sent and refused, as before, and cannot touch the new run's job. Its writes were refused before too: what is new is that the handler stops. This holds also when the job is claimed again by the same worker group: the old run is stopped and the new one keeps running.
- **A pending cancel or delete is settled, not requeued**: a stale job that an operator had asked to stop ends `Failed` (a cancel, counted under `stats:failed-cancelled`) or `Deleted` (a delete). See [Job Cancellation](/docs/features/cancellation).
- **A short database outage does not send finished jobs to recovery**: when the write that records a job's ending fails because the database cannot be reached (a dropped connection, a command timeout, a deadlock), the worker retries it, with a backoff that grows to 2 seconds, for as long as the job is still its own: until half of `InvisibilityTimeout` after the job's last keep-alive (2.5 minutes by default). A job left `Processing` is one whose write failed for that long, or for more than 5 seconds while its server was stopping. When only the reply to a commit was lost, the retry finds the job already written and leaves it as it is: the job ends once. Recovery then takes it as described here.
- **A job that never started is not left for recovery**: when a server stops after a worker took a job but before its handler started, the worker puts it back to `Enqueued` at once, counted nowhere, so a [NoRestart](../features/no-restart.md#a-job-that-never-started) job is not failed for a run that never happened. Recovery takes it only if that write fails.
- **A server that stops during a claim keeps track of every job the claim took.** The stop ends the claim only while it is still connecting, or between two queues, and then the claim returns the jobs it has taken so far. A claim statement that has started runs to its end. In dispatcher mode, jobs not yet handed to a worker go back to `Enqueued`, unless another run already holds them, and the workers of their queues are woken. In single-worker mode the claimed job runs.
- **A job is recovered a bounded number of times**: after `MaxJobRecoveries` requeues (default 3) the next lost run ends the job `Failed`. See [Recovery limit](#recovery-limit).
- **A recovered Skip-mode mutex job waits for its key**: the lost run's database session may still hold its `[Mutex]` or `[Semaphore]` key, so the recovered attempt is rescheduled every 30 seconds instead of being deleted, for up to `InvisibilityTimeout × MaxJobRecoveries`, then ends `Failed` (`RecoveryLimitReached`). See [After crash recovery](../features/mutex.md#after-crash-recovery).
- **Recovered jobs are picked up immediately**: a requeue announces itself like any other enqueue, so a worker is woken as soon as the recovery transaction commits rather than waiting out its polling backoff (up to `MaxPollingInterval`, which `UseDatabasePush()` raises to 5 minutes).

## Configuration

```csharp
builder.Services.AddWarpServer<AppDbContext>(options =>
{
    // How long before a stale job is requeued (default: 5 minutes)
    options.InvisibilityTimeout = TimeSpan.FromMinutes(5);

    // How many times recovery may requeue one job (default: 3; null = no limit)
    options.MaxJobRecoveries = 3;

    // Server heartbeat timeout (default: 5 minutes)
    options.HealthCheckTimeout = TimeSpan.FromMinutes(5);

    // How often health checks run (default: 5 seconds)
    options.HealthCheckInterval = TimeSpan.FromSeconds(5);
});
```

## Recovery limit

A job that takes its process down each time it runs would otherwise be requeued and run again for good, and each run would stop the other jobs of that process with it. `MaxJobRecoveries` (on `WarpServerConfiguration`, default `3`) bounds that. With 3, crash recovery requeues a job three times and the fourth lost run ends it `Failed` instead of being requeued:

- `ExpireAt` stays empty, like every failed job, so the job stays in the Failed list until you requeue or delete it.
- One log row, `Failed` at level Error: `Failed by crash recovery — its worker stopped responding again after crash recovery had requeued it 3 times (MaxJobRecoveries = 3)`.
- Counted under `stats:failed` and `stats:failed-recovery-limit` (reason `RecoveryLimitReached`). No issue entry and no notification are raised: no exception was caught, as for a `[NoRestart]` job that recovery fails.
- A parent batch or message, and a continuation waiting on the job, see it end like any failed child.

**What counts.** The count is the job's recovery requeues since its last manual requeue, read from its own log: recovery writes a `Requeued` row at level Warning, and a requeue from the dashboard or `IJobCommandService` (one job or many) writes one at level Information, which starts the count again. A retry and a hand-back at shutdown (a job whose handler never started) write no `Requeued` row and do not count. No column is added.

**What comes first.** A pending cancel or delete ends the job as requested, and a job that does not restart (`[NoRestart]`, `.WithRestart(false)` or `RestartStaleJobsByDefault = false`) ends `Failed` as opted out, whatever its count. The limit applies only to a job that would otherwise be requeued, and never to the jobs that send webhook deliveries: those are recovered as before, because each delivery keeps its own attempt count and retry schedule. A delivery whose attempts keep losing their worker ends `Exhausted` once it has used its schedule and one resend ([webhooks](../features/webhooks.md#stuck-delivery-recovery)).

**Settings.** `null` means no limit, the behaviour before this setting. A value below 1 stops `AddWarpServer` at startup; to not restart stale jobs by default, set `RestartStaleJobsByDefault = false`. A job's own setting still wins over that default: `.WithRestart(true)` at publish, or `[Restart]` on the job class when the process that publishes it has registered `opt.AddNoRestart()` (without it the attributes are ignored). `.WithRestart` wins over the attributes ([NoRestart](../features/no-restart.md#override-chain)).

**Cost.** One read per recovery pass, for all the jobs it would requeue, on the job log's `(JobId, EventType, Timestamp)` index: one index seek per job, returning only its `Requeued` rows. It does not grow with the size of the log table.

**During a rolling upgrade** a server of an earlier version that runs the recovery pass requeues without a limit. A server of this version counts every recovery, including those written by earlier servers, so a job may be recovered more than `MaxJobRecoveries` times while both versions run, never fewer.

## Clock skew between servers

Recovery compares times that other servers wrote: a job's keep-alive, a server's heartbeat, a lease's expiry. A server whose own clock is wrong would misjudge them. One running ahead would requeue jobs that are still running, remove live servers and fire scheduled jobs early. One running behind would leave crashed work alone for longer.

Warp does not trust any one server's clock for this:

- The heartbeat writes the **database's** time, not the server's.
- Each heartbeat (and server startup) also measures how far the server's clock is from the database's. Every server component then works on the database's clock: keep-alives, claim stamps, stale and cleanup cutoffs, schedule activation, recurring firings and lease expiry. Timers and durations stay on the local clock.
- Past `ClockSkewWarningThreshold` (1 second by default) the server logs a Warning and raises a `ClockSkewDetected` [operational notification](../features/operational-notifications.md) once per excursion. The Applications page and the server's detail page then show a "clock … ahead/behind" badge.

The correction is only as fresh as the last heartbeat, so still keep server clocks in sync with NTP. With the heartbeat disabled (`HealthCheckInterval = null`) nothing is measured and the local clock is used.

**Processes without a server** (`AddWarp` only, with `ApplicationName` set) write the database's time on their application-instance heartbeat, so a process whose clock lags the database is not swept as stale while alive. The heartbeat runs on Warp's own context, so such a process needs its Warp provider (`UsePostgreSql()`, `UseSqlServer()` or `UseSqlite()`).

**Not covered:** a process that only publishes stamps its own clock on the jobs it schedules. A future `ScheduleTime` from a skewed publisher is honoured as written.

## Renamed or removed job types

A job is stored with its type name. If a deploy renames or removes the type (or its handler class, for a routed
message handler), the stored jobs of that type cannot run: a server that claims one fails it with `Unknown type`.

So that this shows before a worker claims one, each server with a worker checks once, right after it starts. The
check looks at the oldest unfinished jobs: the oldest 5,000 of each state (`Enqueued`, `Scheduled`, `Awaiting`,
`Processing`, and messages not yet routed), which is where jobs created before a deploy are. It keeps the jobs on
the queues its worker groups drain, and the messages on any queue. It then reports each type it cannot run: a type
that is not in the application, a type with no handler registered, or a routed job whose handler class is gone.
When any state holds more jobs than the check reads, every count of that kind (jobs, or messages) reads "at least":
jobs of a type may wait beyond the part it read. A handler class that still exists but
is no longer registered is not reported. Jobs of other applications that
share the database sit on queues this server does not drain, so they are not reported.

- **Log:** one Warning listing each type with its job count.
- **Dashboard:** a line at the top of the Dashboard page, naming each type, the server that cannot run it, its
  version, and how many jobs it counted when it started. Each job type links to the list of its jobs; a message
  type, a handler class and a name too long for the stored report are shown without a link.

No job is changed. Each server counts once, at its own start, and the line is not updated afterwards: jobs deleted
later still show until that server restarts, and the line goes when the server does.

During a rolling deploy that renames a type, each new server reports it and the old servers report nothing, so the
line reads "not handled by server *new-1*". The old servers still run these jobs, but a new server fails any it
claims until the old jobs are drained or the deploy is finished.

The check is seven small reads on the job table's listing index, at most 35,000 rows in all, whatever the size of
the table: about 50 ms on PostgreSQL and 120 ms on SQL Server with 2,000,000 jobs. It runs off the startup path,
and gives up after 30 seconds with a Debug log line. On SQL Server it reads uncommitted rows, so it never waits on
a row a worker holds.

## Timeline Example

```
T=0:00  Worker picks up Job, sets LastKeepAlive
T=0:05  RunningJobMonitor refreshes LastKeepAlive
T=0:10  RunningJobMonitor refreshes LastKeepAlive
T=0:12  Server crashes. Keep-alive stops.
T=5:12  Health manager: job has no keep-alive for >5 min
        → Job requeued (State = Enqueued, RetriedTimes unchanged)
        → Another worker picks it up and completes it
```
