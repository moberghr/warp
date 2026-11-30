# Durable workflows

- **Date:** 2026-11-30
- **Status:** draft, for decision (open questions at the end)
- **Scope classification:** new opt-in feature (`opt.AddWorkflows()`, `Warp.Core.Workflows`), plus one small Core prerequisite (typed job results, phase 1). No production code in this change.
- **Security impact:** medium. Step results, workflow inputs and event payloads are host data stored in new columns. They follow `Job.Message` rules: never logged at Information or above, and never carried in notifier events or meter tags (§1.2, §8.25). Correlation keys are shown on the dashboard, so they follow the `[Correlate]` PII rule (§8.17).
- **Schema impact:** one new `JobKind` value, and three new tables (`WorkflowStep`, `WorkflowWait`, `WorkflowEvent`) plus `JobResult` in phase 1. As addon entities they are always in the schema (§2.11).
- **Write path impact:** none on the worker fetch/execute path (§0.2). A workflow run executes as an ordinary `Kind=Job` handler (a Warp-provided proxy, like the saga proxy). Resume orchestration lives in one new `IServerTask` and in the existing Orchestrator's continuation activation, which needs no change.
- **Trigger:** TickerQ 5.x sells "job scheduling and workflows" as a declarative chain/DAG of jobs with a visual builder. We proposed code-first durable workflows on 2026-11-29. This spec decides the shape.

## 1. What Warp has today

| Building block | Where | What it gives a workflow |
|---|---|---|
| Continuations | `IPublisher.Enqueue(job, parentJobId)`, `ParentJobId`, `ContinuationOptions { OnlyOnSucceeded, OnAnyFinishedState }`, activated by `Orchestrator` (Awaiting → Enqueued) | Sequential A → B with one parent per child. Runs on parent success, or on any finish. No "only on failure", no condition on data. |
| Batches | `IBatchPublisher.StartNew` / `ContinueBatchWith`, `Kind=Batch`, finalized by `Orchestrator` (§6.11) | Parallel fan-out and fan-in: a continuation on a batch runs after every child settles. |
| Messages | `Kind=Message`, `MessageRouter` | Fan-out to N handlers, with fan-in by the Orchestrator. |
| Sagas (§8.17) | `SagaState` + `SagaJobLink`, `ISagaHandler<TSaga,TMessage>`, `[Correlate]`, `ITimeoutMessage` | Long-running state per correlation key, driven by events, with timeouts by scheduled message. The state machine is written by hand across handlers. Compensation is user code. |
| Scheduled state (§2.8) | `State.Scheduled`, `ScheduledJobActivation` (10 s cadence), `JobOutcome.ScheduleTime` / `RescheduledState` | Durable delay of a job, holding no thread. A handler can reschedule itself through `JobOutcome`. |
| Recurring jobs (§8.9) | `RecurringJobScheduler`, cron | A recurring start of any `IJob`. |
| Addons | Retry, Timeout, CircuitBreaker, Concurrency, RateLimit (pipeline behaviours, `PolicyResolver`) | Per-job policies. A step that is its own job gets them all. |
| Trace (§8.28) and topology | `TraceQueryService`, `TopologyQueryService`, `traceLayout.ts` / `topologyLayout.ts` (dagre + React Flow) | Per-trace waterfall and graph from `ParentJobId` / `SpawnedByJobId` / `TraceId`. System-wide graph over a window. |

The gap: **jobs return nothing** (`IJob : IRequest<Unit>`), so no step can hand data to the next except through the host's own tables. Branching on data and waiting for an external event with a timeout need a saga.

### Capability gaps

| Capability | Today | Status | How you do it today |
|---|---|---|---|
| Sequential steps | Continuations | **Covered** | `Enqueue(job, parentId)` chains. Every link is published up front or by the previous handler. |
| Parallel fan-out / fan-in | Batch + `ContinueBatchWith`, message fan-out | **Covered** | Batch, then a continuation on the batch. |
| Conditional branches | `ContinuationOptions` (success / any) | **Partial** | Outcome only (no `OnlyOnFailed`), and no condition on data. A handler can decide at runtime what to publish next. |
| Passing results between steps | none | **Missing** | Users write to their own tables, or put ids in the next job's payload when they publish it. |
| Durable sleep | `Schedule(job, time)`, `JobOutcome` reschedule | **Partial** | Only at job boundaries. You cannot sleep "in the middle" without splitting the code into jobs. |
| Wait for an external event, with timeout | Saga + `ITimeoutMessage` | **Partial** | Possible with a saga and a hand-written state machine. No wait primitive. |
| Compensation | none built in | **Missing** (user code) | Continuation with `OnAnyFinishedState` that checks the parent's state, or saga logic. |
| Recurring workflows | Recurring jobs | **Partial** | A recurring job can start a chain. There is no overlap policy per chain and no chain identity. |
| Per-run visual graph | Trace page | **Partial** | The trace page draws the jobs of one trace as a graph and waterfall. It knows nothing of steps, waits or data flow, and a chain has no run identity of its own. |

