# Plan — Fault suite: real processes, real database, one outcome per job

Scope: new-infrastructure, design only. Branch: `design/fault-suite`.

Motivation: crash recovery is tested today inside one process. The tests stage database rows by hand
(a `Processing` job with an old `LastKeepAlive`, a lease past its time) and then run one task once
(`NoRestartCrashRecoveryTests`, the recovery arms of `CancelJobIntegrationTests` and their neighbours). That proves each piece reacts to the rows it is given.
It does not prove the pieces add up. Nothing kills a worker process while it holds jobs, nothing cuts a
connection in the middle of a completion, and nothing checks afterwards that every job the system
accepted ended exactly once. This plan designs a suite that does that: Warp as separate OS processes
against a real database, a fault injected at a known moment, and a verdict read from the final database
state alone.

## The question the suite answers

For every job the system accepted, after the fault and after the cluster went quiet:

1. **Did the job reach exactly one terminal outcome?** This is Warp's promise. It is a hard pass or fail.
2. **How many times did its handler run, and how long did recovery take?** These are numbers. Warp is
   at-least-once for a handler that dies mid-run, so a second run is expected, not a failure. It is
   measured and reported, and it fails only where Warp promises more (see each scenario).

The two must never be mixed up. A check that counts handler runs and fails on two would fail every
correct crash recovery. A check that only reads `Job.CurrentState` would pass a job that ran twice at
the same time on two servers. So the suite keeps an **external effect store** outside Warp that every
handler attempt writes to, and the ledger check reads both.

## What exists today, and what it can and cannot do

### `ClusterLab` (`src/benchmarks/Warp.ServerBenchmarks/Lab/ClusterLab.cs`)

It already runs several real Warp servers as separate processes. What it does:

- Starts N child processes of its own binary with `node --connection=… --workers=… [--dispatcher]`
  (`StartServers`). It handles the `dotnet app.dll` launch shape. It drains each child's pipes.
- The coordinator host has `AddWarp` only, no server, so it never claims a job.
- Checks that every child registered and is beating (`VerifyServersRegisteredAsync`, servers whose
  `LastHeartbeatTime` is after the start). This catches a child that failed to start.
- Publishes `EmptyRequest` or `DelayRequest` (fixed sleep) at a burst or a paced arrival rate.
- Waits for drain by polling once a second for any job in `Enqueued`, `Processing`, `Awaiting` or
  `Scheduled`, with a 30-minute timeout.
- Measures `pg_stat_statements` deltas and wait events, reports medians.
- Kills every child with `Kill(entireProcessTree: true)` at the end, and never throws while doing so.

What it cannot do today:

- **No fault at all during a run.** Children are killed only in `finally`, after the measurement.
- **No way to know a child is busy.** Handlers are empty or sleep; nothing reports "attempt started on
  pid X". A kill could only be timed with a sleep, which §4.5 forbids for the same reason it forbids
  it in tests.
- **No ledger.** "Drained" means no row is still active. It does not check the terminal state, the log
  rows, the counters or the handler runs. A job lost in `Processing` would make it time out after 30
  minutes, not report which job and why.
- **PostgreSQL only.** `UsePostgreSql` and `PostgreSqlBuilder` are hard-wired; SQL Server and SQLite
  are not reachable.
- **Fixed settle time.** It waits `Task.Delay(12 s)` for servers to register, then checks. Fine for a
  measurement, wrong for a suite that must be deterministic.
- **Shipped timings only.** No way to pass `InvisibilityTimeout`, `CancellationCheckInterval` or the
  task intervals to a child.
- **No pause/resume, no restart of a child, no connection proxy, no database restart.**
- **Children log at Error only** and their output is discarded, so a failure has nothing to read.
- **Clears rows between repeats** (`ExecuteDeleteAsync` on `JobLog`, `Counter`, `Job`) instead of a
  fresh schema, which would leave `Statistic` rows from the previous repeat in a ledger.

So `ClusterLab` proves the process model works (child launch, registration check, kill that never
throws). The fault suite takes those ideas, not the class: the lab is a measurement tool with static
methods and fixed handlers, and growing fault control, a ledger and three providers into it would mix
two purposes in one file.

### `Warp.PerfTest`

Runs one in-process server per scenario and counts statements per job (`CommandCountingInterceptor`),
on PostgreSQL, SQL Server (`--sqlserver`) and SQLite (`--sqlite`). It shows how one binary selects a
provider from a flag; the fault suite's worker process does the same. It has no fault model.

### CI

- `test.yml`: a **latest** shape on every push and pull request, a **full** shape weekly (Monday 02:00),
  on `workflow_dispatch` and via `workflow_call` from `release.yml`, whose pack job needs it. Floci is
  pre-pulled for the bridge tests.
- `perf.yml`: never on pull requests (§6.25), on dispatch, on a release and weekly (Monday 03:00).

