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

Options: `--scenarios=control,kill-busy,kill-all` (default: all), `--repeat=N`, `--output=dir` (default
`artifacts/fault-suite`), `--image=postgres:18`. Linux and macOS only (SIGKILL/SIGTERM). Docker is needed;
the run starts one PostgreSQL container of its own and removes it at the end.

Exit code 0 when every trial passed, 1 when one failed, 2 for a usage error.

## Scenarios

| Name | Fault | Must hold |
|---|---|---|
| `control` | none | every job runs exactly once, `stats:succeeded` equals the job count |
| `kill-busy` | SIGKILL of a worker holding two pinned jobs, while two other workers run a load | the two jobs are recovered once and complete elsewhere; no other job is requeued or run twice |
| `kill-all` | SIGKILL of every worker, each holding two pinned jobs, with a backlog waiting; fresh workers then start | the four jobs are recovered once by servers that never saw them; the backlog runs exactly once |

A fault lands only when the target provably holds its jobs: a pinned handler records its start in the
effect store and then waits at a gate (a file the controller creates). The controller waits until two
attempts are recorded on the target's pid, then kills it. Nothing waits a fixed time.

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
- **L7** two attempts of one job never ran at the same time
- **L8** `Processing` log rows never exceed claims
- **L9** requeues and hand-backs only on jobs the fault could reach, and no cancellation rows
- **L10** a job the fault could not reach ran exactly once; an exact requeue count holds where the scenario sets one
- **L13** `stats:requeued` and `stats:requeued-recovery` equal the recovery log rows
- **L14** outcome stats never count more jobs than ended that way
- **L15** the control trial is perfect, its success count included

Re-runs, recovery time and the `stats:succeeded` deficit are reported, never failed: a handler killed
mid-run is run again by design, and worker-path counters are buffered in memory for up to two seconds.

## Output

`<output>/<run>/report.md` (verdict, one row per trial, each failure in words) and one folder per trial with
each worker's log, the effect store (`effects.db`), `journal.txt` (what happened when) and `ledger.json`;
a failed trial adds `findings.json` with the rows behind every finding. A failed trial's database is kept
until the run's container stops.
