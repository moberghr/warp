using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

/// <summary>Pins the handler scope's cleanup of <see cref="SlowCleanupRequest"/> and reports the job's token being cancelled.</summary>
public class ScopeCleanupSignal
{
    public SemaphoreSlim InCleanup { get; } = new(0);

    public SemaphoreSlim CanFinishCleanup { get; } = new(0);

    public SemaphoreSlim Cancelled { get; } = new(0);

    // Run as the job's token is cancelled, whenever that is: what the worker does from here on comes after it.
    public Action? OnCancelled { get; set; }
}

public class SlowCleanupRequest : IJob
{
    // True: the scoped resource throws from Dispose once released.
    public bool CleanupThrows { get; set; }
}

/// <summary>Scoped: blocks the handler scope's disposal until released, then throws if asked to.</summary>
public sealed class SlowScopedResource : IDisposable
{
    private readonly ScopeCleanupSignal _signal;

    public SlowScopedResource(ScopeCleanupSignal signal) => _signal = signal;

    public bool Throws { get; set; }

    // A cleanup that throws is what the test is about: the worker must end a taken-over attempt without a write all the same.
#pragma warning disable S3877
    public void Dispose()
    {
        _signal.InCleanup.Release();
        if (!_signal.CanFinishCleanup.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("the test never released the scope's cleanup");
        }

        if (Throws)
        {
            throw new InvalidOperationException("scope cleanup failed");
        }
    }
#pragma warning restore S3877
}

/// <summary>Returns at once; its token callback stays registered past its return, so a cancel during cleanup is seen.</summary>
public class SlowCleanupCommand : IJobHandler<SlowCleanupRequest>
{
    private readonly SlowScopedResource _resource;
    private readonly ScopeCleanupSignal _signal;

    public SlowCleanupCommand(SlowScopedResource resource, ScopeCleanupSignal signal)
    {
        _resource = resource;
        _signal = signal;
    }

    public Task HandleAsync(SlowCleanupRequest message, CancellationToken cancellationToken)
    {
        _resource.Throws = message.CleanupThrows;
        cancellationToken.Register(() =>
        {
            _signal.OnCancelled?.Invoke();
            _signal.Cancelled.Release();
        });

        return Task.CompletedTask;
    }
}