## 2. Two shapes

**(A) Code-first durable workflows.** `IWorkflow<TInput, TOutput>.RunAsync(input, ctx)` is ordinary async C#. `ctx.Step(name, fn)` runs `fn` once and saves its result. `ctx.Sleep(name, span)` suspends with no thread held. `ctx.WaitForEvent<T>(name, key, timeout)` suspends until a matching event is published. Each resume replays the method from the top, and finished steps return their saved results.

**(B) Declarative chain/DAG builder.** A fluent builder (`Start<A>().Then<B>().ThenAll(...).OnFailure<C>()`) that materializes a tree of continuation and batch rows at publish, plus typed result passing between steps.

| | (A) Code-first | (B) Declarative chain |
|---|---|---|
| Effort | High: replay engine, step store, event router, analyzer, versioning, dashboard. About 15 engineer-weeks (section 5). | Medium: builder, result passing, `OnlyOnFailed`, chain run identity, dashboard graph. About 6–7 weeks. Mostly sugar over what exists. |
| Determinism risk | **Real.** Code outside a step must be deterministic across replays. Needs an analyzer (WARP004–007) and a runtime check on replay. | None. The graph is data, frozen at publish. |
| Versioning | Hard. In-flight runs replay against new code. Needs version pinning, a patch marker API, and old versions kept until drained. | Easy. A chain in flight is rows, and new code affects only new chains, except where job contracts change (same as today). |
| What users get | Loops, branches on data, try/catch compensation, sleep and wait-for-event anywhere, local variables across days. One readable method. | A static graph that is easy to draw and edit. No loops, no wait-for-event, branches on outcome only. Durable sleep only between steps. |
| Graph | Drawn from the run's **history** (executed path), not before it runs. | Drawn before and during the run. A visual builder is possible. |
| Overlap with sagas | High for orchestration: "start, call 3 services, wait for payment or time out after 2 days, compensate" is a workflow, not a saga. Sagas stay for reactive, many-message state keyed by correlation with no single author. | Low. B does not wait for events. |
| Against TickerQ | **Differentiates.** TickerQ 5.x has no durable sleep inside a chain, no wait-for-event, no compensation primitive, and partial versioning. | **Me-too.** Same model as TickerQ, which already ships a visual builder, recurring chains and retry-from-step. We would be second, and behind on the UI. |

**Recommendation: build A, phased, and take only B's prerequisite (typed results) as phase 1.**

- Phase 1 ships typed job results and `ContinuationOptions.OnlyOnFailed`. That closes the "results between steps" gap for continuation users, and A's `ctx.Call` needs it.
- We do **not** build B's fluent builder or a visual builder. In A, the graph is the code's executed history, drawn on the run page.
- Sagas stay as they are. The docs get a "workflow or saga?" section.

## 3. Design of (A)

### 3.1 Public API sketch

```csharp
opt.AddWorkflows(w => w.MaxStepResultBytes = 64 * 1024);   // opt-in, like AddSagas
services.AddWorkflow<OrderFulfilment>();                  // registers the class and its version

[Workflow("order-fulfilment", Version = 2)]
public sealed class OrderFulfilment(IPaymentsClient payments) : IWorkflow<OrderInput, OrderResult>
{
    public async Task<OrderResult> RunAsync(OrderInput input, IWorkflowContext ctx)
    {
        var reservation = await ctx.Step("reserve-stock", ct => _stock.ReserveAsync(input.OrderId, ct));
        try
        {
            // A child job with its own queue and policies (retry, timeout, circuit breaker, rate limit).
            var charge = await ctx.Call("charge", new ChargeCard(input.OrderId, input.Amount));   // IJob<ChargeResult>
            var paid = await ctx.WaitForEvent<PaymentSettled>("settled", key: charge.PaymentId, timeout: TimeSpan.FromDays(2));
            if (paid is null)
            {
                throw new PaymentTimedOutException();
            }

            await ctx.Sleep("cooling-off", TimeSpan.FromHours(24));
            var labels = await ctx.CallAll("labels", input.Parcels.Select(p => new PrintLabel(p)));  // fan-out / fan-in
            return new OrderResult(labels.Count);
        }
        catch (Exception) when (!ctx.IsCancellationRequested)
        {
            await ctx.Step("release-stock", ct => _stock.ReleaseAsync(reservation.Id, ct));       // compensation is code
            throw;
        }
    }
}

// Starting, signalling, cancelling: staged on the caller's context (outbox), like IPublisher.
Guid runId = await workflows.Start<OrderFulfilment>(input, new WorkflowStartOptions { RunKey = $"order:{id}" });
await workflows.PublishEvent(new PaymentSettled(paymentId), key: paymentId);
await workflows.SaveChangesAsync();
```

