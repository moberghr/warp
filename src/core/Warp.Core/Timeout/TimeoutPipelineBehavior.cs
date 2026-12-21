using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Policies;
using Warp.Core.RunAgain;

namespace Warp.Core.Timeout;

internal sealed class TimeoutPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    // Static on a generic type = one flag per request type per warning, which is the dedupe these warnings want.
    private static int _warnedTotalWithoutDeadline;
    private static int _warnedTotalOnHandler;
    private static int _warnedHandlerUnderTotalStamp;

    private readonly IJobContext _jobContext;
    private readonly TimeProvider _timeProvider;
    private readonly IOptions<TimeoutOptions> _options;
    private readonly ILogger<TimeoutPipelineBehavior<TRequest, TResponse>> _logger;

    public TimeoutPipelineBehavior(
        IJobContext jobContext,
        TimeProvider timeProvider,
        IOptions<TimeoutOptions> options,
        ILogger<TimeoutPipelineBehavior<TRequest, TResponse>> logger)
    {
        _jobContext = jobContext;
        _timeProvider = timeProvider;
        _options = options;
        _logger = logger;
    }

    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TRequest, TResponse> next,
        CancellationToken cancellationToken)
    {
        // Job-backed executions only. Saga proxies (and any other IPolicyExemptHandler) manage their own
        // execution policy — an outer timeout would race the saga's mutex hold + SaveChanges.
        if (PolicyResolver.Bypasses(request, _jobContext))
        {
            return await next(request, cancellationToken);
        }

        var meta = _jobContext.GetMetadata<ITimeoutMetadata>();
        switch (PolicyResolver.StampTimeout(meta, _jobContext.HandlerType, typeof(TRequest)))
        {
            case TimeoutStamp.TotalWithoutDeadline:
                const string totalWithoutDeadlineMessage =
                    "[Timeout(Scope = Total)] on {RequestType} is inert on this execution path: the job was staged "
                    + "directly (e.g. a recurring firing), so no publish-time deadline exists and none can be "
                    + "invented without changing what Total means. Use Scope = PerAttempt for this job type.";
                WarnOnce(ref _warnedTotalWithoutDeadline, totalWithoutDeadlineMessage);

                break;

            case TimeoutStamp.TotalOnHandler:
                const string totalOnHandlerMessage =
                    "[Timeout(Scope = Total)] on the handler of {RequestType} is inert: a Total-scoped timeout is a "
                    + "wall-clock budget measured from enqueue and must be stamped at publish, before any handler "
                    + "is known. Declare Total-scoped timeouts on the request/job type; PerAttempt timeouts may "
                    + "stay on the handler.";
                WarnOnce(ref _warnedTotalOnHandler, totalOnHandlerMessage);

                break;

            // The one shape where a handler declaration loses: a Total timeout is stamped at publish, before
            // any handler is known, and nothing can un-shadow it at execution.
            case TimeoutStamp.AlreadyResolved when meta.TimeoutScope == TimeoutScope.Total
                && PolicyResolver.IsDeclaredOnHandler<TimeoutAttribute>(_jobContext.HandlerType):
                const string handlerUnderTotalStampMessage =
                    "[Timeout] on the handler of {RequestType} is inert: a Total-scoped timeout was already "
                    + "stamped at publish and a wall-clock budget cannot be replaced mid-flight. Move the "
                    + "declaration to the contract, or make the Total-scoped default PerAttempt.";
                WarnOnce(ref _warnedHandlerUnderTotalStamp, handlerUnderTotalStampMessage);

                break;
        }

        var mode = meta.TimeoutMode;
        var scope = meta.TimeoutScope;
        if (meta.TimeoutSeconds is not { } seconds)
        {
            // Last rung: the PerAttempt global default, read live and never stamped. A Total default is
            // publish-stamped and never arrives here.
            if (_options.Value.Default is not { } def || _options.Value.DefaultScope != TimeoutScope.PerAttempt)
            {
                return await next(request, cancellationToken);
            }

            seconds = (int)Math.Ceiling(def.TotalSeconds);
            mode ??= _options.Value.DefaultMode;
            scope ??= TimeoutScope.PerAttempt;
        }

        var effectiveScope = scope ?? TimeoutScope.PerAttempt;
        var effectiveMode = mode ?? TimeoutMode.Delete;
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        TimeSpan delay;
        if (effectiveScope == TimeoutScope.Total && meta.TimeoutDeadlineUtc is { } deadline)
        {
            var remaining = deadline - now;
            delay = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
        else
        {
            delay = TimeSpan.FromSeconds(seconds);
        }

        using var cts = new CancellationTokenSource(delay, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);

        TResponse response;
        try
        {
            response = await next(request, linked.Token);
        }
        catch (Exception exception) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Decided by the tokens, not by the exception's type (#477): the budget ran out and the job was not
            // cancelled, so whatever the handler threw once its token was cancelled is the timeout. Handlers
            // and the libraries under them wrap the OperationCanceledException or report the cancel as an
            // error of their own, which used to pass for an ordinary failure and skip the timeout's mode.
            var message = effectiveScope == TimeoutScope.Total
                ? $"Timed out (deadline exceeded, {seconds}s total budget)"
                : $"Timed out after {seconds}s";

            if (effectiveMode == TimeoutMode.Fail)
            {
                // What the handler threw instead of an OperationCanceledException stays readable as the cause.
                throw exception is OperationCanceledException
                    ? new TimeoutException(message)
                    : new TimeoutException(message, exception);
            }

            if (exception is not OperationCanceledException)
            {
                // Delete mode keeps no exception on the job, so this is the only record of what was thrown.
                _logger.LogDebug(exception, "{RequestType} threw {ExceptionType} after its timeout elapsed; treated as the timeout", typeof(TRequest).Name, exception.GetType().Name);
            }

            _jobContext.Outcome = new JobOutcome
            {
                State = State.Deleted,
                Reason = OutcomeReason.Timeout,
                LogMessage = message,
            };

            return default!;
        }

        // A polling handler checks quickly and never looks at its token, so a Total deadline that only cancels the
        // token would never stop it: past the deadline, a run that returned asking to run again ends as a timed-out
        // run does. Whichever way the two behaviours are registered: inside this one the run-again outcome is already
        // set, outside it the handler's request is still pending. PerAttempt is unchanged (each run has its budget).
        if (effectiveScope == TimeoutScope.Total
            && cts.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested
            && TakeRunAgain())
        {
            var message = $"Timed out (deadline exceeded, {seconds}s total budget): not run again";
            if (effectiveMode == TimeoutMode.Fail)
            {
                throw new TimeoutException(message);
            }

            _jobContext.Outcome = new JobOutcome
            {
                State = State.Deleted,
                Reason = OutcomeReason.Timeout,
                LogMessage = message,
            };
        }

        return response;
    }

    // Takes back a run-again the handler asked for, set as an outcome or still pending; false when there is none.
    private bool TakeRunAgain()
    {
        var taken = false;
        if (_jobContext.Outcome is { Reason: OutcomeReason.RunAgain })
        {
            // The run-again behaviour counted this run again when it set the outcome; it will not happen.
            var runAgain = _jobContext.GetMetadata<IRunAgainMetadata>();
            runAgain.RunAgainCount = Math.Max(0, runAgain.RunAgainCount - 1);
            _jobContext.Outcome = null;
            taken = true;
        }

        // A run-again behaviour registered inside this one ends a run at its limit as a limit failure, and one
        // registered outside never gets that far. Past the deadline both orders end as the timeout, and nothing
        // was counted for the limit, so the count stays as it is.
        if (_jobContext.Outcome is { Reason: OutcomeReason.RunAgainLimitReached })
        {
            _jobContext.Outcome = null;
            taken = true;
        }

        if (_jobContext is JobContext { RunAgainDelay: not null } jobContext)
        {
            jobContext.RunAgainDelay = null;
            taken = true;
        }

        return taken;
    }

    private void WarnOnce(ref int flag, string message)
    {
        if (Interlocked.Exchange(ref flag, 1) == 0)
        {
#pragma warning disable CA2254 // All three call sites pass a constant template with the same single placeholder.
            _logger.LogWarning(message, typeof(TRequest).Name);
#pragma warning restore CA2254
        }
    }
}
