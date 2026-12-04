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

`/work` is the load endpoint. In B it runs one EF query. In C–E it runs the same query and also publishes
one job through the outbox, and in D–E the worker runs that job. Knobs for D/E: `MF_WORKERS`, `MF_PREFETCH`,
`MF_DISPATCHER=0`, `MF_MAXPOOL` (Npgsql `Maximum Pool Size`). These are unset unless a run sets them.

Caveat: B's process still loads (and partly touches) `Warp.Core`, `Warp.Worker` and `Warp.Dashboard`, because
`Main` references them and the source-generated module initializer runs. About 2 MB of mapped image is
already in B.

## Endpoints

- `GET /__mem`: working set, GC info, `JitInfo`, threads, timers and loaded assemblies. On Linux it also
  reports the smaps breakdown (`Breakdown.cs`), glibc `mallinfo2` and cgroup `memory.stat`.
- `POST /__gc`: a full blocking, compacting GC (LOH included), then a snapshot.
- `POST /__trim`: glibc `malloc_trim(0)`, then a snapshot. The drop it causes is free memory that malloc was
  holding.
- `GET /__pending`, `GET /__threads`.

## Running

`run.sh` runs the whole matrix on a Linux host. It needs Docker and python3, plus the .NET SDK and Node if
the builds under `artifacts/` are missing. Every app runs in its own container (`--cpus 2 --memory 1g` by
default) against a `postgres:18` container. Phases: `attr levers jit conserve r2r composite timing sweep
cpus1`.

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
