using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Core.Policies;

namespace Warp.Core.Concurrency;

internal class ConcurrencyPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    // How long a recovered Skip-mode attempt refused by its key waits before it tries again.
    internal static readonly TimeSpan RecoveredRetryDelay = TimeSpan.FromSeconds(30);

    private readonly IJobContext _jobContext;
    private readonly IWarpSemaphoreProvider _semaphoreProvider;
    private readonly ConcurrencyLimitResolver _limitResolver;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrencyLocalHolds _localHolds;

    // Builds a behaviour with a private, instance-scoped ConcurrencyLocalHolds — every
    // refusal goes to the database. The DI-registered shims share the process-wide one.
    public ConcurrencyPipelineBehavior(
        IJobContext jobContext,
        IWarpSemaphoreProvider semaphoreProvider,
        ConcurrencyLimitResolver limitResolver,
        TimeProvider timeProvider)
        : this(jobContext, semaphoreProvider, limitResolver, timeProvider, new ConcurrencyLocalHolds())
    {
    }

    internal ConcurrencyPipelineBehavior(
        IJobContext jobContext,
        IWarpSemaphoreProvider semaphoreProvider,
        ConcurrencyLimitResolver limitResolver,
        TimeProvider timeProvider,
        ConcurrencyLocalHolds localHolds)
    {
        _jobContext = jobContext;
        _semaphoreProvider = semaphoreProvider;
        _limitResolver = limitResolver;
        _timeProvider = timeProvider;
        _localHolds = localHolds;
    }

    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TRequest, TResponse> next,
        CancellationToken cancellationToken)
    {
        // Job-backed executions only. Saga proxies (and any other IPolicyExemptHandler) manage their own
        // serialization — the per-correlation saga mutex — and must not contend on an outer key too.
        if (PolicyResolver.Bypasses(request, _jobContext))
        {
            return await next(request, cancellationToken);
        }

        var meta = _jobContext.GetMetadata<IConcurrencyMetadata>();
        PolicyResolver.StampConcurrency(meta, _jobContext.HandlerType, typeof(TRequest));

        if (meta.ConcurrencyKey == null)
        {
            return await next(request, cancellationToken);
        }

        var adminLimit = await _limitResolver.GetLimit(meta.ConcurrencyKey, cancellationToken);
        var effectiveLimit = adminLimit ?? meta.ConcurrencyLimit ?? 1;

        var lockName = ConcurrencyLockName.For(meta.ConcurrencyKey, effectiveLimit);
        IAsyncDisposable? handle;
        using (var concurrencySpan = WarpTelemetry.StartConcurrencyActivity())
        {
            concurrencySpan?.SetTag(WarpTelemetryAttributes.WarpConcurrencyKey, meta.ConcurrencyKey);
            concurrencySpan?.SetTag(WarpTelemetryAttributes.WarpConcurrencyLimit, effectiveLimit);

            // This process alone already fills the key, so the database acquire cannot succeed — refuse
            // without the round trip. Exact, not a guess: see ConcurrencyLocalHolds.
            var locallyFull = _localHolds.IsSaturated(lockName, effectiveLimit);
            handle = locallyFull
                ? null
                : await _semaphoreProvider.TryAcquireAsync(lockName, effectiveLimit, TimeSpan.Zero, cancellationToken);

            if (handle != null)
            {
                _localHolds.Enter(lockName, effectiveLimit);
            }

            concurrencySpan?.SetTag(WarpTelemetryAttributes.WarpConcurrencyAcquired, handle != null);
            if (handle == null)
            {
                concurrencySpan?.SetTag(WarpTelemetryAttributes.WarpConcurrencyLocal, locallyFull);
                concurrencySpan?.AddEvent(new System.Diagnostics.ActivityEvent(WarpTelemetryAttributes.WarpConcurrencyHeldByOtherEvent));
            }
        }

        if (handle == null)
        {
            var mode = meta.ConcurrencyMode ?? ConcurrencyMode.Skip;
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            _jobContext.Outcome = mode == ConcurrencyMode.Wait
                ? BuildRequeueOutcome(meta.ConcurrencyKey, effectiveLimit, now, clearHandlerType: request is not IMessage)
                : BuildSkipOutcome(meta.ConcurrencyKey, effectiveLimit, now, clearHandlerType: request is not IMessage);

            return default!;
        }

        // The slot is this attempt's, so whatever an earlier run held is gone: a later Skip refusal deletes again.
        RecoveryStamp.Clear(_jobContext.Metadata);

        try
        {
            return await next(request, cancellationToken);
        }
        finally
        {
            // Local count first, database lock second — the safe order (see ConcurrencyLocalHolds).
            _localHolds.Exit(lockName, effectiveLimit);
            await handle.DisposeAsync();
        }
    }

    private static JobOutcome BuildRequeueOutcome(string key, int effectiveLimit, DateTime now, bool clearHandlerType) =>
        new()
        {
            State = State.Enqueued,
            ScheduleTime = now,

            // Routed message children must keep HandlerType (§8.14): it IS the routing decision, and
            // re-discovery would look up IJobHandler<T> for a type that only has IMessageHandler<T>
            // registrations. Direct jobs clear it so the next attempt re-discovers.
            ClearHandlerType = clearHandlerType,
            Reason = OutcomeReason.Concurrency,
            LogMessage = $"Requeued — '{key}' full ({effectiveLimit} slots)",
        };

    private JobOutcome BuildSkipOutcome(string key, int effectiveLimit, DateTime now, bool clearHandlerType)
    {
        if (!RecoveryStamp.IsStamped(_jobContext.Metadata, out var waitUntil))
        {
            return new JobOutcome
            {
                State = State.Deleted,
                Reason = OutcomeReason.Concurrency,
                LogMessage = $"Cancelled — '{key}' full ({effectiveLimit} slots)",
            };
        }

        // Crash recovery requeued this job (#585): the slot may be held by the job's own earlier run, through a session
        // the database has not closed yet, so this is no duplicate to drop. Try again later, until the recovery limit's
        // time is up; Scheduled, so it waits for ScheduledJobActivation and cannot spin.
        if (waitUntil is { } deadline && now >= deadline)
        {
            return new JobOutcome
            {
                State = State.Failed,
                Reason = OutcomeReason.RecoveryLimitReached,
                LogMessage = $"Failed — '{key}' still full ({effectiveLimit} slots) at the end of the wait after crash recovery; an earlier run's session may still hold it",
            };
        }

        // Never past the end of the wait: the last attempt comes at the deadline, and fails there if the key is still held.
        var retryAt = waitUntil is { } end && end - now < RecoveredRetryDelay ? end : now + RecoveredRetryDelay;

        return new JobOutcome
        {
            State = JobOutcome.RescheduledState(retryAt, now),
            ScheduleTime = retryAt,

            // Routed message children keep HandlerType (§8.14), as in Wait mode.
            ClearHandlerType = clearHandlerType,
            Reason = OutcomeReason.Concurrency,
            LogMessage = $"Rescheduled — '{key}' full ({effectiveLimit} slots) after crash recovery; an earlier run may still hold it",
        };
    }
}

