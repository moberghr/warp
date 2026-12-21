using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

// A message with two handlers, one pinned on a barrier: its fan-out is still running while the other has finished.
public class FanInMessage : IMessage;

public class FanInPinnedHandler : IMessageHandler<FanInMessage>
{
    private readonly BarrierSignal _signal;

    public FanInPinnedHandler(BarrierSignal signal)
    {
        _signal = signal;
    }

    public async Task HandleAsync(FanInMessage message, CancellationToken cancellationToken)
    {
        _signal.Running.Release();
        await _signal.CanFinish.WaitAsync(cancellationToken);
    }
}

public class FanInQuickHandler : IMessageHandler<FanInMessage>
{
    public Task HandleAsync(FanInMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
}

// A message with one handler that fails at once (no retry) and one that completes.
public class FanInFailingMessage : IMessage;

[Retry(0)]
public class FanInFailingHandler : IMessageHandler<FanInFailingMessage>
{
    public Task HandleAsync(FanInFailingMessage message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Always fails");
}

public class FanInPlainHandler : IMessageHandler<FanInFailingMessage>
{
    public Task HandleAsync(FanInFailingMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
}
