using Warp.Core.BackgroundServices;

namespace Warp.Tests.TestData.BackgroundServices;

/// <summary>
/// <see cref="WarpBackgroundService"/> that signals arrival and then waits for the test's release
/// WITHOUT its stopping token, so a host stop cannot end it: the host's shutdown keeps waiting on
/// <c>ExecuteAsync</c> until <see cref="TokenIgnoringBarrierSignal.CanFinish"/> is released. Unlike
/// <see cref="BarrierPinnedService"/>, whose wait ends on the stopping token.
/// </summary>
public sealed class TokenIgnoringPinnedService : WarpBackgroundService
{
    private readonly TokenIgnoringBarrierSignal _signal;

    public TokenIgnoringPinnedService(TokenIgnoringBarrierSignal signal)
    {
        _signal = signal;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            _signal.Running.Release();
#pragma warning disable CA2016 // ignoring the stopping token is the point of this service
            await _signal.CanFinish.WaitAsync();
#pragma warning restore CA2016
        }
        finally
        {
            _signal.Exited.TrySetResult();
        }
    }
}

/// <summary>Barrier for <see cref="TokenIgnoringPinnedService"/>; register it as a singleton.</summary>
public sealed class TokenIgnoringBarrierSignal
{
    public SemaphoreSlim Running { get; } = new(0);

    public SemaphoreSlim CanFinish { get; } = new(0);

    public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
