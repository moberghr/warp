using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Policies;

namespace Warp.Core.Retry;

internal class RetryPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly IJobContext _jobContext;
    private readonly IOptions<RetryOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public RetryPipelineBehavior(IJobContext jobContext, IOptions<RetryOptions> options, TimeProvider timeProvider)
        : this(jobContext, options, timeProvider, NullLogger<RetryPipelineBehavior<TRequest, TResponse>>.Instance)
    {
    }

    public RetryPipelineBehavior(IJobContext jobContext, IOptions<RetryOptions> options, TimeProvider timeProvider, ILogger<RetryPipelineBehavior<TRequest, TResponse>> logger)
    {
        _jobContext = jobContext;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<TResponse> HandleAsync(TRequest request, RequestHandlerDelegate<TRequest, TResponse> next, CancellationToken cancellationToken)
    {
        // Only job-backed executions get retry outcomes: an in-memory Send has no row to reschedule,
        // and saga proxies (IPolicyExemptHandler) own their busy/version-conflict requeue logic.
        if (PolicyResolver.Bypasses(request, _jobContext))
        {
            return await next(request, cancellationToken);
        }

        // Before the handler, not in the catch: the row should carry its budget even when the attempt wins.
        PolicyResolver.StampRetry(_jobContext.GetMetadata<IRetryMetadata>(), _jobContext.HandlerType, typeof(TRequest));

        try
        {
            return await next(request, cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled attempt is not a spent retry. Decided by the token, not by the exception's type
            // (#477): once the job was cancelled, whatever the handler throws is part of the cancellation,
            // and handlers and the libraries under them wrap the OperationCanceledException or report the
            // cancel as an error of their own. This is the job's token, cancelled only for a user's cancel or
            // delete; a timeout cancels a token of its own inside this behaviour (§2.12), so its
            // TimeoutException still arrives below and is retried.
            throw;
        }
        catch (Exception exception)
        {
            // Re-read: GetMetadata COPIES the dictionary and re-points IJobContext.Metadata at the copy, so
            // a proxy held across next() is orphaned and writes to it (RetriedTimes!) vanish.
            var meta = _jobContext.GetMetadata<IRetryMetadata>();
            var maxRetries = meta.MaxRetries ?? _options.Value.MaxRetries;
            var retriedTimes = meta.RetriedTimes;

            if (retriedTimes < maxRetries)
            {
                // Consulted only while budget remains: a decision can spend the budget or decline to, never
                // grant more, so once it is spent there is nothing to decide and the exhausted branch runs.
                var decision = Decide(request, exception, retriedTimes, maxRetries);
                var now = _timeProvider.GetUtcNow().UtcDateTime;

                if (decision.Kind == RetryDecisionKind.Fail)
                {
                    // Terminal, and no retry was spent, so RetriedTimes stays. Not RetryExhausted: exhausted
                    // means a budget was granted and spent (§8.33), and this one was declined with budget left.
                    // ??= for the same reason as the exhausted branch: the failure is terminal either way, so a
                    // handler that set its own outcome and threw keeps it. The circuit breaker counts this
                    // Failed outcome exactly as it would the same job's exhaustion — one failure per job.
                    _jobContext.Outcome ??= new JobOutcome
                    {
                        State = State.Failed,
                        Reason = OutcomeReason.NonRetryable,
                        LogMessage = "Not retried: the retry decision classified the exception as non-retryable",
                    };

                    throw;
                }

                var scheduleTime = decision.Kind == RetryDecisionKind.RetryAfter
                    ? AddCapped(now, decision.Delay ?? TimeSpan.Zero)
                    : ScheduledRetryTime(meta, retriedTimes, now);

                meta.RetriedTimes = retriedTimes + 1;

                // Plain `=`, unlike the exhausted branch below — deliberate, and the asymmetry is the point.
                // Retry still has budget, so the attempt is NOT settled and the reschedule is the authority
                // on what happens next; letting a handler-set outcome survive here would let any handler
                // that stamps an Outcome and then throws silently disable its own retry policy.
                //
                // Routed message children keep HandlerType on requeue (§8.14): it IS the routing decision,
                // and re-discovery would look up IJobHandler<T> for a type that only has IMessageHandler<T>
                // registrations. Direct jobs clear it so the next attempt re-discovers.
                _jobContext.Outcome = new JobOutcome
                {
                    State = JobOutcome.RescheduledState(scheduleTime ?? now, now),
                    ScheduleTime = scheduleTime,
                    ClearHandlerType = request is not IMessage,
                    Reason = OutcomeReason.Retry,
                };
            }
            else if (maxRetries > 0)
            {
                // Exhaustion used to be signalled by ABSENCE: no outcome was set and the worker's fallback
                // marked the job Failed — the same observable event as a job with no retry policy at all,
                // so "burned through every retry" was indistinguishable from "failed once". Setting the
                // state explicitly makes the distinction countable.
                //
                // Gated on maxRetries > 0: this behaviour runs for EVERY job once AddRetry() is called, and
                // RetryOptions.MaxRetries defaults to 0 — so without the gate, a type that simply carries no
                // [Retry] attribute had its first and only failure labelled "retry exhausted". Exhausted
                // means a budget was granted and spent, not that none was ever granted; a zero-budget
                // failure stays reasonless and lands in the unattributed remainder where it belongs.
                //
                // The ??= is load-bearing, not defensive, but NOT for the reason first written here: Timeout's
                // Delete mode does not reach this catch at all. It swallows the OperationCanceledException,
                // sets the Deleted outcome and returns `default!` (TimeoutPipelineBehavior), so nothing
                // unwinds through Retry. Timeout's Fail mode does throw, but sets no outcome.
                //
                // The genuinely reachable case is a handler (or a user-written inner behaviour) that sets
                // IJobContext.Outcome and then throws. The retry budget is spent, so this branch is only
                // labelling a failure that is already terminal — it has no authority to overrule a decision
                // the code closer to the work already made, and overwriting would turn an intentional
                // Deleted into a Failed. Leaving an existing outcome alone reproduces exactly what the old
                // signal-by-absence behaviour did.
                _jobContext.Outcome ??= new JobOutcome
                {
                    State = State.Failed,
                    Reason = OutcomeReason.RetryExhausted,
                };
            }

            throw;
        }
    }

    private static DateTime AddCapped(DateTime now, TimeSpan delay) =>
        delay > DateTime.MaxValue - now ? DateTime.MaxValue : now + delay;

    private RetryDecision Decide(TRequest request, Exception exception, int retriedTimes, int maxRetries)
    {
        var decide = _options.Value.Decide;
        if (decide is null)
        {
            return RetryDecision.Retry;
        }

        try
        {
            return decide(new RetryDecisionContext
            {
                Exception = exception,
                Attempt = retriedTimes + 1,
                MaxRetries = maxRetries,
                RequestType = request.GetType(),
                HandlerType = _jobContext.HandlerType,
                JobId = _jobContext.JobId,
            }) ?? RetryDecision.Retry;
        }
        catch (Exception decideException)
        {
            // We are inside the handler failure's catch: a throw here would replace the handler's exception and
            // skip the retry bookkeeping. Fall back to the default and keep the original failure authoritative.
            _logger.LogWarning(decideException, "Retry decision callback threw for {RequestType}; retrying on the normal schedule", typeof(TRequest).Name);

            return RetryDecision.Retry;
        }
    }

    private DateTime? ScheduledRetryTime(IRetryMetadata meta, int retriedTimes, DateTime now)
    {
        var delays = meta.RetryDelays ?? _options.Value.Delays;
        if (delays.Length == 0)
        {
            return null;
        }

        var idx = Math.Min(retriedTimes, delays.Length - 1);
        var baseDelaySeconds = (double)delays[idx];
        var jitterFactor = Math.Clamp(_options.Value.JitterFactor, 0.0, 1.0);

        if (jitterFactor > 0)
        {
            // Random.Shared.NextDouble() returns [0.0, 1.0) so r ∈ [-1.0, +1.0).
            // With jitterFactor ∈ [0, 1] (clamped above) and non-negative
            // baseDelaySeconds, the result stays in [0, 2 * baseDelaySeconds).
            var r = (Random.Shared.NextDouble() * 2.0) - 1.0;
            baseDelaySeconds *= 1.0 + (jitterFactor * r);
        }

        // Defensive floor: a user-supplied negative delay (or a pathological
        // RetryOptions constructed directly, bypassing Math.Clamp) would put
        // ScheduleTime in the past and run the retry immediately.
        baseDelaySeconds = Math.Max(0.0, baseDelaySeconds);

        return now + TimeSpan.FromSeconds(baseDelaySeconds);
    }
}

/// <summary>
/// DI shim: carries the <c>IJob</c> constraint so the container composes retry only into job pipelines.
/// The base class is unconstrained (its runtime guard is defense-in-depth and keeps it directly
/// constructible in tests), but registering it unconstrained would instantiate it — and resolve its
/// dependencies — for every in-memory <c>Send</c> and stream request. The pair of shims restores the
/// exact pre-message-support composition cost for non-job paths. A type implementing BOTH IJob and
/// IMessage would match both shims and be double-wrapped — an unsupported shape (Publisher routes the
/// two through different entry points).
/// </summary>
internal sealed class RetryJobPipelineBehavior<TRequest, TResponse> : RetryPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IJob
{
    public RetryJobPipelineBehavior(IJobContext jobContext, IOptions<RetryOptions> options, TimeProvider timeProvider, ILoggerFactory loggerFactory)
        : base(jobContext, options, timeProvider, loggerFactory.CreateLogger<RetryPipelineBehavior<TRequest, TResponse>>())
    {
    }
}

/// <summary>DI shim: the <c>IMessage</c> half of the constraint split — see <see cref="RetryJobPipelineBehavior{TRequest, TResponse}"/>.</summary>
internal sealed class RetryMessagePipelineBehavior<TRequest, TResponse> : RetryPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IMessage
{
    public RetryMessagePipelineBehavior(IJobContext jobContext, IOptions<RetryOptions> options, TimeProvider timeProvider, ILoggerFactory loggerFactory)
        : base(jobContext, options, timeProvider, loggerFactory.CreateLogger<RetryPipelineBehavior<TRequest, TResponse>>())
    {
    }
}