The fault suite follows the same shape: not on pull requests, weekly, on release, and on dispatch.

## Warp's promises, per area (what the suite holds Warp to)

| Area | Promise | Source |
|---|---|---|
| Handler killed mid-run | The job is requeued by `StaleJobRecovery` once `LastKeepAlive` is older than `InvisibilityTimeout`, and runs again. **At-least-once.** A job marked `[NoRestart]` ends `Failed` instead. | `StaleJobRecovery`, §8.33 |
| Completion of a run that lost its claim | Refused by the run guard (`RunId` + worker/keep-alive). A skipped completion counts nothing and writes no logs. | §6.13 |
| Running job's keep-alive | Renewed by the group's monitor every `CancellationCheckInterval`, only for rows still that run's. | §6.14 |
| Pending cancel or delete when the worker dies | Recovery settles it as the worker would have (`Failed`/`Cancelled` or `Deleted`). | §8.5 |
| Cluster-wide task holder dies | The task is claimed by another server once its lease lapses. | §6.23 |
| Singleton background service holder dies | Another server takes the lease after its 30 s TTL. | §2.13, §8.18 |
| Message fan-out | Claim and child inserts commit in one transaction; a crash before the save leaves the message `Enqueued`. | `MessageRouter` |
| Parent finalization | One transaction under the Orchestrator's lease; a missed wake is caught by the sweep. | §6.11, §2.3 |
| DB push wake lost | Never loses work: drain on reconnect, then the poll backoff (`MaxPollingInterval`). | §2.9, §6.3 |
| Bridge receive | Job + inbox row in one save, acknowledge after commit; a redelivered message is a duplicate inbox key, so no second job. **Exactly-once job creation** within the inbox retention. | §2.21 |
| Outbox | A job staged on `TContext` exists exactly when the application's save commits. | §2.14 |
| Outcome stats | `stats:` keys are append-only; recovery writes its state total and reason with each `Requeued` log row, in the same transaction. Worker-path increments are buffered in memory (`WarpCounterBuffer`, 2 s). | §8.33, §6.2 |

No row above promises that a handler's side effect runs once. Where the effect must be once, that is
the handler's job (an idempotent write keyed by the job id). The suite tests both shapes of handler so
that the difference is visible.

## 1. Scenarios, ranked

Ranked by how likely a defect is, times how bad it would be, times how cheap the scenario is. Each one
says how the fault lands, what Warp promises there, the recovery bound at the shipped defaults, whether
the suite shortens it, and what the check asserts on top of the common ledger (section 2).

**Suite timings.** At the defaults a killed worker's job waits up to `InvisibilityTimeout` (5 min) plus
one `StaleJobRecoveryInterval` (30 s). A suite of twenty fault trials at that pace takes two hours, so
trials run with shortened, public settings: `InvisibilityTimeout = 20 s`,
`CancellationCheckInterval = 2 s`, `StaleJobRecoveryInterval = 5 s`, `HealthCheckInterval = 2 s`,
`OrchestrationInterval = 5 s`. These keep the ratios the code relies on (the dispatcher's fresh-claim
window, `InvisibilityTimeout / 2 - CancellationCheckInterval`, stays positive at 8 s; the heartbeat stays
well inside the 30 s singleton TTL). The **release** run adds one trial of scenario 1 at the shipped
defaults, so the defaults themselves are proven once per release. The bounds below give both.

The recovery bound is a liveness deadline, not a timing gate. It is the point after which a still
non-terminal job is a failure. The measured recovery time is reported.

### 1. Kill a busy worker process (SIGKILL)

- **Fault:** three worker processes, steady load. The target process holds at least two pinned attempts
  (the barrier, section 3). The controller sends SIGKILL.
- **Promise:** at-least-once. Every job the target held is requeued once and completes elsewhere. No
  other job is touched.
- **Bound:** defaults: last keep-alive ≤ 5 s before the kill, recovery when it is 5 min old, a sweep
  every 30 s: about **5 min 35 s**, plus up to one lease lapse of `StaleJobRecovery` if the killed
  process held that lease (scenario 10). Suite timings: about **32 s**, deadline 60 s.
- **Check:** each pinned job has exactly one `Requeued` row ("Requeued by crash recovery"), two
  started attempts in the effect store (the first on the killed pid), one finished attempt, and no
  overlap between them (the first process was dead before the second started). Jobs not held by the
  target: zero `Requeued` rows. A `[NoRestart]` variant: the pinned job ends `Failed` with one `Failed`
  row from recovery and one started attempt.
- **Both worker modes** (dispatcher default, `UseDispatcher = false`), because the two finalize
  separately (§8.33 lockstep).

### 2. Kill all workers, then start new ones

- **Fault:** every worker process killed while holding pinned attempts and with a backlog still
  `Enqueued`. New processes (new server ids) are started after the kill.
