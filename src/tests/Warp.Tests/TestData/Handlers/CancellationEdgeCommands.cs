using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

public class IgnoresCancellationRequest : IJob;

/// <summary>
/// Parks on the barrier WITHOUT observing its token, then returns normally: the handler that is asked
/// to cancel and finishes its work anyway.
/// </summary>
public class IgnoresCancellationCommand : IJobHandler<IgnoresCancellationRequest>
{
    private readonly BarrierSignal _signal;

    public IgnoresCancellationCommand(BarrierSignal signal) => _signal = signal;

    public async Task HandleAsync(IgnoresCancellationRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await _signal.CanFinish.WaitAsync(CancellationToken.None);
    }
}

public class ThrowsOwnCancellationRequest : IJob;

/// <summary>
/// Throws an <see cref="OperationCanceledException"/> nobody asked for (an inner timeout, a cancelled
/// HTTP call). Nothing cancelled the job, so this is a failure, not a cancellation.
/// </summary>
public class ThrowsOwnCancellationCommand : IJobHandler<ThrowsOwnCancellationRequest>
{
    public Task HandleAsync(ThrowsOwnCancellationRequest message, CancellationToken cancellationToken) =>
        throw new OperationCanceledException("The handler gave up on its own");
}

public class WrapsCancellationRequest : IJob;

/// <summary>
/// Parks on the barrier observing its token and, once it is cancelled, reports the cancellation as an error
/// of its own with the cancellation as the inner exception: what a handler does when a library under it
/// wraps the <see cref="OperationCanceledException"/> (#477).
/// </summary>
public class WrapsCancellationCommand : IJobHandler<WrapsCancellationRequest>
{
    private readonly BarrierSignal _signal;

    public WrapsCancellationCommand(BarrierSignal signal) => _signal = signal;

    public async Task HandleAsync(WrapsCancellationRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();

        try
        {
            await _signal.CanFinish.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("wrapped", new TaskCanceledException());
        }
    }
}

public class FailsAfterReturningRequest : IJob;

/// <summary>
/// Waits until its token is cancelled, ignores that and returns normally; disposing its scope then fails. What
/// the worker sees is an error after the handler returned, on a job whose token is cancelled.
/// </summary>
public class FailsAfterReturningCommand : IJobHandler<FailsAfterReturningRequest>
{
    private readonly BarrierSignal _signal;

    // Resolved, so that the handler's scope disposes it.
    public FailsAfterReturningCommand(BarrierSignal signal, ThrowsOnDispose dependency)
    {
        ArgumentNullException.ThrowIfNull(dependency);
        _signal = signal;
    }

    public async Task HandleAsync(FailsAfterReturningRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();

        try
        {
            await _signal.CanFinish.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Ignored: the work is finished anyway.
        }
    }
}

public sealed class ThrowsOnDispose : IDisposable
{
    public const string Message = "The scope could not be disposed";

#pragma warning disable S3877 // the point of this fixture: the handler's scope fails to dispose.
    public void Dispose() => throw new InvalidOperationException(Message);
#pragma warning restore S3877
}

public class CancelledThenPinnedRequest : IJob;

/// <summary>
/// Reports on <c>Running</c> when it starts and again once its token is cancelled, then parks on the barrier
/// before it lets the cancellation out: holds the window between the monitor reading a request and the
/// worker's finalizing write.
/// </summary>
public class CancelledThenPinnedCommand : IJobHandler<CancelledThenPinnedRequest>
{
    private readonly BarrierSignal _signal;

    public CancelledThenPinnedCommand(BarrierSignal signal) => _signal = signal;

    public async Task HandleAsync(CancelledThenPinnedRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();

        try
        {
            await _signal.CanFinish.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _signal.Running.Release();
            await _signal.CanFinish.WaitAsync(CancellationToken.None);
            throw;
        }
    }
}

public class IgnoresTokenThenEndsRequest : IJob
{
    public bool Throws { get; set; }
}

/// <summary>
/// Reports on <c>Running</c> when it starts and again when its token is cancelled, which it never observes; once
/// released it returns, or throws an error of its own when <see cref="IgnoresTokenThenEndsRequest.Throws"/> is set.
/// </summary>
public class IgnoresTokenThenEndsCommand : IJobHandler<IgnoresTokenThenEndsRequest>
{
    private readonly BarrierSignal _signal;

    public IgnoresTokenThenEndsCommand(BarrierSignal signal) => _signal = signal;

    public async Task HandleAsync(IgnoresTokenThenEndsRequest message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await using (cancellationToken.Register(() => _signal.Running.Release()))
        {
            await _signal.CanFinish.WaitAsync(CancellationToken.None);
        }

        if (message.Throws)
        {
            throw new InvalidOperationException("Failed by itself after its job was taken over");
        }
    }
}
