---
title: Performance
description: What Warp costs per job, how it compares, and which settings to turn on for throughput.
---

# Performance

Warp's queue lives in your application database, so every statement the queue issues competes with your own queries. Warp 8.0 was built to issue as few as possible.

## At a glance

Measured on PostgreSQL 18 for 8.0, 1 server × 10 workers in dispatcher mode (the default), 20,000 jobs, the median of 3 runs on a GitHub runner ([run](https://github.com/moberghr/warp/actions/runs/45617194190)).

| | Empty jobs | Jobs that read and update a row |
|---|---|---|
| Throughput, first job to last | 10,388 jobs/s | 3,892 jobs/s |
| Database statements per job | 0.22 | 3.39 (2 are the job's own) |
| Database time per job | 0.061 ms | 0.261 ms |
| Worker CPU per job | 0.15 ms | 0.41 ms |
| Allocated per job (8.0) | 15.2 KB | 25.1 KB |
| Peak database connections | 5 | 15 |

- **[Warp vs Hangfire](./warp-vs-hangfire.md)**: the same jobs on the same database, with the harness in the repository. With default settings (dispatcher mode) Warp drained the queue 7 to 16 times sooner; in single-worker mode, 2.6 to 3 times sooner.
- **[8.0 against 7.7](../releases.md#a-faster-worker-and-less-database-work)**: statements, WAL and connections per job for 19 scenarios, on both databases, from the CI perf workflow.
- **[Memory under load](#memory-under-load)**: allocation, peak heap and process memory per worker mode and job kind, measured after 8.0.
- **[Memory benchmarks](../operations/benchmarks.md)**: the leak test and how to run the benchmark projects.
- **[Memory Footprint](../operations/memory.md)**: what a server adds to your process at rest, and the runtime settings that reduce it.

## Memory under load

What a server allocates and holds while it drains a queue, beside the throughput of the same runs. Measured in December 2026 on a GitHub `ubuntu-24.04` runner (4 vCPUs, Linux x64, .NET 10.0, Workstation GC), with PostgreSQL 18.7 in a container on the same machine capped at 2 CPUs and 4 GB, 1 server × 10 workers, 20,000 jobs, 3 runs per cell ([dispatcher runs](https://github.com/moberghr/warp/actions/runs/49259064251), [single-worker runs](https://github.com/moberghr/warp/actions/runs/49266269666)). Each value is the median; the peaks also give the lowest and highest run in brackets. These are newer than the 8.0 table above, and allocation per job has fallen since 8.0.

**What this means for you:** the heap a server keeps after the work is done was 12 to 15 MB in every mode and job kind after 20,000 jobs, and the [leak test](../operations/benchmarks.md#memory-leak-test) shows it stays flat over 100,000. The peak is a different matter: it depends on how fast the process allocates and how much garbage the GC lets build up between collections, so it rises with load. Single-worker mode allocates about five times as much per job as dispatcher mode and peaks higher; empty jobs, which allocate least, peak lowest. Size a container for the peak plus your application's own memory, not for the steady heap.

### Jobs that read and update a row

| | Dispatcher (default) | Dispatcher, `PrefetchCount = 10` | Single-worker |
|---|---:|---:|---:|
| Jobs/s, first job to last | 3,523 | 4,634 | 1,590 |
| Allocated per job | 14.8 KB | 13.3 KB | 74.8 KB |
| Peak managed heap | 124 MB (110–131) | 104 MB (103–145) | 165 MB (164–203) |
| Managed heap after the run, after a full GC | 15 MB | 15 MB | 12 MB |
| Peak process memory (noisy) | 260 MB (250–261) | 267 MB (255–269) | 290 MB (278–309) |

### Mixed jobs

Half the jobs read and update a row, four in ten are empty and one in ten waits 1 to 30 ms.

| | Dispatcher (default) | Dispatcher, `PrefetchCount = 10` | Single-worker |
|---|---:|---:|---:|
| Jobs/s, first job to last | 3,140 | 4,620 | 1,666 |
| Allocated per job | 14.4 KB | 12.0 KB | 72.9 KB |
| Peak managed heap | 122 MB (65–127) | 102 MB (82–109) | 162 MB (155–178) |
| Managed heap after the run, after a full GC | 15 MB | 15 MB | 13 MB |
| Peak process memory (noisy) | 246 MB (217–246) | 263 MB (251–265) | 272 MB (265–287) |

### Empty jobs

The handler does nothing, so this is Warp alone. These drains last 1 to 3 seconds in dispatcher mode, so their peaks come from fewer samples.

| | Dispatcher (default) | Dispatcher, `PrefetchCount = 10` | Single-worker |
|---|---:|---:|---:|
| Jobs/s, first job to last | 9,376 | 15,928 | 2,052 |
| Allocated per job | 8.2 KB | 7.3 KB | 70.4 KB |
| Peak managed heap | 63 MB (62–87) | 58 MB (53–64) | 128 MB (126–128) |
| Managed heap after the run, after a full GC | 14 MB | 14 MB | 15 MB |
| Peak process memory (noisy) | 165 MB (165–175) | 157 MB (147–178) | 226 MB (221–231) |

### What the rows mean

- **Allocated per job** is everything the process allocated while it drained the queue, divided by the jobs (`GC.GetTotalAllocatedBytes`). It includes the benchmark harness running beside the server, which polls for completion every 100 ms. It says how hard the garbage collector works, not how much memory is held.
- **Peak managed heap** is the largest .NET heap seen during the run, garbage not yet collected included. It is sampled every 100 ms on a thread of its own, so a peak shorter than that can fall between two samples: read it as "at least".
- **Managed heap after the run** is what is still live once the queue is drained and the server has stopped, after a full, blocking garbage collection.
- **Peak process memory** is resident anonymous and shared-anonymous memory as Linux counts it, the "private" memory of the [Memory Footprint](../operations/memory.md) page. It includes the runtime, compiled code, native buffers and the harness. It is **noisy**: it moves from run to run with the GC's budgets and the C library's arenas, so compare ranges, not single values.

The harness is a console app, so it runs Workstation GC; an ASP.NET Core app uses Server GC by default, which holds more memory for the same work. The harness is [`src/benchmarks/Warp.Comparison`](https://github.com/moberghr/warp/tree/main/src/benchmarks/Warp.Comparison), and its README describes every row. For what a server holds at rest and the runtime settings that lower it, see [Memory Footprint](../operations/memory.md).

## How Warp keeps the database quiet

These apply to dispatcher mode, the default since 8.0, unless noted.

- **Jobs are claimed in batches.** One statement claims work for every free worker in a group, so workers do not each poll the table.
- **Nothing is written between the claim and your handler.** The "Processing" log row is written later, with the first monitor flush or with the completion.
- **One keep-alive statement per worker group.** A single loop renews every running job and reads cancellations, where each job once had its own.
- **Completions are written many at a time.** Workers hand a finished job to the group's buffer and take the next one. One statement writes the batch. See [Batched Completions](../features/batched-completions.md).
- **Handlers are dispatched by generated code.** The source generator emits a typed call for each job type, so running a job involves no reflection. This applies in both modes.
- **The worker never builds your `DbContext`.** A handler that does not touch the database does not pay for one. This applies in both modes.
- **Job indexes are partial.** Four job indexes cover only the rows they are read for (waiting, scheduled, with a parent, with an expiry), so most state changes write fewer index entries.
- **Ids are time-ordered (UUID version 7).** On PostgreSQL, inserts land on the newest index pages.
- **Idle servers stay idle.** Cluster-wide tasks run once per tick for the whole cluster, and an idle run writes nothing.

## Settings for throughput

The dispatcher is on by default: one claim serves a worker group and completions are written in batches. For a busy queue, add database push, which is opt-in because it needs more from the database and the connection:

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();          // or opt.UseSqlServer()

    opt.UseDatabasePush();        // wake on enqueue instead of polling
});
```

| Setting | What it changes | Cost |
|---|---|---|
| [`UseDispatcher`](../operations/configuration.md#dispatcher-mode) (default `true`) | One claim serves the whole worker group, and completions are written in batches. Set it to `false` for single-worker mode, where each worker claims and completes its own job. | A finished job shows as `Processing` until its batch is written (up to 100 ms by default). After a crash, jobs whose completion was still buffered run again. |
| [`PrefetchCount`](../operations/configuration.md#worker) (default 0) | Buffers jobs ahead of the workers, so a worker that finishes starts its next job without a claim round trip: about 16% more empty jobs per second at `WorkerCount` on one server. | A prefetched job waits behind its own server's running jobs even while another server is idle, and waits for crash recovery if that server dies. Keep it at 0 for long-running jobs or several servers. |
| [`UseDatabasePush()`](../features/db-push.md) | Workers wake within about 50 ms of an enqueue, on any server. | Needs a session-mode connection on PostgreSQL, and Service Broker on SQL Server. |
| [`CompletionBatchSize`](../features/batched-completions.md) | How many completions one statement writes (default 50). | Larger batches lock more rows per transaction. |
| [`AddWorkerGroup`](../operations/configuration.md#worker-groups) | Separate worker pools per queue, so a bulk queue cannot starve a critical one. | More groups to size. |

Handlers must be safe to run more than once in every mode. Mark the ones that are not with [`[NoRestart]`](../features/no-restart.md).

## Measuring your own workload

The repository has these benchmark projects under `src/benchmarks/`:

- `Warp.Comparison`: one server draining a preloaded queue, as in the tables above: throughput, database statements, CPU, allocation and memory per job, for each worker mode and job kind.
- `Warp.ServerBenchmarks`: full-server scenarios (throughput, statements per job, allocation), the memory leak test, and the load labs.
- `Warp.Benchmarks`: the in-memory mediator against MediatR.
- `Warp.PerfTest`: database statements per second for an idle or lightly loaded server.

Run the labs from a container on the same Docker network as the database. Going through Docker Desktop's port forward adds about 0.9 ms to every round trip, which is enough to dominate the result. `src/benchmarks/Warp.ServerBenchmarks/Lab/README.md` has the commands.

Two runs of the same workload can differ by several percent. Interleave the things you are comparing and take the median of several runs.
