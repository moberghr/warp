using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.BackgroundServices;

namespace Warp.Tests.BackgroundServices;

[GenerateDatabaseTests]
public abstract class GracefulShutdownOrderingTestsBase : IntegrationTestBase
{
    protected GracefulShutdownOrderingTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    /// <summary>
    /// Pin user code with a service that ignores its stopping token, so the host's stop cannot get past
    /// <c>ExecuteAsync</c> until the test releases it. Start the stop and assert the instance row is deleted
    /// while <c>ExecuteAsync</c> is still running; then release so the host finishes stopping.
    /// </summary>
    [TimedFact(15_000)]
    public async Task Shutdown_LeaseDeletedBeforeWaitingOnExecuteAsync()
    {
        var barrier = new TokenIgnoringBarrierSignal();

        var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: cfg => cfg.AddBackgroundService<TokenIgnoringPinnedService>(),
            configureServices: services => services.AddSingleton(barrier));

        var reached = await barrier.Running.WaitAsync(
            TimeSpan.FromSeconds(8),
            Xunit.TestContext.Current.CancellationToken);
        reached.ShouldBeTrue("TokenIgnoringPinnedService must reach ExecuteAsync");

        // Not awaited: the stop cannot complete while ExecuteAsync is pinned.
        var stopTask = server.DisposeAsync().AsTask();

        try
        {
            // Throws TimeoutException if the row outlives the wait: the delete waited on user code.
            await server.WaitForBackgroundServiceDeleted(
                nameof(TokenIgnoringPinnedService),
                timeout: TimeSpan.FromSeconds(8));

            barrier.Exited.Task.IsCompleted.ShouldBeFalse("the row must be deleted while ExecuteAsync is still running");
            stopTask.IsCompleted.ShouldBeFalse("the host's stop must still be waiting on ExecuteAsync");
        }
        finally
        {
            // Awaited here too when the wait or an assertion failed, so the test never returns with the host still stopping.
            barrier.CanFinish.Release();
            await stopTask;
        }

        barrier.Exited.Task.IsCompleted.ShouldBeTrue();
    }
}
