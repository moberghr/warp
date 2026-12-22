---
sidebar_position: 5
---

# Job Cancellation

A running job can be stopped in two ways. Both ask the handler to stop through its `CancellationToken`; they differ in where the job ends.

| Request | Service method | A running job ends | Afterwards |
|---|---|---|---|
| **Cancel** | `IJobCommandService.CancelJob(id)` | `Failed`, reason `cancelled` | Stays in the Failed list until you requeue or delete it. Never retried. |
| **Delete** | `IJobCommandService.DeleteJob(id)` | `Deleted` | Expires after `JobExpirationTimeout` like any deleted job. Never retried. |

Neither request changes the job's state at once: the job stays `Processing` until the handler has stopped.

## How It Works

1. **Request**: `CancelJob(id)` sets `CancellationMode = GracefulFail` on a processing job; `DeleteJob(id)` sets `CancellationMode = Graceful`. The job stays in `Processing` state.
2. **Worker detects**: the worker group's `RunningJobMonitor` checks every `CancellationCheckInterval` (default 5s). When it sees `CancellationMode != None`, it cancels the handler's `CancellationToken`.
3. **Handler stops**: the handler observes the token and throws. The worker ends the job `Failed` (cancel) or `Deleted` (delete).
4. **Handler ignores**: if the handler completes despite the cancellation, the job is marked `Completed`. The work happened, and that's the truth.
5. **Handler fails, or the job would run again**: the request still wins, even when the attempt ends before the worker has noticed it. For a cancel, an attempt that a retry, a `Wait` limit, a rate limit or an open circuit would put back on the queue ends `Failed` with the reason `cancelled` instead; an attempt that fails with no retry left keeps its own failure. For a delete, a failed attempt or one that would run again ends `Deleted`. Either way the job never runs again, and the exception stays in the job's log.

```
CancelJob(processingJobId)
  → CancellationMode = GracefulFail (state stays Processing)
  → RunningJobMonitor detects CancellationMode
  → Handler's CancellationToken cancelled
  → Handler stops → state = Failed (reason cancelled), no ExpireAt
  → Handler finishes anyway → state = Completed
  → Handler fails, a retry left → state = Failed (reason cancelled), not retried
  → Handler fails, no retry left → state = Failed (its own failure)

DeleteJob(processingJobId)
  → CancellationMode = Graceful (state stays Processing)
  → RunningJobMonitor detects CancellationMode
  → Handler's CancellationToken cancelled
  → Handler stops → state = Deleted, ExpireAt set
  → Handler finishes anyway → state = Completed
  → Handler fails, or would run again → state = Deleted, not retried
```

### A cancelled attempt is never retried

Once the job's token is cancelled, whatever the handler throws ends the attempt as cancelled. It does not have to be an `OperationCanceledException`: a handler or a library that wraps the cancellation in an exception of its own (`new InvalidOperationException("…", taskCanceledException)`, an HTTP client's own exception type) is treated the same. The retry policy does not spend a retry on it, the circuit breaker does not count it as a failure, and no issue is raised for it. The original exception is logged at Debug.

In 9.1 and earlier only an `OperationCanceledException` was recognised, so a wrapped cancellation was taken for an ordinary failure and the global retry policy ran the cancelled job again.

A host shutdown is not a cancellation: Warp does not cancel a running handler's token when the host stops. The handler runs on until `HostOptions.ShutdownTimeout`, and a job that is still running then stays `Processing` for [crash recovery](../operations/crash-recovery.md) to requeue.

The token is also cancelled when the job is no longer this attempt's: [crash recovery](../operations/crash-recovery.md) requeued it after its worker missed its keep-alives, and another worker may already run it again. That attempt ends without writing anything (no state, log row, counter or issue), since the job belongs to the new attempt; it is not retried either. This is best effort: a takeover noticed only after the worker has checked ends with the attempt's write sent and refused, so it still cannot change the new attempt's job.

### What Cancel does to a job that is not running

