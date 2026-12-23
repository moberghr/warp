---
sidebar_position: 2
---

# Jobs

Jobs implement `IJob` and have a **single handler**. They support scheduling, retries, continuations, batches, named queues, and mutex.

## Define a job

```csharp
public class GenerateReport : IJob
{
    public int ReportId { get; set; }
}

public class GenerateReportHandler : IJobHandler<GenerateReport>
{
    public async Task HandleAsync(GenerateReport message, CancellationToken ct)
    {
        // Generate the report
    }
}
```

## Enqueue

```csharp
await publisher.Enqueue(new GenerateReport { ReportId = 1 });
```

## Schedule

```csharp
await publisher.Schedule(new GenerateReport { ReportId = 1 }, DateTime.UtcNow.AddHours(1));
```

## Retries

Declare retry policy on the handler:

```csharp
[Retry(3)]
public class GenerateReportHandler : IJobHandler<GenerateReport>
{
    // ...
}
```

Or on the job class:

```csharp
[Retry(3, Delays = [15, 60, 300])]
public class GenerateReport : IJob
{
    public int ReportId { get; set; }
}
```

Override per-enqueue via metadata:

```csharp
await publisher.Enqueue(new GenerateReport { ReportId = 1 },
    new JobParameters().Configure<IRetryMetadata>(m => m.MaxRetries = 5));
```

Configure global defaults inside the `AddWarpServer` lambda:

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.AddRetry(o =>
    {
        o.MaxRetries = 3;
        o.Delays = [15, 60, 300]; // seconds
        o.JitterFactor = 0.2;     // ±20% random jitter on each delay (default: 0, no jitter)
    });
});
```

Priority: per-enqueue metadata > handler attribute > job attribute > global `RetryOptions`. A retry policy
is **atomic per rung** — whichever rung wins supplies both `MaxRetries` and `Delays`, and fields are never
merged across rungs, so `WithRetry(5)` at publish takes the global schedule beneath it rather than an
attribute's. The winner is resolved once, at the job's first execution, and written onto the row; see
[Where do I declare the policy?](/docs/features/mutex#where-do-i-declare-the-policy-contract-vs-handler).

Failed jobs are retried automatically. Crash requeues (server died mid-execution) do **not** count against the retry limit.

`JitterFactor` is a multiplicative, global-only jitter applied to each computed delay: `delay * (1 + JitterFactor * rand(-1, 1))`. Clamped to `[0, 1]`. Useful when many jobs fail at the same time (e.g. downstream outage) to spread their retry attempts and avoid a thundering herd.

### Deciding per exception

By default every exception is retried the same way. `Decide` lets you choose per exception: retry on the
normal schedule, retry after a specific delay, or fail now without spending the remaining retries:

```csharp
opt.AddRetry(o =>
{
    o.MaxRetries = 5;
    o.Decide = ctx => ctx.Exception switch
    {
        ValidationException => RetryDecision.Fail,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => RetryDecision.RetryAfter(TimeSpan.FromMinutes(2)),
        HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError } => RetryDecision.Fail,
        _ => RetryDecision.Retry,
    };
});
```

The context carries `Exception`, `Attempt` (1 = the first execution), `MaxRetries` (the job's resolved
budget), `RequestType`, `HandlerType` and `JobId`, so rules for one job type go in the same callback.

| Decision | What happens |
|---|---|
| `RetryDecision.Retry` | The normal schedule: `Delays`, `JitterFactor`, one retry spent. |
| `RetryDecision.RetryAfter(delay)` | Rescheduled after exactly `delay` (no jitter, so a `Retry-After` value is honoured), one retry spent. |
| `RetryDecision.Fail` | The job is `Failed` now, no retry spent. Counted as `stats:failed-non-retryable`, not `retry-exhausted`. |

- The callback runs only for a failed attempt that **still has budget**. It can spend the budget or decline it,
  never add to it: once the retries are used up the job fails as `retry-exhausted`, as before, without calling it.
- A callback that throws, or returns `null`, means `Retry`; the throw is logged at Warning and the handler's
  exception stays the job's failure.
- With `AddTimeout()` in `Fail` mode, the `TimeoutException` reaches the callback like any other exception
  and is retried unless you return `Fail` for it.
- A circuit breaker counts a `Fail` decision as one failure, the same as that job exhausting its retries.
- An attempt that was cancelled (a cancel or a delete of the running job) is never retried and never reaches
  the callback, whatever the handler throws once its token is cancelled. See
  [Job Cancellation](/docs/features/cancellation).
- The callback is global; there is no per-handler variant. Match on `ctx.RequestType` / `ctx.HandlerType`.

## Run again later (poll until done)

A handler that waits for something outside itself (a render, a report, a payment settling) can end its run with
"not yet, run me again later" instead of failing or sleeping. Register the addon, then call `RunAgainIn`:

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.AddRunAgain(); // default limit: 20 runs again per job
});

[RunAgainLimit(30)]
public class CheckRenderHandler : IJobHandler<CheckRender>
{
    private readonly IJobContext _context;
    private readonly IRenderClient _client;

    public CheckRenderHandler(IJobContext context, IRenderClient client)
    {
        _context = context;
        _client = client;
    }

    public async Task HandleAsync(CheckRender job, CancellationToken ct)
    {
        var status = await _client.GetStatus(job.RenderId, ct);
        if (status is RenderStatus.Pending)
        {
            // Grow the delay yourself if you want: the count is 0 on the first run. The shift is
            // capped so a high count cannot overflow into a zero or negative delay.
            var minutes = Math.Min(2 << Math.Min(_context.RunAgainCount(), 4), 30);
            _context.RunAgainIn(TimeSpan.FromMinutes(minutes));

            return;
        }

        // ... the render is done
    }
}
```