- **Promise:** at-least-once; nothing is lost when no old server survives to recover anything.
  Recovery and every cluster task are run by servers that never saw the old leases.
- **Bound:** defaults: the old leases lapse (≤ one task interval), then as scenario 1: about **6 min**.
  Suite: about **40 s**, deadline 75 s.
- **Check:** as scenario 1 for the pinned jobs; the backlog completes with zero `Requeued` rows; the old
  `Server` rows are removed by `ServerCleanup`; every `ClusterTask` lease ends held by a new server or
  free.

### 3. Pause a process past its keep-alive, then resume it (late attempt)

- **Fault:** SIGSTOP the target while it holds pinned attempts. Wait (on the database, not a clock)
  until recovery has requeued those jobs and another process has started them. Release the second
  attempts, let them complete, then SIGCONT the first process and release its attempts.
- **Promise:** the late attempt's completion is refused by the run guard (§6.13; single worker: the
  `RunId` concurrency token). The job keeps the outcome of the attempt that held the claim. The
  handler effect runs twice: **at-least-once**, by design.
- **Bound:** suite timings: recovery about 32 s after the pause; the late attempt ends within one
  `CancellationCheckInterval` after resume. Not run at defaults (it would take 6 min and prove nothing
  more).
- **Check:** exactly one terminal log row; the job's state is the second attempt's; the effect store
  shows two finished attempts whose run windows overlap, and the overlap is **explained**: a `Requeued`
  row whose time lies inside the first attempt's window. An overlap with no such row is a hard failure
  (two live claims on one job). The check asserts L8 for log rows. Reported: duplicate effects, and the
  number and timestamps of `Processing` and handler log rows per job.

### 4. Reply to a committed completion lost

- **Fault:** the target's connections go through the relay (section 3). The relay starts dropping
  server-to-client bytes while still forwarding client-to-server. The pinned attempts are released.
  The controller's observer (its own direct connection) waits until those jobs read `Completed`, which
  proves the completion committed. Then the relay resets the connections.
- **Promise:** the job is `Completed` once. The flush retries on the transient error; the retry finds
  the row no longer that run's and skips it (§6.13: "a skipped completion counts nothing and writes no
  logs"). The handler ran once. **Exactly-once outcome, exactly-once run here.**
- **Bound:** immediate for the jobs; a parent of those jobs is terminal within one
  `OrchestrationInterval` (10 s default, 5 s suite), the sweep's period.
- **Check:** one `Completed` row per job, no `Requeued` row, one attempt; a parent of those jobs is
  terminal within the bound. L14 asserts the stats never over-count; any `stats:succeeded` deficit is
  reported.
- **Note:** no other `Enqueued` job may exist during the window, or a claim whose reply is also dropped
  turns this into scenario 8. The trial publishes only the pinned jobs before the fault.

### 5. Connection cut during the completion write (before commit)

- **Fault:** the relay blackholes client-to-server for the target, the pinned attempts are released and
  return, then the relay resets the connections.
- **Promise:** the completion never committed, so the job stays `Processing` and recovery requeues it
  (`CompletionBatch` documents this path). **At-least-once**: the handler ran, and the job runs again
  after `InvisibilityTimeout`.
- **Bound:** defaults about 5 min 35 s; suite about 32 s.
- **Check:** one terminal row; one `Requeued` row; two attempts, not overlapping. A variant keeps the
  blackhole shorter than the retry backoff and checks zero `Requeued` rows (the retry succeeded).

### 6. Database restart under load

- **Fault:** steady load across three processes with pinned and short jobs in flight; the database
  container is restarted (stop, start). The relay keeps a stable address for the processes, so a new
  host port after the restart does not matter.
- **Promise:** every job reaches one outcome. Jobs whose completion was in flight during the outage
  run again (scenario 5). Running jobs whose keep-alive could not be renewed survive if the outage is
  shorter than `InvisibilityTimeout`. Servers keep running, reconnect, and DB push reconnects and drains.
- **Bound:** outage plus scenario 5's bound.
- **Check:** common ledger; no process exited; every server row beats again after the restart. Reported:
  re-runs, `Dropping poison completion` log lines, time to first completion after restart.
- **Variant:** an outage longer than `InvisibilityTimeout` (suite: 25 s). The check asserts one outcome
  per job, and that any second attempt overlapping a first one is explained by a recovery row (L7, as
  in scenario 3).

### 7. Rolling restart under load

- **Fault:** each process in turn gets SIGTERM (graceful stop), exits, and is replaced, with load running
  throughout. Pinned attempts are released before `ShutdownTimeout`, so each stop is clean.