`CancelJob` only acts on a `Processing` job. On a job in any other state (`Enqueued`, `Scheduled`, `Completed`, `Failed`, `Deleted`) it does nothing; to keep a waiting job from running, delete it. It also does nothing to a running message or batch: it has no handler of its own and ends when its children do. Stop a batch with [`CancelBatch`](#cancelling-a-batch), or cancel or delete the children of a message one by one. `DeleteJob` leaves a running message or batch alone for the same reason; one that is not running yet is deleted as before. It also does nothing when a cancel or a delete is already pending on the job. It throws `ArgumentException` when the job does not exist.

`DeleteJob` on a job with a cancel pending turns the request into a delete, also when the worker has already picked the cancel up, as long as it has not written the job yet. Once the job has ended `Failed`, delete it then.

### What a cancelled job leaves behind

- **State**: `Failed`, with no expiry. Like every failed job it stays until you requeue or delete it. A requeue runs it again from the start, with its retry budget as it was.
- **History**: a `CancellationRequested` entry when the request was made, and a `Failed` entry "Job was cancelled by user and marked failed; it is not retried" when the handler stopped. A deleted running job gets a `Cancelled` entry instead.
- **Counters**: `stats:failed` and `stats:failed-cancelled`. A deleted running job counts under `stats:deleted` with no reason. See [Queue Metrics](./queue-metrics.md#reasons).
- **Not counted as an error**: no issue ([error grouping](./error-grouping.md)), no circuit-breaker failure, no failed execution in the job type's metrics.
- **Parents**: for a batch, a message or a continuation the cancelled job is a failed job like any other. With the default `ContinuationOptions.OnlyOnSucceeded` a batch or message with a failed child ends `Failed` (a deleted child of a batch ends it `Deleted`), and a continuation of the cancelled job does not run; with `OnAnyFinishedState` it does.

If the worker that runs the job dies before the handler stops, crash recovery settles the request: a job with a cancel pending ends `Failed` (`stats:failed-cancelled`), one with a delete pending ends `Deleted`. Neither is requeued.

## Dashboard

A running job's detail page has two buttons: **Cancel** (the job ends Failed) and **Delete** (the job ends Deleted).

Processing jobs with a cancel or a delete pending show a **"Cancelling..."** badge in orange instead of the normal "Processing" badge. This is visible in both the job list and job detail pages.

The job remains in the Processing tab until the handler actually exits. The dashboard shows the truth about what the worker is doing.

The API route is `POST {prefix}/api/jobs/{jobId}/cancel`, next to `POST {prefix}/api/jobs/{jobId}/delete`.

## Writing Cancellable Handlers

Always check `CancellationToken` in long-running handlers:

```csharp
public class LongRunningHandler : IJobHandler<LongRunningRequest>
{
    public async Task HandleAsync(LongRunningRequest message, CancellationToken ct)
    {
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            await ProcessItem(item);
        }
    }
}
```

If your handler ignores the token, cancellation still works, but the handler runs to completion and the job is marked `Completed`, not `Failed` or `Deleted`.

## Cancelling a Batch

`CancelBatch(batchId)` cancels a whole batch in one call (surfaced as a **Cancel** action on the batch detail page). It is **transitive**: it walks the `ParentJobId` tree breadth-first from the batch and gracefully cancels every non-terminal descendant: not just the direct children, but also pending continuations reached *through* children that have already finished. Jobs already in a terminal state (`Completed`, `Failed`, `Deleted`) are left untouched, so cancelling a mostly-finished batch only affects the work still outstanding.

Each job of a cancelled batch follows the same path as a single `DeleteJob`, not `CancelJob`: `CancellationMode = Graceful`, the handler's token is cancelled on the next monitor tick, and the job settles to `Deleted` once the handler exits (or `Completed` if it ignores the token and finishes). A job that fails in the meantime is not retried. Passing a non-batch id throws `ArgumentException`. What a cancelled batch means for its continuations: [Batches and continuations](/docs/features/batches-and-continuations#when-a-job-fails-is-deleted-or-cancelled).

## CancellationMode Enum

| Value | Description |
|-------|-------------|
| `None` (0) | No cancellation requested |
| `Graceful` (1) | A delete was requested: cancel the token, the job ends `Deleted` |
| `GracefulFail` (2) | A cancel was requested: cancel the token, the job ends `Failed` and is not retried |

### Rolling upgrades

`GracefulFail` is a new value of an existing column, so there is no migration. A worker of 9.1 or earlier treats every value other than `None` as a delete: while such workers are still running, a cancel of a job on one of them stops the handler and ends the job `Deleted`. Upgrade every server before relying on Cancel leaving the job `Failed`.

A custom `IWarpSqlQueries<TContext>` implementation implements `RenewRunningJobsWithModeAsync` and `RenewRunningJobsAndReportAsync`, returning each job's stored mode. In 10.x the first had a default that reported every request as a delete; since 11.0 neither has a default (see [Upgrading to 11.0](../operations/upgrading-to-11.md)).
