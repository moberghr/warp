---
sidebar_position: 1
---

# Batches and continuations

Two building blocks let you say *"run this once that has finished"* without timing anything yourself:

- A **continuation** is a job that waits (`Awaiting`) until its parent has finished, and then runs.
- A **batch** is a group of jobs that finishes as one: it ends when every job in it has ended, and a
  continuation of the batch runs after all of them.

Together they cover the two shapes that applications most often build by hand with timers:

| You want | Use |
|---|---|
| Run N jobs in parallel, then one step when all of them are done | A batch with a continuation ([N jobs, then one](#n-jobs-then-one)) |
| Stage 1, then stage 2, then stage 3 | A chain of continuations ([Stages in order](#stages-in-order)) |
| Run B after A | A continuation of a single job ([Continue one job](#continue-one-job)) |
| Run a step once every handler of a message is done | A batch that continues the message ([When a message's handlers are done](#when-a-messages-handlers-are-done)) |

Nothing has to be configured or switched on: both are part of `Warp.Core`, and the Orchestrator that
every server with a worker runs releases continuations and finishes batches.

## Continue one job

`IPublisher.Enqueue` with a parent id stages a job that waits for that parent:

```csharp
var paymentId = await publisher.Enqueue(new CapturePayment { OrderId = orderId });
await publisher.Enqueue(new SendReceipt { OrderId = orderId }, paymentId);
await publisher.SaveChangesAsync(ct);
```

`SendReceipt` sits in `Awaiting` until `CapturePayment` ends `Completed`; then it is `Enqueued` and runs
like any other job. The parent and the continuation can be staged in the same scope and saved together:
the continuation does not need the parent to be saved first.

A continuation can also wait for a time. It runs once its parent has completed **and** its time has come;
if the parent completes first, the continuation waits in `Scheduled` until then:

```csharp
await publisher.Schedule(new SendSurvey { OrderId = orderId }, DateTime.UtcNow.AddDays(1), paymentId);
```

A queue can be given as well (`Enqueue(job, parentJobId, queue)`, `Schedule(job, time, parentJobId, queue)`).
A continuation does not take its parent's queue: without one it goes on `DefaultQueue`.

A continuation of a single job runs only when the parent **succeeds**. A job has no
[`ContinuationOptions`](#continuationoptions) of its own (that is a property of a batch), so if the parent
fails, the continuation stays `Awaiting` until the parent is requeued and completes. See
[When a job fails, is deleted or cancelled](#when-a-job-fails-is-deleted-or-cancelled).

## Batches

Batches use `IBatchPublisher`, a separate service from `IPublisher`. Inject it where you need it:

```csharp
public sealed class ImportService(IBatchPublisher batches)
{
    public async Task<Guid> ImportAsync(IReadOnlyList<int> fileIds, CancellationToken ct)
    {
        var jobs = fileIds.Select(x => new ImportFile { FileId = x });
        var batchId = await batches.StartNew(jobs, name: "nightly-import");
        await batches.SaveChangesAsync(ct);

        return batchId;
    }
}
```

```csharp
Task<Guid> StartNew<T>(List<T> batchJobMessages, string? name = null,
    ContinuationOptions options = ContinuationOptions.OnlyOnSucceeded,
    Dictionary<string, object>? metadata = null, string? queue = null)
    where T : class, IJob;

Task<Guid> ContinueBatchWith<T>(List<T> batchJobMessages, Guid parentId, string? name = null,
    ContinuationOptions options = ContinuationOptions.OnlyOnSucceeded,
    Dictionary<string, object>? metadata = null, string? queue = null)
    where T : class, IJob;
```

Both also take any sequence of jobs (an array, a LINQ query) through `BatchPublisherExtensions`, so there is no
need for a `ToList()` first. The sequence is enumerated once.

- **`StartNew`** stages a batch whose jobs are `Enqueued` at once. Every job in one batch has the same type
  `T`; the batch must have at least one job (`ArgumentException`).
- **`ContinueBatchWith`** stages a batch that waits for `parentId`, which can be a job, another batch or a
  [message](#when-a-messages-handlers-are-done). Its
  jobs are `Awaiting` until the parent has finished, and are then all `Enqueued` at once.
- **`name`** is shown in the dashboard's batch list (a batch without one shows `—`).
- **`options`** decides how *this* batch ends when one of its jobs fails, and so whether *its* continuations
  run. See [`ContinuationOptions`](#continuationoptions).
- **`metadata`** is applied to every job in the batch, like `JobParameters.Metadata` on `Enqueue`:

  ```csharp
  var noRetry = new JobParameters().WithRetry(0).Metadata;
  await batches.StartNew(jobs, metadata: noRetry);
  ```

- **`queue`** puts the batch and every job in it on that queue. Without it the batch uses `DefaultQueue`,
  the same as `Enqueue`; a continuation batch does not take its parent's queue. A worker must
  [subscribe to the queue](/docs/patterns/jobs#named-queues), or the jobs wait in `Enqueued`.

Like `IPublisher`, `IBatchPublisher` only stages rows: nothing is written and nothing runs until
`SaveChangesAsync`. Both publishers use the scope's `DbContext`, so a batch, a plain job and your own
entities saved together commit together (see [Outbox pattern](/docs/features/outbox-pattern)). In a handler,
the handler saves: since 8.0 the worker does not save a handler's `DbContext`, and a batch staged without
`SaveChangesAsync` is discarded (Warp logs a warning when the scope ends).

### How a batch ends

A batch row starts `Processing` (a continuation batch starts `Awaiting`). It ends once every job in it has
reached `Completed`, `Failed` or `Deleted`. A job that is being retried has not ended: it is `Scheduled` or
`Enqueued` between attempts, so the batch waits for its last attempt.

| Jobs in the batch ended | `OnlyOnSucceeded` (default) | `OnAnyFinishedState` |
|---|---|---|
| all `Completed` | `Completed` | `Completed` |
| at least one `Failed` | `Failed` | `Completed` |
| at least one `Deleted`, none `Failed` | `Deleted` | `Completed` |

The batch's own state then decides its continuations: a `Completed` batch releases them, a `Failed` one
keeps them `Awaiting`, a `Deleted` one fails them.

## ContinuationOptions

```csharp
public enum ContinuationOptions
{
    OnlyOnSucceeded = 1,
    OnAnyFinishedState = 2,
}
```

The option belongs to the batch that is waited **on**, not to the continuation that waits. Pass it to the
`StartNew` (or `ContinueBatchWith`) that creates the batch whose outcome matters.

### `OnlyOnSucceeded` (default)

The continuation runs only if every job in the batch completed. Use it when the next step must not run on
partial data: a merge, an invoice run, a report that would be wrong with a region missing.

```csharp
var batchId = await batches.StartNew(regions, name: "sales-report");
await batches.ContinueBatchWith(new List<MergeSalesReport> { new() { Month = month } }, batchId);
await batches.SaveChangesAsync(ct);
```

If one region fails, the batch ends `Failed` and `MergeSalesReport` stays `Awaiting`. Fix the cause and
requeue the failed job (dashboard or `IJobCommandService.RequeueJob`): the batch goes back to `Awaiting`,
waits for that job, and when it completes the batch completes and the merge runs. Nothing else has to be
done by hand.

### `OnAnyFinishedState`

The continuation runs once every job in the batch has ended, whatever the outcome. The batch itself ends
`Completed`. Use it when the next step reports on or cleans up after the work rather than building on it:
a summary e-mail, releasing a lock, deleting temporary files.

```csharp
var batchId = await batches.StartNew(files, name: "thumbnails", options: ContinuationOptions.OnAnyFinishedState);
await batches.ContinueBatchWith(new List<SendThumbnailSummary> { new() { RunId = runId } }, batchId);
await batches.SaveChangesAsync(ct);
```

The continuation is not told which jobs failed. To report on them, have each job record its own outcome (in
your tables) and let the continuation read it, or have the continuation list the batch's failed jobs
(`IJobGroupQueryService`, registered by `AddWarp`):

```csharp
var failed = await jobGroups.GetJobGroupJobs(batchId, new BaseListRequest { PageSize = 100 }, state: "failed");
```

## N jobs, then one

The most common shape: fan out, then do one thing when everything is done. A batch for the N jobs and a
one-job continuation batch for the last step:

```csharp
public sealed class ProcessItem : IJob
{
    public int ItemId { get; set; }
}

public sealed class ItemsProcessed : IJob
{
    public Guid RunId { get; set; }
}

public sealed class StartRun : IJob
{
    public Guid RunId { get; set; }
}

public sealed class StartRunHandler(AppDbContext db, IBatchPublisher batches) : IJobHandler<StartRun>
{
    public async Task HandleAsync(StartRun job, CancellationToken ct)
    {
        var itemIds = await db.Items
            .Where(x => x.RunId == job.RunId)
            .Select(x => x.Id)
            .ToListAsync(ct);

        var items = itemIds.ConvertAll(x => new ProcessItem { ItemId = x });
        var batchId = await batches.StartNew(items, name: $"run-{job.RunId}");
        await batches.ContinueBatchWith(new List<ItemsProcessed> { new() { RunId = job.RunId } }, batchId, name: "run-finished");
        await batches.SaveChangesAsync(ct);
    }
}
```

The batch and its continuation are saved in one transaction, so there is never a batch without its last step.
Started from a handler, they share that handler's trace, so the [trace page](/docs/dashboard/trace) shows the
whole run as one graph.

Use a one-job **batch** for the last step (as above), not `IPublisher.Enqueue(job, batchId)`: the dashboard
lists a continuation batch under the batch's continuations, where a plain job hung on a batch is shown as one
more job of the batch.

## Stages in order

When stage 2 must not start before stage 1 has finished, chain continuations instead of scheduling each stage
at a clock time and hoping the one before it is done. With recurring jobs spaced apart:

```csharp
// Fragile: works only while each stage finishes within its hour.
await recurring.AddOrUpdateRecurringJob(new ImportOrders(), "import-orders", "0 1 * * *");
await recurring.AddOrUpdateRecurringJob(new RecalculateStock(), "recalculate-stock", "0 2 * * *");
await recurring.AddOrUpdateRecurringJob(new PublishStockFeed(), "publish-stock-feed", "0 3 * * *");
```

A slow import makes the recalculation read half-imported data, and a failed one runs the later stages anyway.
Keep one recurring job that starts the chain, and let each stage wait for the one before:

```csharp
await recurring.AddOrUpdateRecurringJob(new StartNightlyStock(), "nightly-stock", "0 1 * * *");

public sealed class StartNightlyStockHandler(IBatchPublisher batches) : IJobHandler<StartNightlyStock>
{
    public async Task HandleAsync(StartNightlyStock job, CancellationToken ct)
    {
        var importId = await batches.StartNew(new List<ImportOrders> { new() }, name: "stock-1-import");
        var stockId = await batches.ContinueBatchWith(new List<RecalculateStock> { new() }, importId, name: "stock-2-recalculate");
        await batches.ContinueBatchWith(new List<PublishStockFeed> { new() }, stockId, name: "stock-3-publish");
        await batches.SaveChangesAsync(ct);
    }
}
```

Each stage starts as soon as the one before it has completed, and not at all if it failed. A stage can be
any size: replace a one-item list with one job per warehouse, and the next stage waits for all of them.

When every stage is a single job and you do not need the dashboard's batch view, `IPublisher` alone does the
same:

```csharp
var importId = await publisher.Enqueue(new ImportOrders());
var stockId = await publisher.Enqueue(new RecalculateStock(), importId);
await publisher.Enqueue(new PublishStockFeed(), stockId);
await publisher.SaveChangesAsync(ct);
```

If a stage needs to start no earlier than a given time as well, schedule it under its parent
(`Schedule(job, time, parentJobId)`, see [Continue one job](#continue-one-job)).

## When a message's handlers are done

A message fans out to one job per handler. To run a step once all of them have ended, continue the message
with a batch: publish the message, and pass its id to `ContinueBatchWith`.

```csharp
var messageId = await publisher.Publish(new OrderPlaced { OrderId = orderId });
await batches.ContinueBatchWith([new OrderFullyHandled { OrderId = orderId }], messageId, name: "order-handled");
await publisher.SaveChangesAsync(ct);
```

`IPublisher` and `IBatchPublisher` share the scope's `DbContext`, so one `SaveChangesAsync` commits both.
The continuation batch waits in `Awaiting` while the message is routed and while any of its handler jobs is
still waiting or running. Once every handler job has ended, the message ends and the continuation runs if
the message `Completed`:

- **Every handler completed:** the message is `Completed` and the continuation runs.
- **A handler failed** (retries spent): the message is `Failed` and the continuation stays `Awaiting`, as
  under a batch's `OnlyOnSucceeded`. A message has no `ContinuationOptions` of its own.
- **A handler was skipped** (deleted by a Skip-mode `[Mutex]` or `[RateLimit]`): skipped handlers do not
  fail the message. It is `Completed` when at least one handler completed, and `Deleted` when every handler
  was skipped; the continuation of a `Deleted` message ends `Failed`.
- **The message has no handlers:** the router fails it, and the continuation stays `Awaiting`.

The message's detail page lists the continuation batch under **Flow**.

## When a job fails, is deleted or cancelled

"Fails" below means the job ended `Failed`: its retries are spent, a [retry decision](/docs/patterns/jobs#deciding-per-exception)
returned `Fail`, or it was [cancelled](/docs/features/cancellation) while running.

| What happened | `OnlyOnSucceeded` (default) | `OnAnyFinishedState` |
|---|---|---|
| A job in a batch fails | Batch `Failed`; its continuations stay `Awaiting` | Batch `Completed`; continuations run |
| That job is requeued and completes | Batch back to `Awaiting`, then `Completed`; continuations run | (already ran) |
| A job in a batch is deleted | Batch `Deleted`; its continuations end `Failed` ("parent job was deleted") | Batch `Completed`; continuations run |
| A single job with a continuation fails | Continuation stays `Awaiting` until the job is requeued and completes | not available for a single job |
| A single job with a continuation is deleted | Continuation ends `Failed` ("parent job was deleted") | not available for a single job |

- A continuation failed because its parent was deleted is itself a parent that ended: its own continuations
  wait (or fail) as the rules above say. A continuation **batch** failed this way fails all its jobs with it.
- A continuation that stays `Awaiting` stays there: it does not expire, and nothing times it out. Requeue the
  failed parent, or delete the continuation if it should no longer run.
- **Cancelling a batch** (`IJobCommandService.CancelBatch`, the **Cancel batch** action on the dashboard)
  deletes every job of the batch that has not ended yet, and the batch's waiting continuations with them,
  continuation chains included. Running jobs are stopped through their `CancellationToken` and end `Deleted` (`Completed` if the handler
  ignores the token and finishes).
  Jobs that already ended are left as they are. With either option nothing downstream of a cancelled batch
  runs. See [Cancelling a batch](/docs/features/cancellation#cancelling-a-batch).
- A running batch is not itself cancelled or deleted with `CancelJob` / `DeleteJob`: it ends when its jobs do.

## On the dashboard

- **Batches** (`/warp/batches`) lists every batch with its name, state and a progress bar (completed in green,
  failed in red), and filters by state: processing, awaiting (a continuation batch waiting for its parent),
  completed, failed, deleted. See [Batches](/docs/dashboard/workloads/batches).
- **Batch detail** shows the progress bar, its lifecycle events and a table
  of its jobs with their states (filterable by state). The **Flow** card links the parent the batch waits on
  and the continuation batches that wait on it, so a chain of stages can be walked from one batch to the next.
  **Cancel batch** is offered while the batch is processing or awaiting.
- **Job detail** of a single job lists the continuations waiting on it under **Flow**.
- **Trace** draws the whole run as one graph: a batch and its continuations take the trace of the code that
  started them (the handler's trace, inside a handler), so a fan-out and its last step appear together.

## Testing

`InMemoryPublisher` (`Warp.Core.Testing`) implements both `IPublisher` and `IBatchPublisher` and records every
batch, so the code that builds a batch and its continuation can be tested without a database:

```csharp
var publisher = new InMemoryPublisher();
var handler = new StartNightlyStockHandler(publisher);

await handler.HandleAsync(new StartNightlyStock(), CancellationToken.None);

publisher.Batches.Count.ShouldBe(3);
publisher.Batches[1].Kind.ShouldBe(PublishedBatchKind.Continuation);
publisher.Batches[1].ParentId.ShouldBe(publisher.Batches[0].Id);
```

It records what was published, not what the Orchestrator would do with it: to see a continuation run, use an
integration test with a real server ([Testing your app](/docs/operations/testing-apps)).

## See also

- [Jobs](/docs/patterns/jobs): enqueue, schedule, retries, named queues
- [Job cancellation](/docs/features/cancellation)
- [Recurring jobs](/docs/features/recurring-jobs): the cron trigger that starts a chain
- [Sagas](/docs/features/sagas): when the next step depends on messages that arrive over time, not on jobs you started
- [Demo shop: scheduling](/docs/demo-shop/scheduling#batches): a monthly report as a batch and a merge
