# Exception-aware retry decision

- **Date:** 2026-11-30
- **Status:** draft for review
- **Scope classification:** additive feature in the Retry addon. With no decision configured, behaviour is byte-for-byte what it is today.
- **Security impact:** none. The decision callback is host code running in the worker process; Warp logs only the callback's own exception and the request type name when the callback throws (§1.2).
- **Schema impact:** none. No column, no migration. One new `OutcomeReason` member, which adds one bounded statistic key (`stats:failed-non-retryable`).
- **Write path impact:** none on the worker hot path (§0.2). The decision runs inside `RetryPipelineBehavior`'s existing `catch`, only for a failed attempt that still has budget. Worker finalization in both modes already turns any `OutcomeReason` into its stat key, so neither `FinalizeJobState` nor `CompletionBatch` changes (§8.33 lockstep holds trivially).
- **Delivery:** on `feat/retry-decision`. Release note under `## 8.4.0 *unreleased*`.

## Problem

`RetryPipelineBehavior` retries every exception the same way: the only knobs are `MaxRetries` and `Delays`. A validation error or a `400 Bad Request` will fail identically on every attempt, so it burns the whole budget and delays the real failure by the sum of the delays. A `429` with `Retry-After: 120` gets retried on the generic schedule instead of after the two minutes the server asked for. The workaround documented in `llms-full.txt` (a behaviour that sets a `Failed` outcome and rethrows) does not work when it sits inside Retry and budget remains: Retry overwrites the outcome with its reschedule, on purpose.

## API

```csharp
opt.AddRetry(r =>
{
    r.MaxRetries = 5;
    r.Decide = ctx => ctx.Exception switch
    {
        ValidationException => RetryDecision.Fail,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => RetryDecision.RetryAfter(TimeSpan.FromMinutes(2)),
        HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError } => RetryDecision.Fail,
        _ => RetryDecision.Retry,
    };
});
```

- `RetryOptions.Decide`: `Func<RetryDecisionContext, RetryDecision>?`, default `null` (= always `Retry`).
- `RetryDecision` (sealed class, `Warp.Core.Retry`): `Retry`, `Fail` (static instances), `RetryAfter(TimeSpan delay)`, and `Kind` (`RetryDecisionKind`: `Retry = 1`, `RetryAfter = 2`, `Fail = 3`, §8.11) + `Delay`.
- `RetryDecisionContext` (sealed class): `Exception`, `Attempt` (1-based number of the attempt that just failed), `MaxRetries` (the resolved budget), `RequestType`, `HandlerType` (`Type?`; the routed handler for a message child), `JobId`.

## Decisions

| # | Decision | Choice |
|---|---|---|
| 1 | Where it lives | One process-wide `Func` on `RetryOptions`, set through the existing `AddRetry(o => …)`. Runs in the pipeline behaviour's `catch`; no worker change (§0.2). Per-type rules are written in the callback against `RequestType` / `HandlerType`. |
| 2 | Per-handler override | **Not in this change.** Policy attributes are resolved and stamped as data (§8.8); an attribute cannot carry a lambda, and an exception-type list on `[Retry]` would need its own resolution rung outside the stamp-once model. An interface on the handler is unreachable: the behaviour has the handler *type*, not the instance, and resolving it would mean injecting `IServiceProvider` (§0.5). An interface on the contract alone would break the "contract, handler or both" symmetry every other policy has. The global callback covers the use cases; revisit if users ask for co-location. |
| 3 | When the callback runs | Only when the failed attempt **still has budget** (`RetriedTimes < MaxRetries`). With no budget left there is nothing to decide: the existing exhausted (`RetryExhausted`, when `MaxRetries > 0`) and zero-budget (reasonless) paths are unchanged. The decision can spend budget or decline to, never grant more. Not run for a cancelled attempt (rethrown before bookkeeping, as today) or for bypassed shapes (in-memory sends, saga proxies). |
| 4 | `Retry` | Today's path exactly: normal schedule, jitter, `RetriedTimes + 1`, `Reason = Retry`, plain `=` assignment. |
| 5 | `RetryAfter(delay)` | Spends one retry (`RetriedTimes + 1`) and reschedules at `now + delay` **exactly** (no jitter: the caller usually took it from a `Retry-After` header). Negative delay is rejected by the factory (`ArgumentOutOfRangeException`); an overflowing target time is capped at `DateTime.MaxValue`. Same outcome shape as `Retry` (`Reason = Retry`, `RescheduledState`, `ClearHandlerType = request is not IMessage`, §8.14). |
| 6 | `Fail` | Terminal now. `RetriedTimes` is **not** incremented (no retry was spent). Outcome `State = Failed`, `Reason = OutcomeReason.NonRetryable` (new member `10`, token `non-retryable`), assigned with `??=` like the exhausted branch: the failure is terminal, so a handler that set its own outcome and threw keeps it. |
| 7 | Reason for `Fail` | A new reason, not `RetryExhausted`: exhausted means "budget granted and spent" (§8.33), and a declined retry with budget left is the opposite. Not reasonless either: the decision is known and countable, and an operator wants to see "N jobs failed as non-retryable" apart from the unattributed remainder. One new bounded key; `OutcomeReasonTokens`, the Counters page colour and the token tests are updated. |
| 8 | Circuit breaker | Unchanged semantics: the breaker counts `Failed` outcomes, so a `Fail` decision counts as one breaker failure, exactly as the same job would after exhausting its retries (one failure per terminally failed job, just sooner). A breaker-held reschedule never reaches Retry, so it never reaches the callback. |
| 9 | Throwing callback | Caught, logged at **Warning** (callback exception + request type name), treated as `Retry`. Finalization is never affected: the original handler exception is what is rethrown. A `null` return is also `Retry`. |
| 10 | Timeout | `AddRetry` before `AddTimeout` (§2.12) is unchanged. Timeout's `Fail` mode throws `TimeoutException`, which reaches the callback like any other exception and is retried by default; the callback may return `Fail` for it. Delete mode never reaches Retry (unchanged). |
| 11 | Sync vs async | Synchronous `Func`. It runs in a `catch` on the job's thread; classification by exception type/status needs no I/O, and a sync signature keeps a slow lookup out of finalization. |
| 12 | Constructor | `RetryPipelineBehavior` gains a constructor with an `ILogger<…>`; the existing public constructor stays (no logger → `NullLogger`). The DI shims take the logger. |

## Tests

- **NoDb unit** (`RetryDecisionTests`): each decision kind's outcome shape and `RetriedTimes`; context fields; callback not run when exhausted / zero budget / cancelled / bypassed; throwing callback → retry + Warning logged; null return → retry; `RetryAfter` exact delay with jitter configured; `RetryAfter` negative rejected; Fail keeps a handler-set outcome; `ClearHandlerType` false for a message on `RetryAfter`; Timeout's `TimeoutException` retried by default and failable; token test for `NonRetryable`.
- **Both providers** (`[GenerateDatabaseTests]`): a real worker run per decision kind asserting row state, `RetriedTimes`, `ScheduleTime`, and the `stats:failed-non-retryable` / `stats:requeued-retry` keys (no `retry-exhausted`).
- **Dispatcher mode**: unchanged finalization, so covered by the existing lockstep guards; one dispatcher-mode integration test for the `Fail` decision pins that both paths write the new key.
