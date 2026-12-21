using Microsoft.Extensions.Logging;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Policies;

namespace Warp.Core.RunAgain;

/// <summary>
/// Turns a handler's <see cref="RunAgainExtensions.RunAgainIn"/> request into an outcome once the handler has
/// returned: the job is rescheduled on the existing outcome path of both worker modes (no worker code reads the
/// request), or ends failed past its limit.
/// </summary>
internal class RunAgainPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly IJobContext _jobContext;
    private readonly RunAgainSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public RunAgainPipelineBehavior(IJobContext jobContext, RunAgainSettings settings, TimeProvider timeProvider, ILogger logger)
    {
        _jobContext = jobContext;
        _settings = settings;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<TResponse> HandleAsync(TRequest request, RequestHandlerDelegate<TRequest, TResponse> next, CancellationToken cancellationToken)
    {
        // Already armed: a send nested in the job's handler shares its scoped context, and the job's own pipeline
        // owns the request.
        if (PolicyResolver.Bypasses(request, _jobContext) || _jobContext is not JobContext { RunAgainArmed: false } jobContext)
        {
            return await next(request, cancellationToken);
        }

        // Before the handler, like retry: the row carries its limit even when no run-again is asked for.
        PolicyResolver.StampRunAgain(_jobContext.GetMetadata<IRunAgainMetadata>(), _jobContext.HandlerType, typeof(TRequest));

        jobContext.RunAgainDelay = null;
        jobContext.RunAgainArmed = true;
        TResponse response;
        try
        {
            // A throw passes through untouched: the exception decides (retry or failure), and the request is dropped.
            response = await next(request, cancellationToken);
        }
        finally
        {
            jobContext.RunAgainArmed = false;
        }

        if (jobContext.RunAgainDelay is not { } delay)
        {
            return response;
        }

        jobContext.RunAgainDelay = null;

        // An outcome another behaviour (or the handler itself) decided is the authority: a timeout delete, a held
        // mutex. Running the job again over it would undo that decision.
        if (_jobContext.Outcome != null)
        {
            _logger.LogDebug("Run-again request for job {JobId} dropped: the attempt already has a {State} outcome", _jobContext.JobId, _jobContext.Outcome.State);

            return response;
        }

        // Re-read: GetMetadata copies the dictionary, so the proxy taken before next() may be orphaned.
        var meta = _jobContext.GetMetadata<IRunAgainMetadata>();
        var maxRuns = meta.RunAgainMaxRuns ?? _settings.DefaultMaxRuns;
        if (meta.RunAgainCount >= maxRuns)
        {
            // Terminal and never auto-deleted, but not a circuit-breaker failure: a poll that never finished says
            // nothing about the dependency's health (the breaker only counts what the handler throws).
            _jobContext.Outcome = new JobOutcome
            {
                State = State.Failed,
                Reason = OutcomeReason.RunAgainLimitReached,
                LogMessage = $"Not run again: the job has been run again {meta.RunAgainCount} times, its limit",
            };

            return response;
        }

        meta.RunAgainCount++;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var scheduleTime = delay > DateTime.MaxValue - now ? DateTime.MaxValue : now + delay;

        // The delay is positive, so this is Scheduled and ScheduledJobActivation announces the row when it falls due
        // (rule 2.8). Routed message children keep HandlerType: it IS the routing decision (rule 8.14).
        _jobContext.Outcome = new JobOutcome
        {
            State = JobOutcome.RescheduledState(scheduleTime, now),
            ScheduleTime = scheduleTime,
            ClearHandlerType = request is not IMessage,
            Reason = OutcomeReason.RunAgain,
        };

        return response;
    }
}

/// <summary>DI shim: composes the behaviour into job pipelines only (see <c>RetryJobPipelineBehavior</c>).</summary>
internal sealed class RunAgainJobPipelineBehavior<TRequest, TResponse> : RunAgainPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IJob
{
    public RunAgainJobPipelineBehavior(IJobContext jobContext, RunAgainSettings settings, TimeProvider timeProvider, ILoggerFactory loggerFactory)
        : base(jobContext, settings, timeProvider, loggerFactory.CreateLogger<RunAgainPipelineBehavior<TRequest, TResponse>>())
    {
    }
}

/// <summary>DI shim: the <c>IMessage</c> half of the constraint split.</summary>
internal sealed class RunAgainMessagePipelineBehavior<TRequest, TResponse> : RunAgainPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IMessage
{
    public RunAgainMessagePipelineBehavior(IJobContext jobContext, RunAgainSettings settings, TimeProvider timeProvider, ILoggerFactory loggerFactory)
        : base(jobContext, settings, timeProvider, loggerFactory.CreateLogger<RunAgainPipelineBehavior<TRequest, TResponse>>())
    {
    }
}