- **The same job runs again**: the row goes back to `Scheduled` for that time, with the same id and trace. No new
  job is created. Scheduled activation, which runs every `ScheduledActivationInterval`, makes it `Enqueued` once it is
  due, and a worker then picks it up.
- **It is neither a failure nor a retry.** The retry count is untouched and the retry budget is not spent. Each run
  again is counted as `stats:requeued` and `stats:requeued-run-again`, so the Counters page tells "still waiting"
  from "failing".
- **The limit.** `[RunAgainLimit(n)]` on the job class or the handler (the handler's wins), else the default given to
  `AddRunAgain(defaultMaxRuns)`. It bounds how many times the job is run again, not how many times its handler runs:
  with `[RunAgainLimit(3)]` the job can be run again three times, and a fourth request ends it. A retry or a crash
  recovery runs the handler again without counting toward the limit. A request past the limit ends the job `Failed` with the reason `run-again-limit` (`stats:failed-run-again-limit`).
  Like any failed job it is kept until someone deletes or requeues it. With a circuit breaker, register
  `AddCircuitBreaker()` before `AddRunAgain()`: then a run that asks to run again, at its limit or below it, is
  neither a failure nor a success, since a poll that never finished says nothing about the dependency. It counts
  no failure and resets no count, and a half-open circuit's probe is handed to the next job. In the other order
  the breaker settles before the request becomes an outcome and reads such a run as a successful one: it closes
  a half-open circuit and resets a closed circuit's count.
  A `[RunAgainLimit]` value is resolved at the job's first run and written onto the row
  (`IRunAgainMetadata.RunAgainMaxRuns`), so it stays fixed for that job. The `AddRunAgain` default is not written:
  it is read at every run, so changing it also changes jobs that are already running again.
- **The delay must be positive**; `RunAgainIn` throws `ArgumentOutOfRangeException` otherwise. Called twice in one
  run, the last delay wins. `RunAgainCount()` reads how many times the job has been run again.
- **A throw wins.** If the handler throws after `RunAgainIn`, the request is dropped and retry decides as for any
  failure. An outcome another behaviour set (a timeout, a mutex) also wins over the request.
- **Cancel and delete.** A job cancelled while it runs ends `Failed` as cancelled instead of running again; a deleted
  one ends `Deleted`.
- **Timeout.** A `PerAttempt` timeout gives every run a fresh budget. A `Total` timeout keeps counting across runs,
  and once its deadline has passed the job is not run again, even if the handler ignores its token and returns
  after `RunAgainIn`, also at the run-again limit: the run ends as a timed-out run does (`Delete` mode: `Deleted`; `Fail` mode: the timeout
  failure, which retry sees as usual). This holds in either registration order of `AddTimeout` and `AddRunAgain`.
- **Messages.** A routed message's handler job runs again with the same handler, and its message waits for it.
- **In-memory sends.** An in-memory `Send` made from a job's handler shares the job's context, so `RunAgainIn`
  called in it asks for the enclosing job to run again. With `Mediator.ScopePerSend` on, the send gets a scope of its
  own, and `RunAgainIn` throws as it does in a standalone send.
- Without `opt.AddRunAgain()`, or in an in-memory `Send` that no job is running, `RunAgainIn` throws
  `InvalidOperationException` rather than letting the job complete as if nothing had been asked.

## Named Queues

```csharp
await publisher.Enqueue(new GenerateReport { ReportId = 1 }, queue: "critical");
```

Queues are processed in alphabetical order. A worker subscribes to specific queues:

```csharp
options.Queues = new[] { "a-critical", "b-default", "c-low" };
```

## Continuations

See [Batches and continuations](/docs/features/batches-and-continuations) for the common shapes (N jobs then one, stages in order) and what happens when a job fails, is deleted or cancelled.

```csharp
var parentId = await publisher.Enqueue(new ProcessPayment { OrderId = 1 });
await publisher.Enqueue(new SendReceipt { OrderId = 1 }, parentId); // Runs after parent completes
```

A continuation can also wait for a time. It runs once its parent has completed **and** its time has come: if the parent completes first, the job waits in `Scheduled` until then.

```csharp
await publisher.Schedule(new SendSurvey { OrderId = 1 }, DateTime.UtcNow.AddDays(1), parentId);
```

## Batches

Batches use `IBatchPublisher` — a separate service from `IPublisher`. [Batches and continuations](/docs/features/batches-and-continuations) has the full picture; in short, inject it directly:

```csharp
public class MyService(IBatchPublisher batchPublisher) { }
```

```csharp
var jobs = orders.Select(o => new ProcessOrder { OrderId = o.Id }).ToList();
var batchId = await batchPublisher.StartNew(jobs);

// Continuation after batch completes
var followUps = new List<SendSummary> { new() };
await batchPublisher.ContinueBatchWith(followUps, batchId);
```

Batch continuation options control when continuations activate:

```csharp
// Default: continuation only fires when ALL jobs succeed
await batchPublisher.StartNew(jobs, options: ContinuationOptions.OnlyOnSucceeded);

// Fire when all jobs finish, regardless of success/failure
await batchPublisher.StartNew(jobs, options: ContinuationOptions.OnAnyFinishedState);
```

With `OnlyOnSucceeded` (default): if any job in the batch fails, the batch itself transitions to `Failed` and continuations stay in `Awaiting` state indefinitely. You can requeue the failed jobs from the dashboard — if they succeed on retry and the batch completes, continuations will activate normally.

With `OnAnyFinishedState`: continuations fire as soon as all jobs reach a terminal state (Completed or Failed), regardless of outcome. Use this when the continuation needs to run even if some jobs failed (e.g., sending a summary report).

Give a batch a `name` so you can tell it apart in the dashboard's batch list. It's optional; a batch without one shows `—`.

### Batches on a named queue

Pass `queue` to put the batch and every job in it on that queue, for example to keep a large fan-out from delaying jobs on `default`:

```csharp
var batchId = await batchPublisher.StartNew(jobs, name: "Departure seat sync", queue: "bulk");

// A continuation does not inherit the parent's queue. Without `queue` it uses DefaultQueue.
await batchPublisher.ContinueBatchWith(followUps, batchId, queue: "bulk");
```

Leaving `queue` out uses `DefaultQueue`, the same as `Enqueue`. A worker must subscribe to the queue (see [Named Queues](#named-queues)), or the batch's jobs wait in `Enqueued`.

## Recurring Jobs

Register a cron-based recurring job:

```csharp
await recurringPublisher.AddOrUpdateRecurringJob(
    new CleanupSessions(), name: "session-cleanup", cron: "0 * * * *");
```

This only registers the definition. The `RecurringJobScheduler` task creates jobs when the cron time arrives. See [Recurring Jobs](/docs/features/recurring-jobs) for full details.

## Cancellation

Stop a running job gracefully, either by cancelling it or by deleting it:

```csharp
// Stop the handler and keep the job: it ends Failed with the reason "cancelled", is not retried and does not expire.
await jobCommandService.CancelJob(jobId);

// Stop the handler and remove the job: it ends Deleted.
await jobCommandService.DeleteJob(jobId);
```

Neither changes the job's state at once: `CancelJob` sets `CancellationMode = GracefulFail` and `DeleteJob` sets `CancellationMode = Graceful` on a processing job. The worker detects it and cancels the handler's `CancellationToken`. A cancelled job is never run again, even if its attempt fails or would be retried before the worker notices; a handler that ignores the token and finishes ends `Completed`. `CancelJob` does nothing to a job that is not processing. See [Job Cancellation](/docs/features/cancellation) for the full flow.

## Concurrency control (Mutex + Semaphore)

Cap the number of concurrent jobs per key. Requires `opt.AddConcurrency()` inside `AddWarpServer`. Use `[Mutex]` (`WithMutex`) for at-most-one, `[Semaphore]` (`WithSemaphore`) for at-most-N:

```csharp
// At most one CallPaymentApi for this customer at a time
await publisher.Enqueue(new ProcessPayment { CustomerId = 123 },
    new JobParameters().WithMutex("payment:123"));

// At most 5 concurrent calls to the payment API across all jobs
await publisher.Enqueue(new CallPaymentApi(),
    new JobParameters().WithSemaphore("payment-api", limit: 5));
```

Or use attributes on the job class for static keys:

```csharp
[Mutex("payment-processing")]
public class ProcessPayment : IJob { ... }

[Semaphore("payment-api", limit: 5)]
public class CallPaymentApi : IJob { ... }
```

See [Concurrency control](/docs/features/mutex) for details.
