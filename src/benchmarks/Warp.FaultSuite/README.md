# Warp fault suite

Runs Warp as separate worker processes against a real PostgreSQL database, injects a fault at a known
moment, and decides each trial from the final database state: every job the system accepted must reach
exactly one outcome.

## Running

Build, then run the apphost (workers are started from the same binary, so do not rebuild while a run is
going):

```sh
dotnet build src/benchmarks/Warp.FaultSuite/Warp.FaultSuite.csproj -c Release
src/benchmarks/Warp.FaultSuite/bin/Release/net10.0/Warp.FaultSuite run --suite=short
src/benchmarks/Warp.FaultSuite/bin/Release/net10.0/Warp.FaultSuite run --scenarios=kill-busy --repeat=10
```

Options: `--suite=short|weekly` (`short`: `control`, `kill-busy`, `kill-all`; `weekly`, the default: every scenario;
defined in `ScenarioCatalog.Suites`) or `--scenarios=control,kill-busy,kill-all` (names from the table below), not
both; `--repeat=N` (at least 1), `--output=dir` (default `artifacts/fault-suite`), `--image=postgres:18`. An unknown
option, one given twice, an empty `--scenarios=`, an unknown suite or scenario and a repeat below 1 are usage errors
(exit code 2), never a run of nothing. Linux and macOS only (SIGKILL/SIGTERM). Docker is needed;
the run starts one database container of its own and removes it at the end. An image whose name contains `mssql`
(`--image=mcr.microsoft.com/mssql/server:2022-latest`) runs the suite on SQL Server; a scenario that does not apply
there (the PostgreSQL push listener) says so and is reported as N/A.

Each trial gets one verdict:

- **PASS**: every invariant held.
- **FAIL**: an invariant broke, or the trial could not run to its end.
- **XFAIL**: it failed as known: the scenario is marked with the invariants it breaks today, the trial ran to
  its end, and its ledger broke only those. It is still run and checked, and its findings are written out like
  any other. In a marked scenario, any other invariant, a stuck job or a trial that could not run to its end is
  a FAIL.
- **XPASS**: it passed although marked as known to fail; time to take the mark off.
- **MISSED**: it passed, but the fault provably missed the moment it aims at, so the trial says nothing.
- **N/A**: the fault does not exist on this database (`push-reset` and `push-silent` on a database without
  LISTEN, i.e. SQL Server); nothing ran. Counted apart from MISSED, which is an inconclusive run.

Every scenario states how it knows its fault landed (`Landing`, required): **checked** during the trial (a miss is
MISSED), **by construction** with a reason, or **not applicable** with a reason. The report's "Fault landed" column
shows which, and lists the reasons. By construction today:

| Scenario | Why its fault cannot miss |
|---|---|
| `control` | no fault: the trial every other one is measured against |
| `kill-busy`, `kill-busy-single`, `kill-busy-no-restart` | the target is killed only once two pinned attempts run on its pid and both jobs read Processing |
| `kill-all` | each worker is killed only once two pinned attempts run on its pid and all four jobs read Processing |
| `kill-after-complete`, `kill-after-complete-single` | the kill is sent only once every job reads Completed |
| `outage-long`, `outage-long-single` | the links come back only once the outage, measured on the database clock, has passed `InvisibilityTimeout` |
| `prefetch-share-N` | no fault: a measurement of how two processes share load |

Every other scenario checks its landing (the table below says what makes each MISSED).

Any exception a trial throws (its setup, the scenario, stopping its workers, reading its ledger, its teardown) is that
trial's FAIL, with the exception's type in the report, and the run goes on with the next trial.

`report.md` is rewritten after every trial. Its first line says PASS or FAIL only once every planned trial has an
outcome; until then it says RUNNING, and a run that stopped early says UNFINISHED.

