using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.RunAgain;

namespace Warp.Tests.TestData.Handlers;

public enum PinnedEnding
{
    Complete = 1,
    Throw = 2,
    ThrowTimeout = 3,
    RequeueNow = 4,
    RescheduleLater = 5,
    DeleteByTimeout = 6,
    ThrowDisposed = 7,
    RunAgain = 8,
}

/// <summary>Holds its handler on a <see cref="BarrierSignal"/>, then ends it the way <see cref="Ending"/> says.</summary>
public class PinnedEndingRequest : IJob
{
    public PinnedEnding Ending { get; set; }
}

public class PinnedEndingCommand : IJobHandler<PinnedEndingRequest>
{
    private readonly BarrierSignal _signal;
    private readonly IJobContext _jobContext;

    public PinnedEndingCommand(BarrierSignal signal, IJobContext jobContext)
    {
        _signal = signal;
        _jobContext = jobContext;
    }

    public async Task HandleAsync(PinnedEndingRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await _signal.CanFinish.WaitAsync(cancellationToken);

        // Opened once, open for good: a job that wrongly runs again must fail its test, not park the host's stop.
        _signal.CanFinish.Release();

        switch (message.Ending)
        {
            case PinnedEnding.Throw:
                throw new InvalidOperationException("Failed by itself");

            case PinnedEnding.ThrowDisposed:
                // What a handler reaching into the stopped host throws.
                throw new ObjectDisposedException(nameof(IServiceProvider), "Failed by the stopped host");

            case PinnedEnding.ThrowTimeout:
                // What a Fail-mode timeout hands the retry behaviour.
                throw new TimeoutException("Timed out");

            case PinnedEnding.RequeueNow:
                // The shape a Wait-mode mutex or semaphore produces.
                _jobContext.Outcome = new JobOutcome
                {
                    State = State.Enqueued,
                    ClearHandlerType = true,
                    Reason = OutcomeReason.Concurrency,
                };
                break;

            case PinnedEnding.RescheduleLater:
                // The shape a Wait-mode rate limit or an open circuit produces.
                _jobContext.Outcome = new JobOutcome
                {
                    State = State.Scheduled,
                    ScheduleTime = DateTime.UtcNow.AddHours(1),
                    ClearHandlerType = true,
                    Reason = OutcomeReason.RateLimit,
                };
                break;

            case PinnedEnding.RunAgain:
                // An hour away, so a run that should not happen stays visible as Scheduled.
                _jobContext.RunAgainIn(TimeSpan.FromHours(1));
                break;

            case PinnedEnding.DeleteByTimeout:
                _jobContext.Outcome = new JobOutcome
                {
                    State = State.Deleted,
                    Reason = OutcomeReason.Timeout,
                };
                break;

            case PinnedEnding.Complete:
            default:
                break;
        }
    }
}
