---
sidebar_position: 9
---

# Circuit Breaker

Stops hammering a failing downstream when a handler's failure rate crosses a threshold. Jobs that would have run through an open circuit are rescheduled past the recovery window instead of executing.

## Setup

Circuit Breaker is an opt-in addon. Register it inside the `AddWarpServer` lambda:

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.AddCircuitBreaker(o =>
    {
        o.Threshold = 5;                          // open after 5 consecutive failures
        o.Duration = TimeSpan.FromMinutes(1);     // stay open for 1 minute
        o.ResetJitter = TimeSpan.FromSeconds(10); // ±10s reschedule jitter
    });
});
```

The `CircuitBreakerState` entity is part of Warp's base schema — `AddWarp` registers it unconditionally — so no separate migration is required when you turn the addon on. If your DbContext was set up against an earlier Warp version that didn't include this entity, run `dotnet ef migrations add UpgradeWarp` to add it.

## Usage

By default, each request type gets its own circuit keyed on `typeof(TRequest).Name`. Override the key to share a circuit across multiple handlers:

```csharp
[CircuitBreaker(Group = "payments-gateway")]
public class ChargeCard : IJob { }

[CircuitBreaker(Group = "payments-gateway")]
public class RefundCard : IJob { }
```

Per-job overrides on the attribute take precedence over the global options:

```csharp
[CircuitBreaker(Group = "flaky-api", Threshold = 10, DurationSeconds = 300)]
public class CallFlakyApi : IJob { }
```

## States

The circuit is a three-state machine:

- **Closed** — normal operation. Handler runs. On success, `FailureCount` is reset to 0. On failure, `FailureCount` is incremented; when it reaches `Threshold`, the circuit transitions to Open for `Duration`, counted from that failure (not from when the handler started).
- **Open** — `OpenUntil > now`. Jobs are rescheduled for `OpenUntil + rand(ResetJitter)` without executing the handler. A JobLog entry `"Rescheduled due to circuit breaker '<key>' (open)"` is written.
- **HalfOpen** — `OpenUntil` has lapsed. Exactly one worker wins a probe slot via an atomic CAS and executes the handler. Other workers observe `HalfOpen` and reschedule (`"... (probe-in-progress)"`). If the probe succeeds, the circuit transitions back to Closed and `FailureCount` is reset. If the probe fails, the circuit transitions back to Open with a fresh `OpenUntil`, also when [Retry](#interaction-with-retry) will run that job again.

Without the HalfOpen gate, every worker polling when `OpenUntil` lapses would fire a concurrent probe — a thundering herd against the recovering downstream. The CAS guarantees that one probe at a time holds the slot.

### When the probe gives no answer

A probe can end without saying anything about the downstream, and the circuit does not stay half-open when it does:

- **Cancelled, or ended by another policy** (the job was deleted, timed out in `Delete` mode, skipped or requeued by a full mutex, throttled by a rate limit): the slot is given back, nothing is counted, and the next job probes.
- **Asked to run again** (`IJobContext.RunAgainIn`), below its run-again limit or at it (`Failed`, `run-again-limit`): the slot is given back and nothing is counted. This needs `AddCircuitBreaker()` registered before `AddRunAgain()`; in the other order the breaker reads such a run as a successful one and closes the circuit.
- **Never came back** (the server was killed mid-probe): the probe holds its slot for `Duration`, at least 1 minute. After that the next job takes it over. While the circuit is half-open, the row's `OpenUntil` is that deadline.

A probe that runs longer than that is joined by one more probe each time the deadline passes, so set `Duration` (or `DurationSeconds`) above the handler's normal run time if a second concurrent call matters.

If you replace `ICircuitBreakerStore` with your own, implement the `TryBeginProbeAsync` overload with `probeUntil` and `ReleaseProbeAsync` as well. Both have default implementations, so an existing store still compiles, but without them a lost probe keeps the circuit half-open.

## Behavior During Open Circuit

When the circuit is open, a job goes through the pipeline like normal but the handler never runs. The pipeline behavior sets `IJobContext.Outcome = JobOutcome { State = Enqueued, ScheduleTime = OpenUntil + jitter }` and the worker reschedules the job. `FailureCount` is not incremented (the job never tried to run).

Jitter is applied to `ScheduleTime` so rescheduled jobs don't all hit the downstream at the exact moment the circuit expires. Two jobs rescheduled at the same instant against the same circuit still coordinate: only one probe wins the HalfOpen CAS, the other reschedules again with fresh jitter.

## Interaction with Retry

Circuit Breaker short-circuits before Retry. If the circuit is open when a job would have retried, the job is rescheduled — but Retry's `RetriedTimes` counter is NOT incremented (the handler didn't run, so there was nothing to retry). The retry budget is preserved for when the circuit closes and the downstream is reachable again.

**Retry exhaustion counts as a breaker failure.** Intermediate retry attempts carry a reschedule outcome and are deliberately not counted — the attempt is not settled, the job will run again. The terminal attempt carries a `Failed` outcome (`retry-exhausted`), and the breaker records it: it is the raw dependency failure, reported by the retry budget that spent itself on it. This is what lets the circuit open during an outage where every job exhausts its retries. A job failed early by the retry decision (`RetryDecision.Fail`, `non-retryable`) counts the same way, once. More generally, the breaker counts any attempt whose outcome is `Failed` (including a handler that stamps a `Failed` outcome itself and then throws) and skips reschedule/delete outcomes, in every registration order. The exception is a job that reached its run-again limit (`run-again-limit`): it is no failure of the dependency and is not counted, with `AddCircuitBreaker()` registered before `AddRunAgain()`.

**The half-open probe is the exception.** It is asked one question, whether the downstream is back, so its exception reopens the circuit even when Retry still has budget and reschedules the job.

**A cancelled attempt is not a breaker failure.** When a running job is [cancelled or deleted](/docs/features/cancellation), whatever its handler throws on the way out is not recorded against the circuit: an operator stopping a job says nothing about the downstream.

## Interaction with concurrency control

Circuit Breaker runs inside the handler pipeline after the concurrency behavior (Mutex / Semaphore). A full slot short-circuits the job to `Deleted` (Skip mode) or `Enqueued` (Wait mode) before the circuit is consulted — concurrency-rejected jobs don't count toward the failure threshold.

## Configuration Options

| Option | Type | Default | Description |
|---|---|---|---|
| `Threshold` | `int` | `3` | Consecutive failures before the circuit opens |
| `Duration` | `TimeSpan` | `1m` | How long the circuit stays open before the probe window |
| `ResetJitter` | `TimeSpan` | `10s` | Jitter added to each rescheduled `ScheduleTime` |

Per-handler overrides on `[CircuitBreaker]` use `Group`, `Threshold`, `DurationSeconds`, and `ResetJitterSeconds`.

### Contract or handler

`[CircuitBreaker]` can sit on the job/message type, on a job/message handler class, or on both — the
handler wins, and the resolved threshold is read at the job's first execution:

```
[CircuitBreaker(...)]        // on the handler class, highest priority
  → [CircuitBreaker(...)]    // on the job/message type
    → opt.AddCircuitBreaker( // global options, lowest priority
        o => o.Threshold = ...)