Ctrl+C, SIGTERM and the process exiting cancel the run: the trial in progress unwinds through its disposal (workers
killed, relays closed, the controller's host stopped) and the database container is removed. A second Ctrl+C or
SIGTERM ends the process at once.

Exit code 0 when no trial failed unexpectedly (XFAIL does not count), 1 when one did, 2 for a usage error, 3 when the
run did not finish (stopped by a signal, or a failure outside any trial, such as the container not starting).

The `Fault suite` workflow (`.github/workflows/fault.yml`) runs the suite weekly, on demand and when another
workflow calls it, in one job per database (PostgreSQL and SQL Server, on the images `test.yml` pins), each with its
own report and artifact, passing the suite by name (`--suite`). It is report-only: the run's exit code goes to the job
summary with the report, and a finished run (exit code 0 or 1) never fails the job, so a finding never blocks a release.
Any other exit code is a run that did not finish: the summary says so at the top and the job turns red (the
workflow's `continue-on-error` still keeps it from failing a calling workflow).

## Scenarios

| Name | Fault | Must hold |
|---|---|---|
| `control` | none | every job runs exactly once, `stats:succeeded` equals the job count |
| `kill-busy` | SIGKILL of a worker holding two pinned jobs, while two other workers run a load | the two jobs are recovered once and complete elsewhere; no other job is requeued or run twice |
| `kill-all` | SIGKILL of every worker, each holding two pinned jobs, with a backlog waiting; fresh workers then start | the four jobs are recovered once by servers that never saw them; the backlog runs exactly once |
| `pause-late` | SIGSTOP of a worker holding two pinned jobs until they were recovered and completed elsewhere; then SIGCONT and its handlers return | the jobs keep the second attempts' outcome; the late attempts change nothing (MISSED unless the worker logged, for each job, the run as taken over or the late completion as refused) |
| `reply-lost` | the database's replies on the worker connection that sends the completion are dropped (on SQL Server from its COMMIT on), then its connections are reset | each job ends once, with no recovery when the write landed (MISSED when it provably did not) |
| `cut-completion` | a worker's completion writes never reach the database, then its database link is down until recovery has run | the two jobs are recovered once and complete once |
| `cut-claim` | the database's replies to one worker are dropped while it claims, then its connections are reset | the claimed jobs are recovered once and run once |
| `outage-long` | every worker's database link is down for longer than `InvisibilityTimeout`, under load | every job ends once; work resumes after the link is back |
| `rolling-stop` | each of three loaded workers in turn gets SIGTERM and is replaced | every job ends once; stopped workers hand back or finish what they held, nothing is left for recovery (MISSED when a stop had to be killed or found the worker without work) |
| `kill-after-complete` | SIGKILL right after a worker completed its last job | every job ends once; the counter loss from the in-memory buffer is reported |
| `prefetch-kill-N` | SIGKILL of a worker at prefetch N (0 or 8) once it is seen full (every worker running, the prefetch taken) | every job ends once; reports how many claimed jobs never started and how long they waited |
| `prefetch-share-N` | none: two idle workers at prefetch N get a burst, then a trickle | every job ends once; reports jobs per worker and the longest claimed-but-not-started wait while the other worker had a free slot |
| `prefetch-stop-N` | SIGTERM of a worker at prefetch N once it is seen full | every job ends once; reports whether claimed jobs that never started ran while stopping, were handed back or were recovered, and how long until they ran |
| `kill-fan-out` | SIGKILL of the server routing messages while its transaction holds the claimed messages (seen from outside: rows an open transaction is writing, and the lease holder) | each message gets one set of children (one job per handler), one Routed row, and ends once; MISSED unless every row being written was written again after the kill |
| `kill-finalize` | SIGKILL of the server ending batches while its pass holds them | each batch ends once, consistent with its items, and releases its continuation once; MISSED as above |
| `kill-activation` | SIGKILL of the server activating scheduled jobs while its pass holds them | another server takes the lease over; each job is activated once and ends once; the takeover time is reported |
| `outbox` | an application process saving an order and enqueueing its job in one transaction is killed between the save and the commit; another has its commit's reply dropped | a job exists exactly when its order does, every journalled commit left both and every rollback neither |
| `recurring-kill-scheduler` | SIGKILL of the recurring scheduler's lease holder while its pass fires definitions | never two runs of one definition alive, no occurrence fired twice; occurrences passed over are reported |
| `recurring-kill-run` | SIGKILL of the worker running a recurring job's handler | as above, and the killed run is recovered once |
| `db-crash` / `db-crash-long` | the database container is killed (SIGKILL) under load and started again, down for 5 s or past `InvisibilityTimeout` | every job ends once, no process exits, every server beats again; the short outage keeps running jobs' claims (MISSED when the short outage was too long to prove it, or the long one did not pass the timeout) |
| `singleton-kill` / `singleton-pause` | the process running a cluster-singleton background service is killed, or paused until another server took it over | another server takes it over within the lease bound; a resumed holder stops within one heartbeat |
| `push-reset` / `push-silent` | the database ends a push listener's backend, or freezes it (SIGSTOP inside the container) so its connection carries nothing | no work lost; wake latency before, during and after is reported (push-reset is MISSED unless a probe was saved before the new listener appeared) |
| `bridge-kill-before-ack` | SIGKILL of an SQS listener (on a Floci emulator) after its save committed a batch's jobs and inbox rows and before the acknowledge reached the queue | one job per message, the queue empty at the end; MISSED unless committed messages came back from the queue |
| `kill-busy-no-restart` | as `kill-busy`, for `[NoRestart]` jobs | each ends Failed once, never requeued or run again |
| `holder-{mutex,semaphore,rate}-{kill,pause,cut}` | the worker running every slot of a limit is killed, paused, or has everything it sends to the database discarded | never more live attempts under a key than its limit; no job ends Deleted or Failed because the gone holder still held the key; whether the slot came back and how long the recovered job waited are reported (MISSED unless a same-key contender was refused while the holder ran every slot) |

`kill-busy`, `pause-late`, `reply-lost`, `cut-completion`, `outage-long`, `kill-after-complete`, `db-crash` and
`db-crash-long` also run in single-worker mode under the name with `-single` appended (dispatcher off on every
worker). In `reply-lost-single` the lost reply is the COMMIT's of the job's finalizing transaction: the relay marks
the connection by EF's update of the job row (`UPDATE warp.job SET`, `UPDATE [warp].[job] SET`; the providers' raw
statements on the job table alias it), lets that update's reply through and drops what follows, on SQL Server after
one TDS reply, on PostgreSQL from the connection's next send containing `COMMIT`. The worker's retry must find the
row no longer its run's and discard the attempt; it reports the retries and discards it logged.

A fault lands only when the target provably holds its jobs: a pinned handler records its start in the
effect store and then waits at a gate (a file the controller creates). The controller waits until two
attempts are recorded on the target's pid, then kills it. Nothing waits a fixed time.

The scenarios that interrupt the database rather than a process start their target through a relay
(`Controller/Relay.cs`): a TCP forwarder on a loopback port between that worker and PostgreSQL, which the
controller can switch to drop the bytes in one direction, drop both, reset every connection, or refuse new
ones. It does not read the protocol, so it cannot drop exactly the reply to one statement; a scenario that
needs that checks whether its fault landed and reports MISSED when it did not.

Each worker is started through `/bin/sh`, which runs it in the background and waits for it, so the worker is
the controller's grandchild. A stopped child (SIGSTOP) makes the runtime's child reaping on macOS loop on it
and never reap any other process; the shell takes that instead.

Workers run with shortened, public settings (`SuiteTimings`: `InvisibilityTimeout` 20 s,
`CancellationCheckInterval` 2 s, `StaleJobRecoveryInterval` 5 s, `HealthCheckInterval` 2 s), so a killed
worker's jobs are recovered in about half a minute instead of about five and a half.

## What a trial checks

`Ledger/` holds the checker; it is compiled into `Warp.Tests` too, where `LedgerCheckTestsBase` runs it
against staged ledgers on every provider. Hard invariants (any one fails the trial):

- **L1** every accepted job has exactly one row, and no row exists that nobody accepted
- **L2** the job ended in its expected state
- **L3** exactly one terminal log row, naming that state
- **L4** the row is clean: no run id, worker, keep-alive or pending cancellation left
- **L5** handler attempts (from the effect store) never exceed one plus one per recovery requeue (a hand-back or a Wait-mode reschedule comes before the handler)
- **L6** a completed job has a finished attempt; an unfinished attempt was on a process that died
- **L7** two attempts of one job never ran at the same time, unless a recovery row written before the later
  attempt started explains it, in a scenario that allows that (a paused worker's late attempt)
- **L8** `Processing` log rows never exceed claims (one, plus one per recovery requeue, hand-back or Wait-mode reschedule)
- **L9** recovery requeues only on jobs the fault could reach, hand-backs only there or where the scenario
  allows them (a graceful stop), and no cancellation rows
- **L10** a job the fault could not reach ran exactly once, with one `Processing` row (one more per hand-back
  where the scenario allows them); an exact requeue or attempt count holds where the scenario sets one
- **L11** a message or batch ended once, in its expected state, never terminal while a child of its own is not
  (also looked for during scenario 9's run), its continuation released exactly when its outcome releases it
- **L12** a message or batch has exactly its children: one job per handler and one Routed row for a message,
  the item count and the continuation batches for a batch
- **L13** `stats:requeued` and `stats:requeued-recovery` equal the recovery log rows
- **L14** outcome stats never count more jobs than ended that way
- **L15** the control trial is perfect, its success count included
- **L16** never more live attempts under a concurrency key than its limit; no held job ends Deleted or Failed
- **D1** no database deadlock in the control trial (every trial reports its count)
- **F1** after `reply-lost` and `cut-claim`, the faulted worker runs a new job and stops clean on SIGTERM
- each scenario's own: R1/R2 (recurring), S1/S2 (singleton), W1 (push), B1 (bridge), P1/P2 (database crash)

Re-runs, recovery time, the `stats:succeeded` deficit and each scenario's own measurements (the report's
last column) are reported, never failed: a handler killed mid-run is run again by design, and worker-path
counters are buffered in memory for up to two seconds.

## Output

`<output>/<run>/report.md` (verdict, one row per trial, each failure in words) and one folder per trial with
each worker's log, the effect store (`effects.db`), `journal.txt` (what happened when) and `ledger.json`;
a failed trial adds `findings.json` with the rows behind every finding. A failed trial's database is kept
until the run's container stops.