/// <summary>
/// DI shim: carries the <c>IJob</c> constraint so an in-memory <c>Send</c> never resolves
/// <see cref="ConcurrencyLimitResolver"/> and its scoped DbContext. See the retry shims.
/// </summary>
internal sealed class ConcurrencyJobPipelineBehavior<TRequest, TResponse> : ConcurrencyPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IJob
{
    public ConcurrencyJobPipelineBehavior(
        IJobContext jobContext,
        IWarpSemaphoreProvider semaphoreProvider,
        ConcurrencyLimitResolver limitResolver,
        DatabaseClock clock,
        ConcurrencyLocalHolds localHolds)
        : base(jobContext, semaphoreProvider, limitResolver, clock, localHolds)
    {
    }
}

/// <summary>DI shim: the <c>IMessage</c> half of the constraint split — see <see cref="ConcurrencyJobPipelineBehavior{TRequest, TResponse}"/>.</summary>
internal sealed class ConcurrencyMessagePipelineBehavior<TRequest, TResponse> : ConcurrencyPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IMessage
{
    public ConcurrencyMessagePipelineBehavior(
        IJobContext jobContext,
        IWarpSemaphoreProvider semaphoreProvider,
        ConcurrencyLimitResolver limitResolver,
        DatabaseClock clock,
        ConcurrencyLocalHolds localHolds)
        : base(jobContext, semaphoreProvider, limitResolver, clock, localHolds)
    {
    }
}
