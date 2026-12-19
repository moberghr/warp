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

## Memory after a burst

A server that has just drained a large queue often keeps a high working set for a long time afterwards, even when it
has nothing left to do. That is how the .NET garbage collector works, not memory Warp holds on to:

- **The heap grows under load and stays that size while nothing allocates.** The collector sizes its budgets from
  the work it sees, so a burst of jobs grows the managed heap. A collection runs when allocations pass a budget, when
  the machine (or the container, whose limit counts as its physical memory) is low on memory, or when code calls
  `GC.Collect`. A process that has gone quiet triggers none of these, so the heap keeps the size the burst gave it.
- **Large payloads land on the large object heap.** An object of 85,000 bytes or more, such as the buffer for a big
  job payload or result, goes on the large object heap, which is collected only with generation 2 and is not
  compacted by default. It can stay large and fragmented after the burst.
- **Working set is not memory in use.** The working set counts the pages of the process that are resident in
  physical memory: the live objects, the space the collector keeps committed for the next allocations, and native
  memory. The managed objects still alive are usually a small part of it. When memory runs short, that pressure
  itself starts a collection and the runtime gives memory back.

What a host can set, for the whole process (none of these is a Warp option):

| Setting | Where | What it does |
|---|---|---|
| `System.GC.ConserveMemory`, 0 to 9 | `runtimeconfig.json`, a `RuntimeHostConfigurationOption` item, or `DOTNET_GCConserveMemory` | 0 (the default) changes nothing; higher values keep the heap smaller at the cost of more frequent collections and possibly longer pauses, and any non-zero value compacts a fragmented large object heap. Microsoft suggests starting between 5 and 7 |
| Workstation garbage collection | `<ServerGarbageCollection>false</ServerGarbageCollection>`, `System.GC.Server: false` or `DOTNET_gcServer=0` | ASP.NET Core uses server garbage collection by default: one heap and one collector thread per logical CPU, tuned for throughput. When memory matters more than CPU (modest load, or several apps on one machine), workstation garbage collection can keep a much smaller heap: in Microsoft's example the working set drops from 500 MB to 70 MB |
| A container memory limit | The container runtime | The runtime treats the limit as the machine's physical memory and caps the managed heap at 75% of it by default (`System.GC.HeapHardLimitPercent`), so the heap is sized to the container rather than to the host |

Since .NET 9, server garbage collection also adapts its heap to the application's long-lived data and shrinks it as
demand falls (dynamic adaptation, on by default; `DOTNET_GCDynamicAdaptationMode=0` turns it off). The measurements
in [Settings that do not help](#settings-that-do-not-help) were taken idle after a forced collection, where
`ConserveMemory` and workstation garbage collection made no difference; their effect is on how far the heap grows
under load and what is left after it.

**Warp does not force collections.** A collection is process-wide: it pauses and scans your application's objects
as well as Warp's, and only the host knows when that is cheap. Microsoft advises against calling `GC.Collect` in
production ASP.NET Core apps. A host that still wants one when it is idle can call it from a background service of
its own, for example after a quiet period. To have the next collection compact the large object heap too, set
`GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce` before it.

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