| Member | Semantics |
|---|---|
| `Step<T>(name, Func<CancellationToken, Task<T>>, StepOptions?)` | Runs inline in the run's process. Result saved on success. **At-least-once** for external effects. **Exactly-once** when the step only writes `TContext` (decision 4). `Step(name, fn)` without a result saves a marker. |
| `Call<TResult>(name, IJob<TResult>, CallOptions?)` | Stages a child `Kind=Job`. The slice suspends. It resumes when the job is terminal, and the job's result is the step result. A failed job surfaces as `WorkflowStepFailedException`. |
| `CallAll<TResult>(name, IEnumerable<IJob<TResult>>)` | Stages a `Kind=Batch` (`OnAnyFinishedState`). Resumes once all children settle. Returns the results in order, or throws an `AggregateException`-style `WorkflowStepFailedException` that lists the failed indexes. |
| `Sleep(name, TimeSpan)` / `SleepUntil(name, DateTime)` | Suspends. Resume precision is the `ScheduledActivationInterval` floor (10 s), the same as `Schedule`. |
| `WaitForEvent<T>(name, string key, TimeSpan? timeout)` | Suspends until an event of type `T` with that key is published, or returns `null` at the deadline. Optional `Func<T,bool> filter`, checked in the run: an event that fails the filter is consumed and the wait re-arms. |
| `Now`, `NewGuid()`, `Random` | Deterministic: recorded as marker steps on first execution and replayed after. |
| `IsPatched(changeId)` | Version marker for in-flight code changes (section 3.8). |
| `IsCancellationRequested`, `CancellationToken` | Section 3.9. |

Names must be unique per run and constant across replays. A step name is part of the replay check (section 3.7). Loops use `$"poll-{i}"`. `ctx.Step` called in parallel (`Task.WhenAll`) within one slice is allowed. Each step gets its sequence number from its name, not from completion order.

### 3.2 Execution model: runs and slices

| Concept | Storage | Notes |
|---|---|---|
| **Run** | A `Job` row with `Kind = Workflow` (new, `4`). `Type` = workflow name, `Message` = input JSON, `Metadata` = pinned version and run key, `TraceId` = the run's trace. | Never claimed: workers fetch `Kind=Job` only (§2.2). While active it is `Awaiting`, never `Processing`. Claim and stale recovery cannot touch it: both providers' `LockStaleProcessingJobsAsync` SQL states `Kind = 1 AND CurrentState = Processing` as literals (verified 2026-11-30). Terminal state written by the final slice. A run key gets a unique index, giving idempotent start. |
| **Slice** | A `Kind=Job` row of Warp's own type `WorkflowResume { RunId }` (payload is Warp's own, holds no host data, the webhook executor precedent). | One execution of `RunAsync` from the top until it completes, fails or suspends. Handled by `WorkflowResumeHandler` (an `IPolicyExemptHandler`, like the saga proxy, so the run-level retry addon does not stack on step retries). A slice always **completes** when it suspends. It does not requeue itself, so suspension is not an outcome-stats requeue (§8.33). |
| **Step history** | `WorkflowStep` (decision 2) | Read in one query per slice (`RunId` index) and replayed in memory. |

**Single-runner invariant.** At most one slice per run is pending or running. Every resume path creates the next slice in the same transaction that **consumes** the thing it waited for, with a guarded write that must affect exactly one row:
- the slice's own suspend (it is running, so nothing else can resume it);
- the `WorkflowWait` delete (event or deadline);
- the Orchestrator's continuation activation (`Call` / `CallAll`).

A second resume finds nothing to consume and stages nothing. Defence in depth: the run row's metadata carries `WorkflowActiveSliceId` (addon-prefixed, §8.12), written by whoever stages a slice. The resume handler reads it under `LockJobByIdWaitAsync` (transaction-scoped, §2.16) and replays only if it equals its own `JobId`. A stale or duplicate slice completes as a no-op.

### 3.3 How each suspension resumes (within the architecture rules)

