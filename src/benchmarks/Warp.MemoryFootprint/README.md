# Warp.MemoryFootprint

How much memory Warp adds to an ASP.NET Core app, split into parts. Internal measurement harness:
not a test, not shipped, and it changes no Warp code.

## Variants (`MF_VARIANT`)

Same `Program.cs` for all; only the registrations differ.

| Variant | What it is |
|---|---|
| A | Empty minimal API (dropped from the reports: the baseline is B) |
| B | A + EF Core DbContext on PostgreSQL (Npgsql), queried once at startup |
| C | B + `AddWarp` (publish only) |
| D | B + `AddWarpServer`, worker on, defaults (dispatcher, default `WorkerCount`, default server tasks) |
| E | D + `AddWarpDashboard` / `MapWarpDashboard` |
| H | B + Hangfire server in the process (`AddHangfire` + `AddHangfireServer`, Hangfire.PostgreSql storage, defaults), compared with D |
| HD | H + `MapHangfireDashboard`, compared with E |

`/work` is the load endpoint. In B it runs one EF query. In C–E it runs the same query and also publishes
one job through the outbox, and in D–E the worker runs that job. Knobs for D/E: `MF_WORKERS`, `MF_PREFETCH`,
`MF_DISPATCHER=0`, `MF_MAXPOOL` (Npgsql `Maximum Pool Size`). These are unset unless a run sets them.
In H/HD `/work` enqueues a trivial Hangfire job (`HangfireNoopJob`) instead of publishing a Warp one; Hangfire code
lives only in `HangfireVariant.cs`, so the other variants never load its assemblies. `workerCount` in `/__mem` is the
job server's actual worker count (Warp's `WorkerCount`, Hangfire's `BackgroundJobServerOptions.WorkerCount`).
`MF_IDLEALLOC=<KB/s>` allocates garbage at that rate (does the allocation rate or the GC budget decide the idle
footprint?), `MF_STARTALLOC=<MB>` a garbage burst at startup, `MF_RETAIN=<MB>` that much live heap in small
objects, `MF_IDLEALLOC_THREADS=<n>` spreads `MF_IDLEALLOC` over n allocators. `MF_EVENTS=gc` (`driver.py --gc-events`)
records only the GC's history: per collection, the generation, the gen0 budget set for the next cycle and the heap
count. Knock-out knobs for D/E: `MF_NOWORKER=1` (`DisableWorker()`), `MF_TASKS_OFF=all` or a list of interval property
names (`OrchestrationInterval,...`): a null interval keeps the server task registered but never runs it (the
non-nullable `ScheduledActivationInterval` is set to a day instead). `MF_SCALE=<factor>` multiplies every idle
cadence (task intervals, worker polling, buffer flushes, application heartbeat; or only `MF_SCALE_PROPS`) by the
factor, for tick-rate experiments.

Caveat: B's process still loads (and partly touches) `Warp.Core`, `Warp.Worker` and `Warp.Dashboard`, because
`Main` references them and the source-generated module initializer runs. About 2 MB of mapped image is
already in B.

## Endpoints

- `GET /__mem`: working set, GC info, `JitInfo`, threads, timers and loaded assemblies. On Linux it also
  reports the smaps breakdown (`Breakdown.cs`), glibc `mallinfo2` and cgroup `memory.stat`.
- `POST /__gc`: a full blocking, compacting GC (LOH included), then a snapshot.
- `POST /__trim`: glibc `malloc_trim(0)`, then a snapshot. The drop it causes is free memory that malloc was
  holding.
- `GET /__events?reset=true` (with `MF_EVENTS=1`, or `driver.py --events`): the runtime's method loads (by namespace,
  tier, dynamic method name, code bytes) and GC allocation ticks (by type) since the last reset, from an in-process
  `EventListener` (`RuntimeEvents.cs`).
- `GET /__pending`, `GET /__threads`.

## Running

`run.sh` runs the whole matrix on a Linux host. It needs Docker and python3, plus the .NET SDK and Node if
the builds under `artifacts/` are missing. Every app runs in its own container (`--cpus 2 --memory 1g` by
default) against a `postgres:18` container. Phases: `attr levers jit conserve r2r composite timing sweep
cpus1 hf long` (`hf`: B, D, E, H, HD side by side; `long`: a 25-minute idle point, the steady state that a forced GC
hides).

```
src/benchmarks/Warp.MemoryFootprint/run.sh                 # everything
src/benchmarks/Warp.MemoryFootprint/run.sh attr levers     # attribution only
python3 src/benchmarks/Warp.MemoryFootprint/attribute.py artifacts/mf-results/<run>/results.jsonl --tag attr
python3 src/benchmarks/Warp.MemoryFootprint/analyze.py   artifacts/mf-results/<run>/results.jsonl
```

To run on macOS processes instead of containers, call `driver.py --platform mac ...` directly. It reports
`phys_footprint` and RSS. Under memory pressure macOS compresses and swaps memory, so treat RSS there with
suspicion.

## Reading the numbers

Trust private memory: anonymous + shmem. File-backed image pages are shared page cache, and their residency
swings with host memory pressure. A process that idles has its pages evicted, and a busy one keeps them.
Compare images only at `startup-gc`, before any reclaim.

## Staged jobs (`--staged`)

`dotnet run -c Release -- --staged` (with `MF_CS` pointing at a scratch database, which it recreates) measures what a
job staged through `IPublisher` costs before and during the save, against a floor of the same number of rows of a
two-column entity on the same context. It is a console run, not a variant; knobs are in `StagedJobs.cs`. Each reading
is the heap after a full blocking, compacting GC (`GCMemoryInfo`, not `GC.GetTotalMemory`, which read almost twice
the heap right after a large allocation burst); the peak during the save comes from a thread that forces a full
blocking GC every 25 ms. Modes separate Warp's part from EF Core's: `objects` builds the same `Job` + `JobLog` objects
the publisher builds and never tracks them, `attach` adds those to the context, `jobs` / `jobs-dbsave` go through
`IPublisher` and save through it or through the context. After each run it sends one small query on a fresh scope:
EF Core + Npgsql keep the last save's whole graph reachable after its scope ends until the next database command
(without Warp too), and without that query the next run's baseline carries it.