- **Promise:** a clean stop loses nothing and requeues nothing: in-flight completions are flushed
  (`FinalFlushBudgetSeconds`), late completions are written (#446), and jobs that never started are
  handed back as `Enqueued` (`NeverStartedHandBack`, §6.13).
- **Bound:** none beyond the load's own drain.
- **Check:** **zero** recovery `Requeued` rows (a recovery here means a stop was not clean); hand-backs
  allowed and counted; exactly one attempt per job. A second variant holds one attempt past
  `ShutdownTimeout`: its completion must still be written by the late-write path, still with zero
  recovery rows.

### 8. Connection cut during the claim (claim committed, reply lost)

- **Fault:** relay drops server-to-client bytes for the target; jobs are published; the observer waits
  until rows are `Processing` with the target's worker id; the relay resets.
- **Promise:** the claim committed but no worker has the jobs. They wait for recovery and run once.
- **Bound:** defaults 5 min 35 s; suite about 32 s.
- **Check:** one terminal row, one `Requeued` row, one attempt (the handler never ran before recovery).

### 9. Kill during fan-out and during parent finalization

- **Fault:** (a) messages with several handlers, the kill lands while the target holds the
  `MessageRouter` lease and is routing; (b) batches whose last children finish, the kill lands while
  the target holds the `Orchestrator` lease. Landing "while routing" uses the lease row: the controller
  kills when the target's server id holds the lease and a run has started (`ClusterTask` row), not on a
  timer. Without a hook inside the task, this is "likely mid-run", so the scenario repeats more often
  (section 3).
- **Promise:** routing is one transaction (claim + children), so a message is either routed with all
  children or still `Enqueued`. Parent finalization is one transaction; the sweep catches a lost wake.
- **Bound:** lease lapse (task interval) plus one sweep.
- **Check:** each message has exactly one set of children (one per handler, no duplicates by handler
  type) and one `Routed` row; each parent is terminal with one terminal row and a state consistent with
  its children and `ContinuationOptions` (§8.3); continuations activated once.

### 10. Kill the process holding a cluster-task lease

- **Fault:** kill the holder of `StaleJobRecovery`'s lease **together with** pinned attempts on the same
  process. The check asserts those jobs are recovered within the combined bound below.
- **Promise:** a dead holder's lease lapses and another server takes it (§6.23).
- **Bound:** lease lapse (≤ 30 s at defaults) + scenario 1's bound.
- **Check:** as scenario 1; reported: lease lapse time, time until the first other server ran each task.

### 11. Singleton background service holder killed, and paused

- **Fault:** a test `Singleton` background service that records each run (pid, start, end) in the effect
  store. (a) SIGKILL its holder; (b) SIGSTOP its holder past the 30 s TTL, then SIGCONT.
- **Promise:** another server takes the lease after the TTL. On resume, the old holder notices the lost
  lease at its next heartbeat and cancels its run.
- **Bound:** defaults: TTL 30 s + one heartbeat (5 s). Suite: same TTL, heartbeat 2 s.
- **Check:** (a) a new holder within the bound; (b) the window where both ran is at most one
  `HealthCheckInterval` plus margin (hard), and its length is reported.

### 12. DB push listener connection dropped

- **Fault:** push on (`UseDatabasePush()`), the listener's connection goes through the relay. (a) reset;
  (b) silent: the relay stops forwarding and keeps both sockets open. Jobs are then published from the
  controller.
- **Promise:** a lost wake never loses work: reconnect drains, and failing that, workers poll at their
  backoff.
- **Bound:** (a) one reconnect; (b) up to `MaxPollingInterval` with push on.
- **Check:** common ledger; reported: wake latency (publish to claim) during the fault and after it.

### 13. SQS bridge listener killed between commit and acknowledge (Floci)

- **Fault:** a listener process receives a batch; the kill lands after the job + `ReceivedMessage` save
  committed and before the acknowledge. The landing point is observable: the observer sees the inbox
  rows, while the messages are still in flight at the broker (`ApproximateNumberOfMessagesNotVisible`).
  It is not exact; the scenario repeats (section 3).
- **Promise:** the broker redelivers after its visibility timeout; the duplicate inbox key stops a second
  job. **Exactly-once job creation.**
- **Bound:** the queue's visibility timeout (set short, e.g. 5 s, on the test queue).
- **Check:** for every message sent, exactly one `ReceivedMessage` row and one job; the queue ends
  empty.

### 14. Outbox: committed versus rolled back, and a lost enqueue reply

- **Fault:** the controller enqueues through `IPublisher` in an application transaction; (a) some
  transactions commit, some roll back on purpose; (b) the relay drops the reply to the commit.
- **Promise:** a job exists exactly when its transaction committed.
- **Check:** (a) committed ids all present and terminal; rolled-back ids absent and never run;
  (b) in-doubt ids (the id is known before the save, `Enqueue` returns it) are either absent with no
  attempt in the effect store, or present and terminal. Both are correct; their counts are reported.

### Contract per scenario, at a glance

| # | Scenario | Job outcome | Handler runs |
|---|---|---|---|
| 1 | Kill busy worker | exactly one | at-least-once |
| 2 | Kill all workers | exactly one | at-least-once |
| 3 | Pause past keep-alive | exactly one | at-least-once (overlap allowed, must be explained) |
| 4 | Lost completion reply | exactly one | exactly once |
| 5 | Cut during completion write | exactly one | at-least-once |
| 6 | Database restart | exactly one | at-least-once |
| 7 | Rolling restart (clean stops) | exactly one | exactly once |
| 8 | Lost claim reply | exactly one | exactly once (none before recovery) |
| 9 | Kill during fan-out / finalization | exactly one, one child set | children: at-least-once |
| 10 | Kill lease holder | exactly one | at-least-once |
| 11 | Singleton holder | — | overlap ≤ one heartbeat |
| 12 | Push listener dropped | exactly one | exactly once |
| 13 | Bridge kill before ack | exactly one job per message | at-least-once |
| 14 | Outbox | exists iff committed | exactly once |

"Handler runs: exactly once" rows fail on a second attempt. "At-least-once" rows report it.

## 2. The ledger check

The ledger is read after **quiesce**:

1. The fault's deadline has passed or every affected job is terminal.
2. No job is `Enqueued`, `Processing`, `Scheduled` or `Awaiting` (a job still there at the deadline is a
   **liveness failure**, listed by id with its last log rows).
3. Every surviving process is stopped **gracefully** (SIGTERM), so its counter buffer is flushed and its
   late writes are done. Only then are counters read.
4. `Counter` rows and `Statistic` rows are summed together per key, so the check does not wait for
   `CounterAggregator` to fold.

Each trial runs on a **fresh schema** (PostgreSQL, SQL Server) or a fresh file (SQLite), so global keys
such as `stats:succeeded` belong to that trial alone. A passing trial drops it; a failing one keeps it.

### Inputs

- **The manifest:** every job id the controller got back from a committed enqueue, with its kind and its
  expected end (`Completed`, or `Failed` for a `[NoRestart]` job killed, or `Deleted`/`Failed` for a
  cancel variant). In-doubt ids (scenario 14b) are listed apart.
- **The effect store:** one row per handler attempt: job id, attempt id (a Guid the handler makes),
  pid, server id, started at, finished at (null when killed), and an effect row for the idempotent sink.
- **The fault journal:** what was injected, to which pid, and when, on the database clock.
- **Warp's tables:** `Job`, `JobLog`, `Counter`, `Statistic`, `ClusterTask`, `Server`,
  `BackgroundServiceLease`, `ReceivedMessage`.

### Hard invariants (any violation fails the trial)

For every accepted job `j`:

- **L1 present:** exactly one `Job` row with id `j`.
- **L2 terminal:** its state is its expected end.
- **L3 one terminal log:** exactly one `JobLog` row with `EventType` in {`Completed`, `Failed`,
  `Deleted`}, and it names the job's state.
- **L4 clean row:** `RunId`, `CurrentWorkerId` and `LastKeepAlive` are null and `CancellationMode` is
  `None` (§6.10, §6.13: every exit from `Processing` clears `RunId`).
- **L5 claims explain attempts:** started attempts in the effect store ≤ claims, where claims =
  1 + recovery `Requeued` rows + hand-backs. An attempt with no claim to explain it means two workers ran
  one claim.
- **L6 one finishing attempt:** exactly one attempt whose finish the job's outcome reflects; for a
  `Completed` job, at least one finished attempt.
- **L7 overlaps explained:** two attempts of one job whose windows overlap must have a recovery
  `Requeued` row inside the earlier window (only possible in scenarios 3 and 6's long variant). In every
  other scenario any overlap fails.
- **L8 `Processing` rows bounded:** `Processing` log rows ≤ claims. Not "at most one": a killed attempt
  may have written one at the monitor's first flush, and its successor writes another.
- **L9 no stray endings:** no `Failed`, `Deleted` or `Cancelled` ending on a job whose expected end is
  `Completed`. `Requeued` rows are allowed only where the scenario expects recovery (scenarios 1, 2, 3,
  5, 6, 8, 10), and only for jobs the fault could have touched (held by the faulted pid, or in flight
  during a database fault). A `Requeued` row on a job the target never held fails.
- **L10 scenario-exact counts:** where the table above says "exactly once", started attempts = 1 and
  `Requeued` rows = 0.

For parents (messages, batches):

- **L11** terminal, one terminal log row, state consistent with children and `ContinuationOptions`.
- **L12** one child per handler type for a message (no duplicate fan-out); one `Routed` row.

For stats (append-only, §8.33), per trial:

- **L13** `stats:requeued` total and `stats:requeued-recovery` each equal the number of recovery
  `Requeued` log rows. Recovery writes both in one transaction, so they must agree exactly.
- **L14** `stats:succeeded` ≤ number of `Completed` jobs, and `stats:failed` ≤ number of `Failed` jobs.
  Over-counting is never allowed.
- **L15 control:** in a no-fault control trial run first in each suite, the old bench check holds in
  full: every job `Completed`, exactly one `Completed` row, at most one `Processing` row, no `Requeued`,
  `Failed`, `Deleted` or cancelled rows, and `stats:succeeded` equal to the job count. A control trial
  that fails means the harness is wrong and every fault result after it is void.

### Reported numbers (never fail a trial)

- Re-runs per job (attempts − 1), total and by cause.
- Recovery time: fault to the last affected job terminal, on the database clock.
- The `stats:succeeded` deficit (completed jobs − counted), if any. Worker-path increments are buffered
  in memory for up to `CounterBufferFlushInterval` (2 s, §6.2), so a killed process can leave one; the
  report gives its size per scenario.
- Duplicate effects in the non-idempotent sink; overlap durations; singleton overlap length.
- Known log lines from the processes' output: `Dropping poison completion`, `Discarding the completion`,
  `Completion flush hit a transient failure`, `Failed to renew the keep-alive`.
- Wake latency during and after a push fault; peak connections.

### Per provider

The invariants are the same on all three. The check reads through an EF context built over Warp's public
entity types with the trial's naming convention, as projections, a page at a time, and evaluates the
invariants in memory. One implementation, three providers, and nothing in it depends on Warp's internal
queries, so the oracle is independent of the code it checks. Differences:

- **SQL Server:** completion is two statements in one transaction of the provider's own; L3 and L8 test
  that the log insert and the update agree.
- **SQLite:** no proxy or database faults; the checker opens the file only after every process stopped.

## 3. Shape

### Where it lives

A new console project, **`src/benchmarks/Warp.FaultSuite`**, in `Warp.slnx`, analyzer-clean like
every project.

- Not in `src/tests`. A trial takes 30 s to several minutes, owns processes and containers, and must
  not run inside the ~6,000-test runner with its 10 s budgets (§4.4) and its four parallel threads. The
  suite does not raise any test budget; it is not a test project.
- `src/benchmarks` already holds the multi-process lab and the perf tools, and nothing there runs on a
  pull request.
- The **ledger checker** is plain code with no process control. It is compiled into `Warp.Tests` the way
  `PerfGates.cs` is, and covered there by ordinary `[GenerateDatabaseTests]` bases that stage ledgers by
  hand (one good, one per invariant broken). That way the oracle itself is tested on every pull request,
  on all three providers.

One binary, two roles: `controller` (the default) and `worker` (a Warp server process). The relay is not
a process of its own; it runs inside the controller.

### Reuse of `ClusterLab`

Take the ideas, not the code: child launch from `Environment.ProcessPath` with the `dotnet` host case,
the "registered and beating since start" check, a kill that never throws and says when it failed. Write
them as one small `WorkerProcess` class in the suite. Later, `ClusterLab` may switch to it; that is not
part of this plan.

### Processes

- **Start:** `Process.Start` of the suite's own apphost with `worker --provider=… --connection=…
  --timings=suite --workers=N --dispatcher=true|false --effects=<path> --name=w2`. Settings travel as
  arguments, never through files the process could read late. The child logs Warp categories at
  Information to its stdout, which the controller writes to `logs/<name>-<pid>.log`.
- **Ready:** the controller waits, on the database, until the child's server row has beaten since the
  launch (as `ClusterLab` checks), with a deadline. No settle delay.
- **Kill:** `Process.Kill()` (SIGKILL on Linux and macOS). The child is the process itself, not a shell.
- **Pause / resume:** `kill(pid, SIGSTOP)` / `SIGCONT` through a small P/Invoke to libc. Linux and macOS
  only; on Windows the pause scenarios are skipped with a reason.
- **Graceful stop:** SIGTERM, which the generic host maps to a stop, with a deadline; a child that does
  not exit in time is killed and the trial records it.
- **Database restart:** Testcontainers `StopAsync` / `StartAsync` on the trial's own container (never a
  shared one).

### The relay (connection faults)

A small in-repo TCP relay, about 200 lines on `System.Net.Sockets`, one listener per process under test,
started by the controller. Per connection it can: pass; drop client-to-server bytes; drop server-to-client
bytes; freeze (stop forwarding both ways, keep the sockets open); reset all. It does not parse the wire
protocol, so it works for PostgreSQL and SQL Server alike, and TLS passes through untouched.

Why not an existing tool such as Toxiproxy: it is another container and another API to drive, it has no
"drop one direction until told" mode without combining toxics, and the suite needs to change a single
process's connections at the exact moment the observer says so. The relay also gives the database a
stable address across a restart (scenario 6). Decision D3 below.

### Landing the fault while the target is provably busy

No sleeps (§4.5), no spraying jobs and hoping (§4.7). The cross-process form of `BarrierSignal`:

1. A **pinned handler** (a job type in the suite) writes "attempt started" (job id, attempt id, pid) to
   the effect store, durably, then waits on a **gate**: a row in the effect store it polls every 50 ms,
   or a named file. That wait is the handler's work, the same role `Task.Delay` plays in a
   `CancellableCommand`.
2. The controller publishes exactly the pinned jobs it needs (`N = 2` per target, §4.7), plus ordinary
   short jobs for load.
3. It waits until the effect store shows both attempts started **on the target pid**, and the observer
   sees both rows `Processing`. Now the target is provably busy with known jobs.
4. It injects the fault, records it in the journal with the database time, then opens the gate for the
   survivors.

Placement of pinned jobs on a target uses a queue only the target's worker group drains, so the target
is known before the kill. Scenarios whose landing point is inside Warp's own code (9, 13) cannot be
pinned without adding a hook to Warp, which this plan refuses (section 6). They kill on an observable
condition (lease held and run started; inbox row committed) and repeat more often; the report says how
many repetitions actually landed inside the window, read from the ledger (for example, a message whose
`Routed` row is missing proves the kill fell inside routing). A scenario whose landing count is zero is
**inconclusive**, not passed.

### Effect store

A SQLite file in the trial's folder, written by each process with `Microsoft.Data.Sqlite` directly (WAL
mode, one short transaction per row). It is outside Warp and outside the database under test, so a
database restart or a connection cut cannot take it down with Warp. A SIGKILL mid-write loses at most
the row being written, and the journal rolls it back. Two sinks:

- **Non-idempotent:** appends one effect row per attempt. Shows the re-runs.
- **Idempotent:** inserts the job id if absent. Must end with exactly one row per completed job (hard).

### Seeds, repetitions, runtime

- A trial's seed picks the target process, the job mix and the order of short jobs. The seed, the
  resolved settings and the commit go into `plan.json`; `--replay plan.json` runs the same trial.
- Repetitions per fault scenario: **1** in the short subset, **3** weekly, **5** at release.
  Scenarios 9 and 13 take double.
- Budget, per provider, suite timings:

| Suite | Scenarios | Estimate |
|---|---|---|
| short | control, 1, 2 (PostgreSQL) | ~4 min |
| weekly | control + all fault scenarios × 3 | ~25 min per provider |
| release | weekly × 5/3, plus scenario 1 at defaults | ~45 min per provider |

Providers run as parallel jobs, so wall time is the slowest provider.

## 4. Providers

- **PostgreSQL:** every scenario.
- **SQL Server:** every scenario. Push uses Service Broker with a queue per process; scenario 12 also
  reports whether a killed process's queue and service are swept (§2.9).
- **SQLite (single host):** several Warp processes on one host sharing the file are supported
  (`website/docs/operations/sqlite.md`), so process faults apply:
  - **applies:** 1, 2, 3, 7, 9, 10, 11, and 14a; plus one SQLite-only case: SIGKILL while the target
    holds the write lock (a pinned handler that opens an application transaction and waits on the gate),
    checking that the journal rolls back, other processes continue, and `[Mutex]` lock files are released
    by the OS.
  - **does not apply:** 4, 5, 6, 8, 12, 13 (no network connection to cut, no server to restart, no push
    between processes; the bridge runs, but its broker faults are tested on the two servers).

## 5. Where it runs

- **Not on pull requests.** Even the short subset takes minutes, and its value is catching a rare
  ordering, not gating a diff.
- A new workflow, `.github/workflows/fault.yml`:
  - `schedule`: weekly, Monday after the full test shape (for example 04:00), full suite, both server
    providers and SQLite.
  - `workflow_dispatch`: inputs `suite` (short / weekly / release), `providers`, `scenarios`, `ref`.
  - `workflow_call` from `release.yml`. Whether the pack job `needs` it is decision D5.
- **Machine:** `ubuntu-24.04` standard runner (4 vCPU, 16 GB), Docker; PostgreSQL pinned by tag as in
  `test.yml`, SQL Server 2025, Floci pre-pulled. Three worker processes plus the controller fit; SQL
  Server needs about 2 GB of it.
- **What a failure keeps** (uploaded as an artifact, 14 days):
  - `result.json` and `report.md`: verdict per trial, each broken invariant with job ids.
  - `plan.json` (seed, settings, commit) to replay.
  - The fault journal, with database times.
  - Each process's log.
  - The effect store file.
  - A dump of Warp's tables for the trial: `pg_dump` of the schema on PostgreSQL; on SQL Server and
    SQLite, the job, log, counter, statistic, lease and server tables exported as CSV by the checker.
  - The step summary shows the verdict table and the reported numbers.
- A passing run keeps only `result.json` and `report.md`.

## 6. What the suite must NOT do

- **No new logic on the worker fetch/execute path (§0.2, §6.1).** No hook in `WarpDispatcher`,
  `WarpDispatcherWorker`, `WarpWorkerService`, `CompletionBatch` or `RunningJobMonitor` to "pause here".
  Every landing point is reached from outside: a handler gate, the relay, a signal to the process. Where
  that cannot reach a point (inside routing, between commit and acknowledge), the scenario repeats and
  reports how often it landed instead.
- **No `InternalsVisibleTo` (§0.5).** The suite uses Warp's public API: `AddWarpServer`, public settings,
  `IPublisher`, `IJobContext.JobId`, public entity types for reads.
- **No raised budgets (§0.3, §4.4).** It is not a test project, so `[TimedFact]` does not apply; the
  checker's own tests in `Warp.Tests` keep the 10 s default. Liveness deadlines are derived from the
  settings (bound + margin), written down per scenario, and never widened to get a run through.
- **No public API added for the suite.** None is needed: the handler makes its own attempt id, the pid
  comes from the process, the job id from `IJobContext`. If a later scenario seems to need one (for
  example the claim's `RunId` in the handler), it is justified in its own issue first.
- **No sleeps to time a fault** (§4.5) and no spray-N to find a race (§4.7).
- **No change to shipped defaults** to make the suite faster; it shortens settings per trial only.

## 7. Phased build plan

| Phase | Content | Size |
|---|---|---|
| **1** | Project, controller, `WorkerProcess`, effect store, pinned handler and gate, ledger checker L1–L10, L13–L15, scenarios control + 1 + 2 on **PostgreSQL**, dispatcher mode, `report.md`. Checker compiled into `Warp.Tests` with staged-ledger bases. | ~1,800 lines, 5–6 days |
| 2 | SQL Server and SQLite; single-worker mode for 1; scenarios 3 and 7; `fault.yml` (dispatch + weekly) and the failure bundle. | ~900 lines, 3 days |
| 3 | The relay; scenarios 4, 5, 8; database restart (6) with its long variant. | ~800 lines, 3–4 days |
| 4 | Scenarios 9, 10, 11, 12; L11–L12 for parents. | ~700 lines, 3 days |
| 5 | Scenario 13 on Floci, scenario 14; release suite with the defaults trial; `workflow_call` from `release.yml`. | ~600 lines, 2–3 days |

Phase 1 alone answers the question that started this: does a killed worker's job end exactly once, on a
real cluster. Each later phase is useful on its own.

**Checkpoint per phase:** `dotnet build src/Warp.slnx` analyzer-clean; the checker's tests green on all
three providers; the phase's scenarios green ten times in a row locally; one deliberately broken build
(for example, recovery that does not clear `RunId`) that the suite catches.

## Decisions (decided 2026-12-21)

The owner took each recommendation.

- **D1 — Location:** `src/benchmarks/Warp.FaultSuite`, not a project under `src/tests`. It is not a
  test project and must not share the test runner's budgets.
- **D2 — `ClusterLab`:** left untouched; the suite has its own `WorkerProcess`. The lab is a
  measurement tool and works today.
- **D3 — Connection faults:** a small in-repo relay, not Toxiproxy: one-direction drops on demand, a
  stable address across a database restart, no extra container.
- **D4 — Effect store:** a SQLite file. Not an HTTP endpoint in the controller, and not a table in the
  database under test, which would share the fate of the fault.
- **D5 — Release gating:** runs on release from day one, report-only; `pack` needs it after four
  consecutive green weekly runs.
- **D6 — Timings:** shortened settings in every suite, plus one shipped-defaults trial of scenario 1 at
  release.
- **D7 — Stats deficit:** reported, never failed, since worker-path counters are buffered in memory by
  design (§6.2). Over-counting stays a hard failure (L14).
- **D8 — Worker modes:** both modes for scenarios 1, 3, 4 and 5 (they finalize differently); dispatcher
  mode only elsewhere.
- **D9 — Target framework:** `net10.0` only, like `Warp.ServerBenchmarks`; `net11.0` can be added if a
  framework-specific difference ever shows up.

## 8. Scenarios to verify first

The first runs of each phase start with the scenarios whose behaviour is least certain. The list is kept
with the maintainers until each item is measured, and results land in this file as measured facts.

## What this deliberately does not do

- **No performance numbers.** Throughput under faults is not measured or gated; the perf workflow owns
  performance.
- **No network partitions between servers.** Warp servers talk only through the database, so a
  partition is a connection fault to the database, which scenarios 4–8 cover.
- **No clock faults.** Cross-server times are the database's (§2.20) and are tested in `Warp.Tests`.
- **No disk-full or fsync faults** on the database. That tests the database, not Warp.
- **No chaos mode** (random kills for minutes) in the first phases. It can come later on top of the same
  harness, once the pinned scenarios are green and their reports are trusted.