| Suspension | What the slice stages at suspend (one save, on `TContext`) | Who resumes it | Wake |
|---|---|---|---|
| `Sleep` | Next slice in `Scheduled` at the wake time | `ScheduledJobActivation` (unchanged) | It already emits the `JobEnqueued` notification from `OnCommittedAsync` (§2.8, §6.3). |
| `Call` | Child job (`SpawnedByJobId` = slice, no `ParentJobId`), and next slice as an **Awaiting continuation of the child** with `OnAnyFinishedState` | `Orchestrator` continuation activation, **unchanged** | The worker names the child's id in its `JobFinalized` wake (§6.11). The activation already announces the flip (§6.3). |
| `CallAll` | Batch of the children (`OnAnyFinishedState`), and the next slice as `ContinueBatchWith` on the batch | `Orchestrator` batch finalization then continuation, **unchanged** | Same. |
| `WaitForEvent` | `WorkflowWait(RunId, EventType, Key, Deadline, StepSequence)`. In the same transaction it first tries to consume a matching unconsumed `WorkflowEvent` (an event that arrived early). If it finds one, it continues inline with no suspend. | **New `WorkflowEventRouter : IServerTask`** (cluster-locked `warp:workflow-events`, `LocksWithTransaction`, `AddWarpServerCore`). It matches unconsumed events to waits by `(EventType, Key)`, and expires waits past `Deadline`. Each match deletes the wait, marks the event consumed, and stages the next slice (`JobHelper.CreateJob`). | New signal channel `ServerTaskSignal.WorkflowEventPublished = 4`, fired by `PublishEvent` after commit (local and in the push payload). The router's `Notification`s for the slices it stages are buffered and fired from `OnCommittedAsync` (§8.25, §6.3). Interval backstop 5 s. |

Notes:
- **The Orchestrator, `MessageRouter`, `ScheduledJobActivation` and the worker get no new code.** The only new task is the event router, and its queries take the §6.11 lesson: one index per question (`WorkflowWait (EventType, Key)`, `WorkflowWait (Deadline)`, `WorkflowEvent (ConsumedAt, CreatedAt)`), scalar predicates, bounded slices per tick (§6.2.1 shape, `RerunImmediately`).
- Workflow children carry no `ParentJobId` to the run. The run row has no children, so `ReadyParentsQuery` (Message and Batch branches only) never sees it, and the deleted-parent sweep never cascades into it by accident. The run-to-child link is `WorkflowStep.JobId`, and everything shares the run's `TraceId`.
- **Server context (§2.14).** The router task runs on `WarpServerContext` and stages slices there, so no context is mixed. The resume handler and `IWorkflowClient` write on **`TContext`**, as `SagaStore` does: this is user scope. It is what makes DB-local steps exactly-once (decision 4). The worker itself still never resolves `TContext` (§6.17). The handler proxy does, like the saga proxy.
- **Both providers.** No raw SQL in Core. The run-row lock uses the existing `LockJobByIdWaitAsync`. Event consumption is an EF `ExecuteUpdate`/`ExecuteDelete` with a `WHERE ConsumedAt IS NULL` guard, the same on both providers. The provider packages need no new lock SQL unless a measurement shows the router needs `SKIP LOCKED` (open question 6).

### 3.4 Storage, limits, redaction

| Table | Columns (sketch) | Lifetime |
|---|---|---|
| `JobResult` (phase 1) | `JobId` PK/FK cascade, `ResultJson`, `Size` | Deleted with the job (`ExpirationCleanup`). Failed jobs keep theirs (§8.2). |
| `WorkflowStep` | `RunId` FK cascade to the run `Job`, `Sequence`, `Name`, `Kind` (`Step`/`Call`/`CallAll`/`Sleep`/`Wait`/`Marker`, from 1), `Status`, `Attempt`, `ResultJson`, `ErrorType`, `ErrorFingerprint`, `JobId?`, `StartedAt`, `CompletedAt`. Unique `(RunId, Name)`. | Deleted with the run. |
| `WorkflowWait` | `RunId` PK, `EventType`, `Key`, `Deadline?`, `StepSequence` | Deleted on consume or timeout. |
| `WorkflowEvent` | `Id`, `EventType`, `Key`, `PayloadJson`, `CreatedAt`, `ConsumedAt?`, `ExpireAt` | Consumed events: deleted by `ExpirationCleanup` after `JobExpirationTimeout`. Unconsumed ones: after `UnmatchedEventRetention` (default 7 d, open question 3). |

