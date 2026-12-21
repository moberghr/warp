# Warp fault suite

Runs Warp as separate worker processes against a real PostgreSQL database, injects a fault at a known
moment, and decides each trial from the final database state: every job the system accepted must reach
exactly one outcome.

## Running

Build, then run the apphost (workers are started from the same binary, so do not rebuild while a run is
going):

```sh
dotnet build src/benchmarks/Warp.FaultSuite/Warp.FaultSuite.csproj -c Release
src/benchmarks/Warp.FaultSuite/bin/Release/net10.0/Warp.FaultSuite run
src/benchmarks/Warp.FaultSuite/bin/Release/net10.0/Warp.FaultSuite run --scenarios=kill-busy --repeat=10
```

Options: `--scenarios=control,kill-busy,kill-all` (names from the table below; default: all), `--repeat=N`,
`--output=dir` (default `artifacts/fault-suite`), `--image=postgres:18`. Linux and macOS only (SIGKILL/SIGTERM). Docker is needed;
the run starts one PostgreSQL container of its own and removes it at the end.

Each trial gets one verdict:

- **PASS**: every invariant held.
- **FAIL**: an invariant broke, or the trial could not run to its end.
- **XFAIL**: it failed as known: the scenario is marked with the invariants it breaks today, the trial ran to
  its end, and its ledger broke only those. It is still run and checked, and its findings are written out like
  any other. In a marked scenario, any other invariant, a stuck job or a trial that could not run to its end is
  a FAIL.
- **XPASS**: it passed although marked as known to fail; time to take the mark off.
- **MISSED**: it passed, but the fault provably missed the moment it aims at, so the trial says nothing.

Exit code 0 when no trial failed unexpectedly (XFAIL does not count), 1 when one did, 2 for a usage error.

The `Fault suite` workflow (`.github/workflows/fault.yml`) runs the suite weekly, on demand and when another
workflow calls it. It is report-only: the run's exit code goes to the job summary with the report, and the
job itself never fails, so a finding never blocks a release.

## Scenarios

| Name | Fault | Must hold |
|---|---|---|
| `control` | none | every job runs exactly once, `stats:succeeded` equals the job count |
| `kill-busy` | SIGKILL of a worker holding two pinned jobs, while two other workers run a load | the two jobs are recovered once and complete elsewhere; no other job is requeued or run twice |
| `kill-all` | SIGKILL of every worker, each holding two pinned jobs, with a backlog waiting; fresh workers then start | the four jobs are recovered once by servers that never saw them; the backlog runs exactly once |
| `pause-late` | SIGSTOP of a worker holding two pinned jobs until they were recovered and completed elsewhere; then SIGCONT and its handlers return | the jobs keep the second attempts' outcome; the late completions change nothing (MISSED unless the worker logged each late completion as refused) |
| `reply-lost` | the database's replies to one worker are dropped while its completions are written, then its connections are reset | each job ends once, with no recovery when the write landed (MISSED when it provably did not) |
| `cut-completion` | a worker's completion writes never reach the database, then its database link is down until recovery has run | the two jobs are recovered once and complete once |
| `cut-claim` | the database's replies to one worker are dropped while it claims, then its connections are reset | the claimed jobs are recovered once and run once |
| `outage-long` | every worker's database link is down for longer than `InvisibilityTimeout`, under load | every job ends once; work resumes after the link is back |
| `rolling-stop` | each of three loaded workers in turn gets SIGTERM and is replaced | every job ends once; stopped workers hand back or finish what they held, nothing is left for recovery (MISSED when a stop had to be killed or found the worker without work) |
| `kill-after-complete` | SIGKILL right after a worker completed its last job | every job ends once; the counter loss from the in-memory buffer is reported |
| `prefetch-kill-N` | SIGKILL of a worker at prefetch N (0 or 8) once it is seen full (every worker running, the prefetch taken) | every job ends once; reports how many claimed jobs never started and how long they waited |
| `prefetch-share-N` | none: two idle workers at prefetch N get a burst, then a trickle | every job ends once; reports jobs per worker and the longest claimed-but-not-started wait while the other worker had a free slot |
| `prefetch-stop-N` | SIGTERM of a worker at prefetch N once it is seen full | every job ends once; reports whether claimed jobs that never started ran while stopping, were handed back or were recovered, and how long until they ran |

`kill-busy`, `pause-late`, `cut-completion` and `kill-after-complete` also run in single-worker mode under the
name with `-single` appended (dispatcher off on every worker). A lost commit reply in single-worker mode is not
exercised by this suite: its completion is one explicit transaction, which a byte relay cannot split; the retry
of that write is covered by `TransientFinalizingWriteTests` and `FinalizingWriteRetryTests` in `Warp.Tests`.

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
- **L5** handler attempts (from the effect store) never exceed claims (one, plus one per recovery requeue or hand-back)
- **L6** a completed job has a finished attempt; an unfinished attempt was on a process that died
- **L7** two attempts of one job never ran at the same time, unless a recovery row written before the later
  attempt started explains it, in a scenario that allows that (a paused worker's late attempt)
- **L8** `Processing` log rows never exceed claims
- **L9** recovery requeues only on jobs the fault could reach, hand-backs only there or where the scenario
  allows them (a graceful stop), and no cancellation rows
- **L10** a job the fault could not reach ran exactly once, with one `Processing` row (one more per hand-back
  where the scenario allows them); an exact requeue or attempt count holds where the scenario sets one
- **L13** `stats:requeued` and `stats:requeued-recovery` equal the recovery log rows
- **L14** outcome stats never count more jobs than ended that way
- **L15** the control trial is perfect, its success count included

Re-runs, recovery time, the `stats:succeeded` deficit and each scenario's own measurements (the report's
last column) are reported, never failed: a handler killed mid-run is run again by design, and worker-path
counters are buffered in memory for up to two seconds.

## Output

`<output>/<run>/report.md` (verdict, one row per trial, each failure in words) and one folder per trial with
each worker's log, the effect store (`effects.db`), `journal.txt` (what happened when) and `ledger.json`;
a failed trial adds `findings.json` with the rows behind every finding. A failed trial's database is kept
until the run's container stops.
