# Warp vs Hangfire

A comparison anyone can read and run again: one program, `Warp.Comparison`, that puts Warp and Hangfire through the
same steps against the same PostgreSQL, and a workflow, `.github/workflows/comparison.yml`, that runs it on a GitHub
runner. The published figures come from that workflow; the run's page has the table and the raw results.

## What is compared

Three arms, each with the same number of servers and workers (default 1 server × 10 workers):

| Arm | Configuration |
|---|---|
| `warp-dispatcher` | `AddWarpServer` with `UsePostgreSql()`, `WorkerCount` and `UseDispatcher = true`, every other setting at its default. Dispatcher mode is the default since 8.0: one claim serves the worker group and completions are written in batches. |
| `warp-single-worker` | The same with `UseDispatcher = false`: each worker claims, runs and completes its own job (the default before 8.0). |
| `warp-dispatcher-prefetch` | Dispatcher mode with `PrefetchCount = WorkerCount`: the group claims that many jobs ahead of its free workers (the default before 8.0). Not in the default set of arms. |
| `hangfire` | Hangfire 1.8.25 with Hangfire.PostgreSql 1.21.1, its default filters (automatic retry, statistics, continuations), `WorkerCount`, and `QueuePollInterval` at 1 s instead of 15 s, so an idle worker looks again after a second. |

Two jobs, identical in both libraries (`Jobs.cs`):

- **noop**: an empty handler. It measures the library alone: claiming a job, running it, recording that it finished.
- **work**: reads one row and updates it (`SELECT` then `UPDATE` on a 1,000-row table, the same SQL through Npgsql in both), so the job's own database work shares the server with the queue.
- **jitter**: waits 10 to 300 ms (`Task.Delay`). Each job's delay is fixed by its position in the backlog, so every arm gets the same delays in the same order. Workers free up one at a time, which shows how the queue refills them. Not in the default set of kinds.
- **mixed**: the three interleaved, as an application's queue would hold them. Of every ten jobs (by position in the backlog, the same in every arm), five are `work`, four are `noop` and one waits 1 to 30 ms (a tenth of the jitter delay, so the waits do not dominate the drain). Not in the default set of kinds.

## How a run goes

1. A fresh database. The library creates its schema; for `work` the row table is filled.
2. **Warm-up**, outside the measurement, on servers of its own: 200 jobs through the whole path, so the measured run does not pay for compiling code, building the EF model or the library's first-use setup.
3. **Preload**: N jobs are enqueued with no server running (Warp: one save per 1,000 jobs; Hangfire: 8 parallel clients, since it has no batch enqueue).
4. **The window**: the servers start, the harness waits until all N jobs have completed, the servers stop.

## What is measured, over the window

| Row | Source |
|---|---|
| Time to drain | Wall clock from starting the servers to the last job completed. |
| Jobs/s, first job to last | N divided by the time between the first and last completion, read from the library's own records (Warp's `Completed` log rows, Hangfire's `Succeeded` states). |
| Jobs/s, p10 to p90 | The rate over the middle 80% of completions, without ramp-up and tail. |
| Statements, WAL, database time | `pg_stat_statements` for the benchmark database: calls, `wal_bytes`, execution and planning time. |
| Commits | `pg_stat_database.xact_commit` for the benchmark database. |
| Worker process CPU, allocated | `Process.TotalProcessorTime` and `GC.GetTotalAllocatedBytes` of the process running the servers. |
| Peak and idle connections | `pg_stat_activity` for the benchmark database, sampled every 50 ms. |
| Allocated per job | `GC.GetTotalAllocatedBytes(precise: true)` over the window, divided by N. The **whole process**: the servers, and also the harness running beside them (the completion poll every 100 ms through its own EF context, the connection sampler's query every 50 ms, the claim-size listener). The memory sampler's own allocations are counted on its thread and taken off. |
| Peak managed heap | `GC.GetTotalMemory(false)` (no collection, so garbage not yet collected counts: what the process holds), the highest of the samples. |
| Managed heap after a full GC | After the servers stop (not yet disposed): a blocking, compacting full collection, finalizers, another one, then `GC.GetTotalMemory(false)`. What the process still holds after the drain. |
| Peak / final process memory | The OS's count. Linux: `RssAnon + RssShmem` from `/proc/self/status` (resident private memory, the "private" of the Memory Footprint page). Windows: private bytes. macOS: the resident set, which also counts mapped files. Final is read after that full GC. **Noisy**: it depends on the GC's budgets, the C library's arenas and what the OS reclaims, so read it as a range across runs. |
| Gen 0 / gen 2 collections | `GC.CollectionCount` over the window, per 1,000 jobs. |

**How memory is sampled.** A dedicated thread (not the thread pool) reads the managed heap and the process memory
every `--memory-sample-ms` (default 100; `0` turns sampling off and leaves the peaks empty). Nothing is added to
Warp, and the sampler never touches the database. A sample is a point in time: a peak shorter than the interval
can fall between two samples, so the sampled peak is a lower bound. The GC mode, runtime and OS are written with
every result: the harness is a console app, so it runs **Workstation GC** (concurrent), where an ASP.NET Core host
defaults to Server GC, which holds more. The memory rows are summarized for the Warp arms only.
| Claim statements per job | `pg_stat_statements` calls of Warp's job claim (both modes issue the same statement). |
| Jobs per claim, claims of 1 / 2–3 / 4+ jobs, empty claims | Warp's opt-in `warp.dispatcher.claim.size` histogram (dispatcher mode only), over the non-empty claims. |
| Ideal drain, idle worker slots | Jitter only. The sum of the delays the handlers ran divided by the worker count, and the worker count minus the average number of handlers running over the window. |

The harness's own work is left out of every row: its queries carry the tag `comparison-harness` (left out of the
statements), run on a connection with that application name (left out of the connections), and are subtracted from
the commits; the counters are read from a connection to the server's default database. Each row is divided by N.

## Run it

On GitHub: Actions › Comparison › Run workflow (inputs: jobs, servers, workers, rounds, arms, job kinds), or
`gh workflow run comparison.yml -f workers=10 -f servers=1`.

Locally, against a PostgreSQL with `pg_stat_statements` loaded (`.github/scripts/start-bench-postgres.sh` starts one):

```bash
dotnet build -c Release src/benchmarks/Warp.Comparison/Warp.Comparison.csproj
bin=src/benchmarks/Warp.Comparison/bin/Release/net10.0/Warp.Comparison
docker exec warpbench psql -U postgres -c "CREATE DATABASE cmp_hangfire"
$bin run --engine=hangfire --job=noop --jobs=20000 --servers=1 --workers=10 \
  --conn="Host=localhost;Username=postgres;Password=postgres;Database=cmp_hangfire" --out=results/hangfire.json
$bin summarize --results=results
```

Use a fresh database per run. `--jsonl=<file>` also appends each result to that file as one JSON line;
`summarize --jsonl=<file>` writes every result it read as JSON lines.

## Reading it fairly

- Both libraries run in one process on the same machine as PostgreSQL, which is capped at 2 CPUs and 4 GB.
- An empty job measures overhead, not your workload: a job that takes two seconds takes two seconds in either.
- Hangfire's PostgreSQL storage is a community package; its first-party SQL Server storage may behave differently. No SQL Server comparison is run here.
- Hangfire is referenced as a NuGet package (LGPL-3.0); none of its code is copied into this repository.