- **Size limits.** `MaxStepResultBytes` defaults to 64 KB, with a hard cap of 1 MB. The same limit applies to event payloads and job results. If a result is over the limit, the step fails with `WorkflowResultTooLargeException`, which is non-retryable. The docs say to store ids, not documents. `MaxStepsPerRun` defaults to 10,000, because every slice replays the whole history. Long loops use `ctx.ContinueAsNew(input)`, which completes the run and starts a fresh one with the same run key.
- **Redaction (§1.2).** Inputs, results, event payloads and exception messages from steps are never logged at Information or above, and never put in notifier events, meter tags or `ServerLog`. The step log line says `step 'charge' completed (412 B)`. The dashboard shows payloads like it shows `Job.Message` today (open question 5). Error grouping (§8.29) gets the exception **type and fingerprint**. The message stays in `JobLog` as it does for jobs.
- **Serialization.** System.Text.Json with `WarpJsonOptions`. AOT via an optional `JsonSerializerContext` on `AddWorkflows`. A replayed result that no longer deserializes into `T` is a non-determinism failure (section 3.7).

### 3.5 Policies per step

| Policy | `Call` / `CallAll` (child jobs) | Inline `Step` |
|---|---|---|
| Retry | The child's own `[Retry]` and global retry. Unchanged. | `StepOptions.Retry` (`MaxAttempts`, `Delays`). A failed attempt records `Attempt` and ends the slice with the next slice `Scheduled` at the backoff: a durable retry, no thread held. When attempts run out, `WorkflowStepFailedException` is thrown into `RunAsync`, so the code can catch it and compensate. `RetryOptions.Decide` (#397) is honoured. |
| Timeout | The child's `[Timeout]`. | `StepOptions.Timeout`: a linked `CancellationToken`. It cannot stop code that ignores the token (documented). On expiry the step is treated as a failed attempt. |
| Circuit breaker | The child's breaker group. | `StepOptions.CircuitBreakerGroup`, through `CircuitBreakerStore` on `DeferredWarpContext`. An open group suspends the run until the reset (it does not count as an attempt), like the reschedule today. |
| Concurrency, rate limit | The child's attributes. | Not supported inline. Use `Call`. |
| The run itself | `WorkflowResumeHandler` is policy-exempt (`IPolicyExemptHandler`). A slice that throws for an engine reason (bug, non-determinism) fails the run. It is not retried blindly. | |

**Outcome stats (§8.33).** Slices are real executions and count as `stats:succeeded` like any job. Suspension completes the slice and is **not** a requeue, so no new `OutcomeReason` is needed. Runs get their own append-only family, `wfstat:{name}:{started|completed|failed|cancelled}`, written as `Counter` rows by the resume handler and the client. These rows are off the worker path (§6.2). Failure-reason counters per step are phase 5 at the earliest. Lockstep note: nothing here touches `FinalizeJobState` or `CompletionBatch`, so `WorkerPathLockstepTests` is unaffected.

**Notifications (§8.25).** New `WarpEventType.WorkflowFailed` (and `WorkflowCompleted`, off by default). Each carries the run id, workflow name, version and failing step name, and never a payload. They are dispatched after commit: inline after the resume handler's save, and from `OnCommittedAsync` in the router (deadline expiry does not fail a run; it returns `null` to the code).

### 3.6 Non-determinism detection: analyzer

The analyzer lives in `Warp.SourceGenerator` (netstandard2.0, next to WARP001–003). It scans `IWorkflow<,>.RunAsync` and private methods of the same class reachable from it. It does **not** scan lambdas passed to `Step`.

| Id | Severity | Flags | Fix offered |
|---|---|---|---|
| WARP004 | error | `DateTime.Now/UtcNow`, `DateTimeOffset.Now/UtcNow`, `TimeProvider.GetUtcNow`, `Stopwatch`, `Environment.TickCount*` | `ctx.Now` |
| WARP005 | error | `Guid.NewGuid`, `Random`, `RandomNumberGenerator` | `ctx.NewGuid()`, `ctx.Random` |
| WARP006 | warning | I/O outside a step: awaiting a method on `HttpClient`, `DbContext`/`DbSet`, `IPublisher`/`IBatchPublisher`, `Stream`, `File`, a Refit interface, or any injected service whose method returns `Task`, except `IWorkflowContext` | Move it into `ctx.Step` |
| WARP007 | error | `Task.Delay`, `Thread.Sleep`, `Task.Run`, `ConfigureAwait(false)` on `ctx.*`, `Task.WhenAny` over `ctx.*` (completion order is not replayed) | `ctx.Sleep`; `WhenAll` |

The analyzer is best-effort: it cannot see across assemblies or through interfaces. The **runtime check is authoritative**.

### 3.7 Non-determinism detection: runtime

