using Warp.Core.Enums;
using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

/// <summary>A job a behaviour decides without its handler (a skip, as a mutex's), the host gone meanwhile.</summary>
public class SkippedAfterStopRequest : IJob;

public class SkippedAfterStopCommand : IJobHandler<SkippedAfterStopRequest>
{
    public Task HandleAsync(SkippedAfterStopRequest message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The behaviour decides this job; its handler never runs.");
}

/// <summary>
/// A scoped service whose <see cref="Dispose"/> touches what the stopped host disposed, as a service holding a
/// singleton of the host may: disposing the handler scope then throws <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class DisposesIntoTheStoppedHost : IDisposable
{
    public void Dispose() => ObjectDisposedException.ThrowIf(true, typeof(IServiceProvider));
}

/// <summary>
/// Holds on a <see cref="BarrierSignal"/>, then decides the job as a skip (Deleted) without calling the handler. It
/// takes <see cref="DisposesIntoTheStoppedHost"/> from the handler scope, so that scope's disposal, after
/// the pipeline returned, throws.
/// </summary>
public sealed class SkipWithoutHandlerBehaviour : IPipelineBehavior<SkippedAfterStopRequest, Unit>
{
    private readonly BarrierSignal _signal;
    private readonly JobContext _jobContext;

    // The disposable is only taken so the handler scope holds it; the test registers it scoped.
    public SkipWithoutHandlerBehaviour(BarrierSignal signal, JobContext jobContext, DisposesIntoTheStoppedHost heldByTheScope)
    {
        _signal = signal;
        _jobContext = jobContext;
        GC.KeepAlive(heldByTheScope);
    }

    public async Task<Unit> HandleAsync(SkippedAfterStopRequest request, RequestHandlerDelegate<SkippedAfterStopRequest, Unit> next, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await _signal.CanFinish.WaitAsync(CancellationToken.None);
        _signal.CanFinish.Release();

        _jobContext.Outcome = new JobOutcome { State = State.Deleted, LogMessage = "Skipped by the behaviour" };

        return Unit.Value;
    }
}

/// <summary>A job whose skip is decided inside the pipeline, which then throws before it returns.</summary>
public class SkippedThenThrowsAfterStopRequest : IJob;

public class SkippedThenThrowsAfterStopCommand : IJobHandler<SkippedThenThrowsAfterStopRequest>
{
    public Task HandleAsync(SkippedThenThrowsAfterStopRequest message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The behaviour decides this job; its handler never runs.");
}

/// <summary>
/// Holds on a <see cref="BarrierSignal"/>, decides the job as a skip (Deleted) without calling the handler, then
/// throws <see cref="ObjectDisposedException"/> before the pipeline returns, as an outer behaviour reaching into
/// the stopped host after an inner one skipped would.
/// </summary>
public sealed class SkipThenThrowBehaviour : IPipelineBehavior<SkippedThenThrowsAfterStopRequest, Unit>
{
    private readonly BarrierSignal _signal;
    private readonly JobContext _jobContext;

    public SkipThenThrowBehaviour(BarrierSignal signal, JobContext jobContext)
    {
        _signal = signal;
        _jobContext = jobContext;
    }

    public async Task<Unit> HandleAsync(SkippedThenThrowsAfterStopRequest request, RequestHandlerDelegate<SkippedThenThrowsAfterStopRequest, Unit> next, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await _signal.CanFinish.WaitAsync(CancellationToken.None);
        _signal.CanFinish.Release();

        _jobContext.Outcome = new JobOutcome { State = State.Deleted, LogMessage = "Skipped by the behaviour" };
        ObjectDisposedException.ThrowIf(true, typeof(IServiceProvider));

        return Unit.Value;
    }
}
