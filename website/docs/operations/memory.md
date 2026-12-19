---
sidebar_position: 3
---

# Memory Footprint

This page covers what a Warp server adds to an ASP.NET Core process's memory, where that memory goes, and the
runtime settings that reduce it. For memory while a server drains a queue (allocation per job, peak heap and process
memory beside jobs per second), see [Memory under load](../performance/index.md#memory-under-load). Those settings matter in memory-sensitive deployments, such as small containers
and many replicas. None of them is a Warp option: they belong to the .NET runtime, the C library or the container,
and they apply to the whole process.

## What a server adds

The measurements below come from Linux x64 with .NET 10 and Server GC (the ASP.NET Core default), in a container
with 2 CPUs. They compare against the same ASP.NET Core app with an EF Core context on PostgreSQL and no Warp.
"Private" memory is anonymous plus shared-anonymous memory: what the process holds of its own, without the mapped
DLLs.

| | Idle, after a GC | After 2,000 jobs, after a GC |
|---|---|---|
| `AddWarp` (publish only) | about +9 MB | about +35 MB |
| `AddWarpServer` (worker, defaults) | about +40 MB | about +50 MB |
| `AddWarpServer` + dashboard | about +50 MB | about +55 MB |

Where a server's share goes:

- **JIT code and runtime type data, about 25 MB.** Warp runs a lot of EF Core and Npgsql code that a small app
  never runs: the server tasks' queries, the server's own EF model, and the claim and completion statements. Code
  that periodic tasks call often is compiled up to three times (quick, instrumented and optimized). Some of this is
  EF Core code your own app may already have compiled.
- **Managed heap, about 9 MB live.** Most of it is EF models: the Warp entities on your context, plus Warp's own
  internal context, which maps the same tables (one model, shared by the server's work and the dashboard's).
- **Native memory.** glibc keeps freed memory in per-thread arenas after a burst of work.

The number of workers, the prefetch size and the connection-pool size have no measurable effect.

## A server that stays idle

The table above is taken right after a forced garbage collection. A server left idle holds more, and how much
changes over the first hours. Its server tasks allocate a little on every tick. The GC lets that garbage build up
to its generation-0 budget, which it sizes from the live heap and from the memory the process may use, and keeps
the memory committed after collecting it. As idle collections repeat, the GC shrinks the budget again.

Measured in a container with a 1 GB limit, a server held about 170 MB of private memory after 25 minutes of idle,
about 110 MB more than the same app without Warp. Most of that peak was the generation-0 budget. After 3 hours of
idle it held about 135 MB, about 75 MB more than the app without Warp. Freed native memory kept by glibc grows over
the same hours; `MALLOC_ARENA_MAX=2` (below) reduces it.

A memory limit bounds the early peak:

| Memory limit | Server, private memory after 25 minutes idle |
|---|---|
| Container limit 1 GB | about 175 MB |
| Container limit 512 MB | about 150 MB |
| Container limit 256 MB | about 135 MB |
| `DOTNET_GCHeapHardLimit=0x8000000` (128 MB heap) | about 135 MB |

Give the container a realistic memory limit, or set `DOTNET_GCHeapHardLimit`, when the first hour's peak
matters. Under a tighter limit the GC
collects more often. That costs a little CPU on an idle server and changes nothing about how jobs run. Keep the
heap limit well above the live heap plus your app's working set: allocations past a hard limit throw
`OutOfMemoryException`.

These settings did not lower the idle footprint: `DOTNET_GCgen0MaxBudget`, `DOTNET_GCgen0size`,
`DOTNET_GCConserveMemory`, `DOTNET_GCRegionSize`, Workstation GC, and turning the GC's dynamic adaptation off
(`DOTNET_GCDynamicAdaptationMode=0`, which raised it).

## After a burst of jobs

The .NET garbage collector runs when allocations pass a threshold it keeps adjusting, when the machine is low on
physical memory, or when code calls `GC.Collect`. A server that works through a burst of jobs allocates a lot and
grows its managed heap; once the burst ends it allocates very little, so the collector may not run again for a long
time. Meanwhile the heap stays the size the burst left it, and the memory the collector committed for it stays with
the process. On a machine shared with other services, with no swap, that memory is unavailable to them until the
collector gives it back.

What a host can set, all of it runtime configuration for the whole process:

- **A container memory limit.** Inside a container with a memory limit, the runtime treats the limit as the
  machine's physical memory, and the GC heap's default hard limit is 75% of it. The collector then works within that
  budget (see [A server that stays idle](#a-server-that-stays-idle)).
- **`System.GC.ConserveMemory`** (`DOTNET_GCConserveMemory`), 0 to 9: the higher the value, the harder the collector
  tries to keep the heap small, at the cost of more frequent collections and possibly longer pauses. It did not lower
  the idle footprint in the measurements on this page.
- **Workstation or Server GC** (`System.GC.Server`, the `ServerGarbageCollection` project property). Server GC keeps
  a heap and a collection thread per logical CPU; Workstation GC is the default for standalone apps, and a host such
  as ASP.NET Core picks its own default.
- **DATAS** (dynamic adaptation to application sizes), on by default since .NET 9 as part of Server GC: it adapts
  the number of heaps to the application's needs. `System.GC.DynamicAdaptationMode` (`DOTNET_GCDynamicAdaptationMode`)
  set to `0` turns it off; on this page that raised the idle footprint.

## Collecting when idle

Warp knows when its workers are idle, which a host does not easily know. `CollectWhenIdleAfter` (off by default)
uses that:

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.CollectWhenIdleAfter = TimeSpan.FromMinutes(2);
});
```

When the server has run at least one job since its last such collection and then has had no job running for that
long, it runs one full, blocking, compacting collection that asks the runtime to decommit as much memory as it can
(`GCCollectionMode.Aggressive`). Then it does nothing more until jobs have run again: an idle server collects once,
not on every check. It covers every worker group of the server, in both worker modes. A server with
`DisableWorker()` never collects. The idle time is counted from when the last job's monitoring ends, which is up to
two `LogFlushInterval` ticks (or `CancellationCheckInterval`, whichever is shorter) after the job finished.

A collection suspends every managed thread of the process while it runs, the threads serving HTTP requests
included. That suits a dedicated worker service better than a process that also serves requests; in such a process,
choose a long `CollectWhenIdleAfter`, or leave it off.

The numbers of each collection are in two places, once per idle period; nothing is written for the checks that
collect nothing, and nothing at all with the setting off:

- **The application's log**: one line at `Information` under the category `Warp.Worker.Services.HeapCollector`,
  in bytes:

  ```text
  Idle collection: heap 608174080 -> 157286400 bytes, committed 629145600 -> 220200960 bytes
  ```

- **The server's task log** in the database: one `ServerLog` row for this server with task `IdleCollection`, status
  `Completed`, the run's duration and the sizes in MB:

  ```text
  Collected after an idle period: heap 580 MB -> 150 MB, committed 600 MB -> 210 MB
  ```

  The server detail page shows the newest one under the working set in its Details card, as "Last idle collection",
  with its time and this message; the line is not there while the server has not collected (or the setting is off).
  The dashboard API returns all of them at `GET {prefix}/api/servers/{serverId}/logs?taskName=IdleCollection`.

- **heap**: before, the bytes the runtime counts as allocated at that moment (`GC.GetTotalMemory(false)`); after,
  the heap size the collection left (`GCMemoryInfo.HeapSizeBytes`).
- **committed**: the managed heap's committed bytes, the memory backing it (`GCMemoryInfo.TotalCommittedBytes`),
  before as the runtime last reported it and after this collection. The gap between committed and heap is
  roughly what the collector holds beyond the live objects; the drop in committed bytes is what this collection gave
  back.

## Settings that reduce it

Each setting below was measured on its own against the same server (Linux x64, idle after a GC / after 2,000 jobs
after a GC). They change the whole process, so the app's own memory drops too.

| Setting | Server memory | Cost |
|---|---|---|
| `PublishReadyToRun=true` | about -20 / -30 MB | A larger publish (about twice the size for the app) and a RID-specific build. Startup gets faster, not slower |
| `DOTNET_TieredPGO=0` | about -15 / -30 MB | Lower steady-state throughput: the JIT no longer optimizes hot code with runtime profiles |
| `DOTNET_TieredCompilation=0` | about -13 / -30 MB | Slower startup, and lower throughput for code that would have reached tier 1 later |
| `MALLOC_ARENA_MAX=2` | about -10 / -13 MB | More contention in native allocations under heavy multithreaded load |

`TieredPGO=0` and `TieredCompilation=0` trade CPU performance for memory, so measure your own throughput before
using either in production. ReadyToRun, `MALLOC_ARENA_MAX=2` and a memory limit are the ones to try first.

ReadyToRun is a publish property:

```xml
<PropertyGroup>
  <PublishReadyToRun>true</PublishReadyToRun>
  <RuntimeIdentifier>linux-x64</RuntimeIdentifier>
</PropertyGroup>
```

The others are environment variables, for example in a Dockerfile:

```dockerfile
ENV MALLOC_ARENA_MAX=2
ENV DOTNET_TieredPGO=0
```

Startup to the first completed job, measured on the same server: about 1.9 s with the JIT, about 1.3 s with
ReadyToRun, and about 1.1 s with a composite, self-contained ReadyToRun build (about 175 MB on disk).

## Settings that do not help

The following made no meaningful change after a GC: Workstation GC instead of Server GC, `DOTNET_GCConserveMemory`,
`DOTNET_GCgen0size`, a smaller `WorkerCount`, a smaller Npgsql `Maximum Pool Size`, and `MALLOC_TRIM_THRESHOLD_`.

Server GC matters more on a machine with many cores and no CPU limit, where it keeps more heaps. In a container with
a CPU limit of 1, .NET already falls back to Workstation GC.