On replay, each `ctx.*` call is matched to the next recorded step by `(Name, Kind)`. A mismatch (a different name, kind or order where it matters, or an extra suspend before recorded history ends) throws `WorkflowNonDeterminismException`. The run then goes to **`Failed` with the step history kept**, and the dashboard shows the expected history beside the actual one. It does not retry. Requeue from the dashboard replays again, so it works once the code is fixed or the old version is redeployed.

### 3.8 Versioning in-flight runs

1. **Pinning.** A run stores `Version` at start. `AddWorkflow<T>` registers `(Name, Version) → class`. A resume picks the class for the run's version, so you keep `OrderFulfilmentV1` in the codebase until the dashboard shows zero in-flight v1 runs.
2. **Patching** for small changes. Code like `if (ctx.IsPatched("skip-fraud-check")) { … } else { … }` records a marker on first execution, so new runs see `true`. A run that replays past that point with history and no marker sees `false`. The pattern is Temporal's `GetVersion`, with our own API.
3. **Missing version.** If no class is registered for a run's version, the resume slice **does not fail the run**. The run stays parked (`Awaiting`, the slice `Completed` with a Warning log) and is listed under "unresolvable version" on the dashboard. A deploy that removes a version too early can then be rolled back without losing runs.
4. A startup check (in `WarpModelValidationService` style, Warning only) lists in-flight versions with no registered class.

### 3.9 Cancellation

`workflows.Cancel(runId)` sets `CancellationMode = Graceful` on the run row and stages a cancel slice. It reuses the existing `DeleteJob` semantics (§8.5) for children: in-flight `Call` jobs are deleted through `JobCommandService.DeleteJob`, which names their parents for the Orchestrator. The cancel slice replays to the current point, and the pending `ctx.*` call throws `OperationCanceledException`. Code in `catch`/`finally` may run compensation steps; `ctx.IsCancellationRequested` is true. A running inline step gets its token cancelled through the slice job's own `CancellationMode`, which the `RunningJobMonitor` already handles. When the code exits, the run becomes `Deleted` (`wfstat:{name}:cancelled`). The generic job commands must not act on a run row directly; see section 3.12.

### 3.10 Recurring workflows

`RecurringJobScheduler` is reused unchanged. `AddOrUpdateRecurringWorkflow<T>(name, cron, input)` registers a recurring Warp job `StartWorkflow { Name, InputJson, Overlap }`. Its handler starts the run with run key `recurring:{name}:{firing}`. `Overlap = Skip` (the default) finds an active run of that recurring definition by run-key prefix and completes as a skip.

### 3.11 Dashboard

| Screen | Content | Reuse |
|---|---|---|
| `/warp/workflows` | Runs by name, version, state and age. Counts per version with in-flight runs (versioning step 1). Unresolvable versions. Hide-on-404 nav, like sagas. | Job list components; `wfstat:` counters for the header tiles. |
| `/warp/workflows/{runId}` | **Timeline:** one bar per step (inline step, call, sleep, wait), attempts as segments, suspensions as gaps. **Graph:** the executed history as nodes (sequential edges, fan-out to `CallAll` children, a `wait` node with the event type). Payloads open on click (open question 5). Buttons: cancel, requeue (failed runs), "skip wait" (consumes the wait with `null`). | `traceLayout.ts` (dagre + `@xyflow/react`), and the trace waterfall bars. **No new npm dependency.** The run page links to the trace page through `TraceId` for adapter calls and child-job detail. |
| Topology | New node kind `workflow` (name), with edges to the job types it calls. Phase 5. | `TopologyQueryService`, from `WorkflowStep.JobId` and the slice's `SpawnedByJobId`. |

The graph shows what ran, not what could run: code cannot be drawn statically. This is a deliberate difference from TickerQ, stated in the docs.

### 3.12 `JobKind.Workflow` audit (verified 2026-11-30)

Every reader of `JobKind` in `src/core` and `src/ui/src` was checked for what a `Kind = 4` row does.