```

Unlike the other families there is **no enqueue rung** — there is no `WithCircuitBreaker`, deliberately: a
circuit describes a shared dependency group, and letting one caller set the threshold for a group would put
two jobs in one group disagreeing about when it opens. Unlike the other policies
the breaker is **never stamped onto the job row**: its threshold and duration describe a shared dependency
group whose live state is a `CircuitBreakerState` row, and two jobs in one group must not disagree about
when the circuit opens. See [Where do I declare the policy?](./mutex.md#where-do-i-declare-the-policy-contract-vs-handler).

When no `Group` is declared, a job's circuit is keyed on the **job type** and a routed message child's circuit on its **handler type** — a message fans out to several handlers, each its own dependency, so one flaky handler must not open the circuit for its siblings. Declare the same `Group` on the handlers that genuinely share a dependency to make them trip together.

## Dashboard

Rescheduled jobs appear in the `Enqueued` tab with future `ScheduleTime`. The job's log shows `"Rescheduled due to circuit breaker '<key>' (open|probe-in-progress|probe-lost)"` — the reason disambiguates why a specific job was rescheduled.

## When To Use

- **Calls to third-party APIs** that can go down without warning (payment gateways, email providers, webhooks).
- **Downstream microservices** with a deploy window — circuit opens on failure, probes during deploy, closes when healthy.
- **Database or cache backends** that can be saturated — prevents a retry storm from piling on during recovery.

For idempotent work against reliable infrastructure, Retry alone is usually enough.
