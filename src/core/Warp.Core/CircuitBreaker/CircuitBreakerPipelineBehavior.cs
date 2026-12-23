using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Policies;

namespace Warp.Core.CircuitBreaker;

internal class CircuitBreakerPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly IJobContext _jobContext;
    private readonly IOptions<CircuitBreakerOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ICircuitBreakerStore _store;
    private readonly ILogger _logger;

    public CircuitBreakerPipelineBehavior(
        IJobContext jobContext,
        IOptions<CircuitBreakerOptions> options,
        TimeProvider timeProvider,
        ICircuitBreakerStore store)
        : this(jobContext, options, timeProvider, store, NullLogger<CircuitBreakerPipelineBehavior<TRequest, TResponse>>.Instance)
    {
    }

    public CircuitBreakerPipelineBehavior(
        IJobContext jobContext,
        IOptions<CircuitBreakerOptions> options,
        TimeProvider timeProvider,
        ICircuitBreakerStore store,
        ILogger<CircuitBreakerPipelineBehavior<TRequest, TResponse>> logger)
    {
        _jobContext = jobContext;
        _options = options;
        _timeProvider = timeProvider;
        _store = store;
        _logger = logger;
    }

    public async Task<TResponse> HandleAsync(TRequest request, RequestHandlerDelegate<TRequest, TResponse> next, CancellationToken cancellationToken)
    {
        // Only job-backed executions participate: an in-memory Send has no row to reschedule when the
        // circuit is open, and saga proxies (IPolicyExemptHandler) own their own reschedule logic.
        if (PolicyResolver.Bypasses(request, _jobContext))
        {
            return await next(request, cancellationToken);
        }

        var attr = GetCircuitBreakerAttribute();
        var groupKey = attr?.Group ?? DefaultGroupKey(request);
        var options = _options.Value;
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var state = await _store.GetAsync(groupKey, cancellationToken);

        // HalfOpen with a live lease: another worker is already probing. Reschedule; do not run the handler.
        // Past the lease the probe is taken to be lost (its process died), and this job may take it over.
        if (state?.State == CircuitState.HalfOpen && state.OpenUntil > now)
        {
            _jobContext.Outcome = BuildReschedule(now, now, attr, options, groupKey, "probe-in-progress");

            return default!;
        }

        // Open, not expired: reschedule until OpenUntil. Gate on OpenUntil rather than
        // State so that rows written before the State column was introduced still behave
        // correctly (State defaults to Closed for those rows).
        if (state?.OpenUntil is { } openUntil && openUntil > now)
        {
            _jobContext.Outcome = BuildReschedule(openUntil, now, attr, options, groupKey, "open");

            return default!;
        }

        // Open but expired, or an abandoned probe: race for the probe slot. Closed rows do not
        // participate — pre-column rows that happen to have OpenUntil in the past are
        // treated as closed (the implicit healing window has passed).
        DateTime? probeUntil = null;
        if (state is { State: CircuitState.HalfOpen } or { State: CircuitState.Open, OpenUntil: not null })
        {
            var lease = attr?.GetDuration(options) ?? options.Duration;
            probeUntil = now + (lease > CircuitBreakerOptions.MinProbeLease ? lease : CircuitBreakerOptions.MinProbeLease);

            var probeWon = await _store.TryBeginProbeAsync(groupKey, now, probeUntil.Value, cancellationToken);
            if (!probeWon)
            {
                _jobContext.Outcome = BuildReschedule(now, now, attr, options, groupKey, "probe-lost");

                return default!;
            }

            // We won — fall through and execute the handler as the recovery probe. From here every exit
            // must settle the slot: reset, reopen or release.
        }

        TResponse response;
        try
        {
            response = await next(request, cancellationToken);
        }
        catch
        {
            // The pipeline stopped short of the handler (an inner behaviour threw before calling it, such as a policy
            // store read once the host's services are disposed, #446): nothing was asked of the dependency, so nothing
            // counts, and a probe held for this attempt is given back.
            if (JobExecutionContext.Current is { HandlerMayHaveRun: false })
            {
                if (probeUntil is { } unansweredProbe)
                {
                    await ReleaseProbeAsync(groupKey, unansweredProbe);
                }

                throw;
            }

            if (probeUntil is { } failedProbe)
            {
                if (IsProbeFailure(cancellationToken))
                {
                    await RecordFailureAsync(groupKey, attr, options, CancellationToken.None);
                }
                else
                {
                    await ReleaseProbeAsync(groupKey, failedProbe);
                }

                throw;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // A cancelled attempt says nothing about the downstream's health, whatever it threw on the way
                // out (#477), so it is not a failure of the circuit. The record below was also given the cancelled
                // token, so it either counted the cancel as a failure or threw in place of the handler's exception.
                throw;
            }

            // An inner behaviour's NON-FAILURE outcome means the attempt is not settled (a retry/rate-limit
            // reschedule — it will run again) or was deliberately discarded (a timeout/concurrency delete) —
            // neither is evidence about the downstream's health, so neither counts.
            //
            // A FAILED outcome is the opposite: it is the raw dependency failure itself, labelled by the
            // behaviour that watched the budget die on it (retry exhaustion stamps Failed/RetryExhausted).
            // With this breaker registered outer of retry — the documented order — that terminal throw is
            // the ONLY failure of a retried job that ever reaches this catch un-rescheduled; treating
            // "an outcome exists" as "don't count" made the breaker blind to every failure of every retried
            // job, and the circuit never opened during exactly the outage it exists for.
            if (_jobContext.Outcome is { } outcome && outcome.State != State.Failed)
            {
                throw;
            }

            await RecordFailureAsync(groupKey, attr, options, cancellationToken);

            throw;
        }

        if (probeUntil is { } returnedProbe)
        {
            await SettleReturnedProbeAsync(groupKey, returnedProbe, attr, options, cancellationToken);

            return response;
        }

        // Only reset on a real handler success. If another behavior (e.g. Mutex) set an Outcome,
        // the handler didn't actually complete — treat as a non-event for the circuit counter.
        // state is a pre-execution snapshot. Two acknowledged skews:
        //   1. Concurrent failure during handler execution: if another worker incremented
        //      FailureCount while next() was running, our snapshot may still read 0 → skip
        //      reset. The next clean success corrects it.
        //   2. Reset after a concurrent failure (this one or the probe's): the concurrent failure is
        //      WIPED by the reset. Tolerated: the handler succeeded, so treating the circuit as healthy
        //      is acceptable; a fresh failure on the next request will count again.
        if (_jobContext.Outcome is null && state?.FailureCount > 0 && !RunAgainRequested())
        {
            await ResetAsync(groupKey, cancellationToken);
        }

        return response;
    }

    // Stricter than the closed-circuit rule: a probe's throw is an answer even when retry will run the job
    // again (its reschedule outcome describes the JOB; the dependency still failed). Only a cancelled attempt
    // and one deliberately discarded say nothing about the dependency. A cancelled attempt is decided by the
    // token, not by the exception's type (#477): whatever the handler threw once it was cancelled is part of
    // the cancellation, so the probe is released for the next job rather than counted.
    private bool IsProbeFailure(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return _jobContext.Outcome is null or { State: State.Failed or State.Enqueued or State.Scheduled };
    }

    // A pending run-again request (rule 8.8): a poll that never finished, neither a failure nor a success of the
    // dependency, whichever order the two behaviours are registered in.
    private bool RunAgainRequested() => _jobContext is JobContext { RunAgainDelay: not null };

    private async Task SettleReturnedProbeAsync(string groupKey, DateTime probeUntil, CircuitBreakerAttribute? attr, CircuitBreakerOptions options, CancellationToken cancellationToken)
    {
        switch (_jobContext.Outcome?.State)
        {
            // Asked to run again with the run-again behaviour outer of this one: the request is still pending here and
            // becomes a reschedule or the limit's Failed after this returns. No answer, as with the opposite order.
            case null when RunAgainRequested():
                await ReleaseProbeAsync(groupKey, probeUntil);

                break;

            case null or State.Completed:
                await ResetAsync(groupKey, CancellationToken.None);

                break;

            // No answer about the dependency, as on the throw path (IsProbeFailure and the catch above): an inner behaviour
            // that ended the attempt Failed before the handler was entered (a recovered job's wait for its key ran out,
            // #585), or an attempt whose token was cancelled (cancelled, or taken over, and its handler ignored the token
            // and returned Failed). A returned success still closes the circuit (the case above).
            case State.Failed when cancellationToken.IsCancellationRequested || JobExecutionContext.Current is { HandlerMayHaveRun: false }:
                await ReleaseProbeAsync(groupKey, probeUntil);

                break;

            // The handler returned and asked to run again past its limit: a poll that never finished, not a failing
            // dependency (rule 8.8). A closed circuit counts nothing for it either.
            case State.Failed when _jobContext.Outcome is { Reason: OutcomeReason.RunAgainLimitReached }:
                await ReleaseProbeAsync(groupKey, probeUntil);

                break;

            case State.Failed:
                await RecordFailureAsync(groupKey, attr, options, CancellationToken.None);

                break;

            // Skipped, throttled, requeued or timed out by an inner behaviour: no answer.
            default:
                await ReleaseProbeAsync(groupKey, probeUntil);

                break;
        }
    }

    // Everything the breaker writes after next() goes through this and ResetAsync below, and neither throws: the
    // handler's own exception or result is what the job records, never the breaker's bookkeeping about it. A write
    // that fails (the database, or a handler that outlived its host, #446) is logged and that one count is lost.
    //
    // Reads the clock itself: the attempt's start is as old as the handler was slow, and an open window counted
    // from there is already over when a handler takes longer than Duration to fail.
    private async Task RecordFailureAsync(string groupKey, CircuitBreakerAttribute? attr, CircuitBreakerOptions options, CancellationToken cancellationToken)
    {
        var threshold = attr?.GetThreshold(options) ?? options.Threshold;
        var duration = attr?.GetDuration(options) ?? options.Duration;
        try
        {
            await _store.RecordFailureAsync(groupKey, threshold, duration, _timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not count a failure for circuit breaker {GroupKey}; the job keeps its own outcome", groupKey);
        }
    }

    private async Task ResetAsync(string groupKey, CancellationToken cancellationToken)
    {
        try
        {
            await _store.ResetAsync(groupKey, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not reset circuit breaker {GroupKey}; the job keeps its own outcome", groupKey);
        }
    }

    // Never throws: it runs while the job's own exception or outcome is on its way out, and replacing that
    // would turn a cancelled job into a failed one. The lease frees the slot if this write is lost.
    private async Task ReleaseProbeAsync(string groupKey, DateTime probeUntil)
    {
        try
        {
            await _store.ReleaseProbeAsync(groupKey, probeUntil, _timeProvider.GetUtcNow().UtcDateTime, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not release the probe of circuit breaker {GroupKey}; it frees itself at {ProbeUntil:O}", groupKey, probeUntil);
        }
    }

    private static JobOutcome BuildReschedule(DateTime baseTime, DateTime now, CircuitBreakerAttribute? attr, CircuitBreakerOptions options, string groupKey, string reason)
    {
        var jitter = attr?.GetResetJitter(options) ?? options.ResetJitter;
        var jitterMs = (int)jitter.TotalMilliseconds;
        var delayMs = jitterMs > 0 ? Random.Shared.Next(0, jitterMs + 1) : 0;
        var scheduleTime = baseTime.AddMilliseconds(delayMs);

        return new JobOutcome
        {
            State = JobOutcome.RescheduledState(scheduleTime, now),
            ScheduleTime = scheduleTime,

            // All three reschedule causes (open, probe-in-progress, probe-lost) collapse to one reason:
            // they are the same operational fact — the breaker held this job back. The finer detail stays
            // in LogMessage, which is not a metric dimension (§8.33 keeps the reason set bounded).
            Reason = OutcomeReason.CircuitBreaker,
            LogMessage = $"Rescheduled due to circuit breaker '{groupKey}' ({reason})",
        };
    }

    // A message fans out to N handlers, each its own dependency boundary: keying the default circuit on
    // the MESSAGE type would let one flaky handler open the circuit for every sibling. A routed child
    // therefore defaults to its handler type; a direct job keeps the request type.
    private string DefaultGroupKey(TRequest request) =>
        request is IMessage && _jobContext.HandlerType is { } handlerType
            ? handlerType.Name
            : typeof(TRequest).Name;

    private CircuitBreakerAttribute? GetCircuitBreakerAttribute() =>
        PolicyResolver.ResolveCircuitBreaker(_jobContext.HandlerType, typeof(TRequest));
}

/// <summary>
/// DI shim: carries the <c>IJob</c> constraint so the container composes the breaker only into job
/// pipelines. Registering the unconstrained base would resolve <see cref="ICircuitBreakerStore"/> (and
/// through it the scoped DbContext) for every in-memory <c>Send</c> — a real per-request cost for
/// Warp.Http hosts — before the runtime guard could early-return. See the retry shims for the pattern.
/// </summary>
internal sealed class CircuitBreakerJobPipelineBehavior<TRequest, TResponse> : CircuitBreakerPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IJob
{
    public CircuitBreakerJobPipelineBehavior(IJobContext jobContext, IOptions<CircuitBreakerOptions> options, TimeProvider timeProvider, ICircuitBreakerStore store, ILoggerFactory loggerFactory)
        : base(jobContext, options, timeProvider, store, loggerFactory.CreateLogger<CircuitBreakerPipelineBehavior<TRequest, TResponse>>())
    {
    }
}

/// <summary>DI shim: the <c>IMessage</c> half of the constraint split — see <see cref="CircuitBreakerJobPipelineBehavior{TRequest, TResponse}"/>.</summary>
internal sealed class CircuitBreakerMessagePipelineBehavior<TRequest, TResponse> : CircuitBreakerPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IMessage
{
    public CircuitBreakerMessagePipelineBehavior(IJobContext jobContext, IOptions<CircuitBreakerOptions> options, TimeProvider timeProvider, ICircuitBreakerStore store, ILoggerFactory loggerFactory)
        : base(jobContext, options, timeProvider, store, loggerFactory.CreateLogger<CircuitBreakerPipelineBehavior<TRequest, TResponse>>())
    {
    }
}