| Reader | What a run row does today | Action |
|---|---|---|
| Claim, `StaleJobRecovery`, `BacklogSampler` | Filter `Kind = Job` as a literal. They never see it. | None. |
| `Orchestrator` (`ReadyParentsQuery`, named-parent check) | Branches are Message and Batch only. Named parents are filtered by kind in memory. A run row has no children. | None. |
| `NotificationDispatch.CapturePending` | Announces only Added `Job`/`Message` rows. A run is created `Awaiting`, so there is nothing to announce. | None. |
| `JobQueryService` / `DashboardStatsService` job lists, `JobGroupQueryService` (messages/batches) | Filter to their own kinds. Runs appear in none of them. | Runs get their own list (`/warp/workflows`, section 3.11). |
| **`JobCommandService.RequeueJob` / `BulkRequeueJobs`** | **No kind guard.** A failed run would flip to `Enqueued`, and no worker claims `Kind = 4`, so it would sit there forever. | Phase 2: a `Kind = Workflow` id is routed to `IWorkflowClient.Retry` (stage a fresh slice that replays). The bulk path partitions runs out first. Test: `RequeueJob_WorkflowRun_StagesSliceNotEnqueued`. |
| **`JobCommandService.DeleteJob` / `BulkDeleteJobs`** | An `Awaiting` row is deleted on the spot. The run would be gone with no cancel slice, so no compensation runs, and its pending slice or wait would be orphaned. | Phase 2: routed to `IWorkflowClient.Cancel` (section 3.9). Test: `DeleteJob_WorkflowRun_RunsCancelSliceThenDeleted`. |
| `JobCommandService.CancelBatch` | Refuses any non-batch. | None. |
| `TopologyQueryService` step 1 | Loads only kinds 1–3, so slices appear as `external → WorkflowResume` root jobs. | Phase 5: load kind 4, collapse slices into the run's `workflow` node (the webhook-executor collapse precedent, topology decision 21). |
| `TopologyGraphBuilder.Identity` | Falls through to a `job` node. | Phase 5: a `workflow` arm. |
| UI `kindLabel` / `kindIcon` (`DetailPage.tsx`, `TracePage.tsx`) | Fall back to "Job". This is wrong but harmless. | Phase 5: a "Workflow" label and icon, and the detail page links to the run page. |

## 4. Risks

| Risk | Mitigation |
|---|---|
| Users write non-deterministic code and runs fail after a deploy | Analyzer (WARP004–007). Runtime check fails the run with history kept, recoverable by requeue. Version pinning; `IsPatched`. |
| Replay cost grows with history | One indexed read per slice. `MaxStepsPerRun`. `ContinueAsNew`. Benchmark scenario "1 run × 1,000 steps" in `Warp.PerfTest`. |
| At-least-once inline steps surprise users | Docs say so up front. DB-local steps are exactly-once on `TContext`. An idempotency key (`ctx.StepId`) is passed to `fn` for external calls. |
| Event router becomes a hot table scan | §6.11-style single-index queries, plan guards (`WorkflowEventRouterPlanTests`), bounded ticks. |
| Row growth: one slice row per resume | Slices are short-lived `Completed` jobs, expired like any job. Long sleeps add one row each, not one per poll. |
| Overlap with sagas confuses users | A "workflow or saga?" docs section. Sagas unchanged. |
| A new `JobKind` breaks a reader that assumes three kinds | Audit done (section 3.12). Two readers would leave runs stuck or skip compensation; both get a fix in phase 2. Guard: `JobKindExhaustivenessTests`. |

## 5. Test plan (§4.x style)

All DB behaviour is in `[GenerateDatabaseTests]` bases (PostgreSQL and SQL Server). Hosts that boot a full server use `SerializeInCollection = "HeavyIntegration"`. `[TimedFact]` stays at 10 s. Handlers are pinned with `BarrierSignal`, with no `Task.Delay` and no sprays (§0.3, §0.4).

