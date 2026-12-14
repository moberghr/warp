using Shouldly;
using Warp.Core;

namespace Warp.Tests.Features.Locking;

/// <summary>
/// Unit tests for the shipped single-process <see cref="InProcessLockProvider"/>. Verifies the
/// timeout-zero fast-fail, release-on-dispose, and per-name independence that <c>AddSagas()</c>
/// relies on when no database provider is configured.
/// </summary>
[Trait("Category", "NoDb")]
public class InProcessLockProviderTests
{
    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task TryAcquire_WhenHeld_ZeroTimeout_ReturnsNull()
    {
        using var provider = new InProcessLockProvider();

        await using var first = await provider.TryAcquireAsync("k", TimeSpan.Zero, CT);
        first.ShouldNotBeNull();

        var second = await provider.TryAcquireAsync("k", TimeSpan.Zero, CT);
        second.ShouldBeNull();
    }

    [TimedFact]
    public async Task Dispose_WhileACallerWaitsThenItsTokenIsCancelled_TheWaitEnds()
    {
        // Rule 2.22: the container is disposed after a stop that ran out of time while a caller still waits for the
        // lock, and only then is the caller's token cancelled. A disposed gate left that wait pending forever.
        var provider = new InProcessLockProvider();
        var held = await provider.TryAcquireAsync("k", TimeSpan.Zero, CT);
        held.ShouldNotBeNull();
        using var stop = new CancellationTokenSource();
        var waiting = provider.TryAcquireAsync("k", TimeSpan.FromHours(1), stop.Token);

        // Act
        provider.Dispose();
        await stop.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(waiting.WaitAsync(TimeSpan.FromSeconds(5), CT));
    }

    [TimedFact]
    public async Task Dispose_ThenAHeldLockIsReleased_DoesNotThrow()
    {
        // Rule 2.17: releasing a lock never throws, also when the provider was disposed while the lock was held.
        var provider = new InProcessLockProvider();
        var held = await provider.TryAcquireAsync("k", TimeSpan.Zero, CT);
        held.ShouldNotBeNull();

        // Act
        provider.Dispose();

        // Assert
        await Should.NotThrowAsync(held.DisposeAsync().AsTask());
    }

    [TimedFact]
    public async Task TryAcquire_AfterRelease_Succeeds()
    {
        using var provider = new InProcessLockProvider();

        var first = await provider.TryAcquireAsync("k", TimeSpan.Zero, CT);
        first.ShouldNotBeNull();
        await first.DisposeAsync();

        await using var second = await provider.TryAcquireAsync("k", TimeSpan.Zero, CT);
        second.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task TryAcquire_DifferentNames_AreIndependent()
    {
        using var provider = new InProcessLockProvider();

        await using var a = await provider.TryAcquireAsync("a", TimeSpan.Zero, CT);
        await using var b = await provider.TryAcquireAsync("b", TimeSpan.Zero, CT);

        a.ShouldNotBeNull();
        b.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task TryAcquire_PositiveTimeout_AcquiresWhenFree()
    {
        using var provider = new InProcessLockProvider();

        await using var handle = await provider.TryAcquireAsync("k", TimeSpan.FromSeconds(1), CT);

        handle.ShouldNotBeNull();
    }
}