| Area | Class | Key tests |
|---|---|---|
| Replay engine (NoDb) | `WorkflowReplayTests` | `RunAsync_CompletedStepInHistory_ReturnsSavedResultWithoutCallingFn`; `RunAsync_StepRenamed_ThrowsNonDeterminism`; `Now_Replayed_ReturnsRecordedValue`; `IsPatched_HistoryWithoutMarker_ReturnsFalse` |
| Step store | `WorkflowStepStoreTestsBase` | `SaveStep_ResultOverLimit_FailsNonRetryable`; `SaveStep_DbLocalStep_CommitsWithUserRowsOrNeither` |
| Single runner | `WorkflowSingleRunnerTestsBase` | `ResumeAsync_StaleSlice_CompletesAsNoOp`; event and deadline racing on one wait: `RunEventRouter_EventAndDeadlineSameTick_StagesOneSlice` (N=2) |
| Sleep | `WorkflowSleepIntegrationTestsBase` | `Sleep_ThenActivation_ResumesAfterScheduleTime` (drive `ScheduledJobActivation` explicitly) |
| Call / CallAll | `WorkflowCallIntegrationTestsBase` | `Call_ChildCompletes_OrchestratorActivatesNextSliceWithResult`; `CallAll_OneChildFails_ThrowsWithIndexes`; both worker modes |
| Event router | `WorkflowEventRouterTestsBase` | `RunEventRouter_EventBeforeWait_WaitConsumesItInline`; `RunEventRouter_DeadlinePassed_ResumesWithNull`; `OnCommittedAsync_StagedSlices_DispatchesJobEnqueued` (§6.3 guard) |
| Plans | `WorkflowEventRouterPlanTests` | Pages read below a threshold with 10,000 unconsumed events and waits (§6.11 method). |
| Policies | `WorkflowStepPolicyTestsBase` | `Step_RetryAttemptsLeft_SchedulesNextSliceAtBackoff`; `Step_BreakerOpen_SuspendsWithoutAttempt`; `ResumeHandler_ResolvesNoPolicy` (exempt) |
| Outcome stats | `WorkflowStatsTestsBase` | `Suspend_DoesNotWriteRequeued`; `wfstat` keys are append-only. |
| Cancellation | `WorkflowCancellationIntegrationTestsBase` | `Cancel_WhileWaiting_RunsCompensationStepThenDeleted`; `Cancel_WhileCallRunning_DeletesChildAndNamesParent` |
| Versioning | `WorkflowVersioningTestsBase` | `Resume_UnregisteredVersion_ParksRunWithoutFailing` |
| Analyzer (NoDb) | `WorkflowDeterminismAnalyzerTests` | One positive and one negative case per diagnostic. A lambda inside `Step` is not flagged. |
| Notifications | `WorkflowNotifierTestsBase` | `RunFails_NotifierCalledAfterCommit_WithoutPayload` |
| Context rule | `PolicyBehaviorContextTests` extension | A plain job with workflows enabled constructs no `TContext`. |
| Phase 1 | `JobResultTestsBase`, `ContinuationOnlyOnFailedTestsBase` | `GetParentResult_ParentCompleted_ReturnsTypedResult`; `OnlyOnFailed_ParentCompleted_ContinuationDeleted` |

## 6. Delivery

| Phase | Content | Estimate | Ships alone? |
|---|---|---|---|
| 1 | `IJob<TResult>` / `IJobHandler<T,TResult>` with generated dispatch, `JobResult` table, `IJobContext.GetParentResult<T>()`, `ContinuationOptions.OnlyOnFailed` (3), dashboard shows result | 2 wk | Yes: closes "results between steps" and "on failure" for continuation users |
| 2 | `Kind=Workflow`, `IWorkflow`, `Step`, `Sleep`, `Now`/`NewGuid`, replay and runtime check, `WorkflowStep`, single-runner, cancellation, `wfstat:`, both providers | 4–5 wk | Yes, as a preview |
| 3 | `Call`/`CallAll` (Orchestrator reuse), `WaitForEvent` and `WorkflowEventRouter` and signal channel 4, step policies, notifications | 3 wk | |
| 4 | Analyzer WARP004–007, version pinning, `IsPatched`, unresolvable-version parking, `ContinueAsNew` | 2 wk | |
| 5 | Dashboard list, run timeline and graph, topology node, recurring workflows, docs ("workflow or saga?"), perf scenario | 3–4 wk | GA |

The total is about **14–16 engineer-weeks**. Phases 2–5 land on `feat/durable-workflows` behind `AddWorkflows()`, with release notes under the then-unreleased version.

## 7. Open questions (need a decision)

1. **Is A approved over B, and is the B builder dropped for good?** The recommendation is yes: phase 1 takes only result passing and `OnlyOnFailed`.
2. **Run storage: a new `JobKind.Workflow` row, or a separate `WorkflowRun` table?** The recommendation is the kind: it reuses expiry cleanup, `TraceId`, the row lock and failed-kept-forever (§8.2). It does **not** reuse the job list (`Kind = Job` only) or the generic requeue/delete, which need the routing in section 3.12. The audit is done (section 3.12).
3. **Unmatched events:** how long are they kept (default 7 d)? Should a publish with no waiter and no future waiter be visible as "dropped" (like §8.32)?
4. **Step results on `TContext`** (exactly-once for DB-local steps, saga precedent), or on the Warp context (simpler, at-least-once for everything)? The recommendation is `TContext`.
5. **Dashboard payloads:** show step results and event payloads like `Job.Message` (current parity), or hide them behind an opt-in `ShowWorkflowPayloads`?
6. **Event router locking:** the cluster lock is enough at our scale. Confirm we do not need `SKIP LOCKED` partitioning in v1.
7. **`WaitForEvent` matching:** the key is an indexed string, and the predicate is only an in-run filter. Is a free-form predicate needed? It cannot be indexed, so the recommendation is no.
8. **Naming and packaging:** inside `Warp.Core` (like sagas), or a separate `Warp.Workflows` package? Phase 1 must be Core either way.
