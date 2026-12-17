using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Tests.Contracts;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Core;

// What a job's dispatch reports about reaching its handler (#446): the workers leave an attempt that never reached it
// for recovery, and the circuit breaker does not count it. Each dispatch (generated, reflection, and one registered
// by an assembly built before the report existed) is run through JobDispatcher.ExecuteJobHandler, as the workers do.
// The reflection and legacy cases use jobs and handlers of Warp.Tests.Contracts, built without the generator.
[Trait("Category", "NoDb")]
public sealed class JobHandlerEntryTests : IDisposable
{
    public JobHandlerEntryTests() => JobExecutionContext.Current = new JobExecutionInfo { JobId = Guid.NewGuid() };

    private static JobExecutionInfo Execution => JobExecutionContext.Current.ShouldNotBeNull();

    public void Dispose() => JobExecutionContext.Current = null;

    [TimedFact]
    public void HandlerMayHaveRun_BeforeTheDispatch_IsFalse()
    {
        // Assert: what the worker builds before the dispatch (the handler scope, the job's context) has not run it.
        Execution.HandlerMayHaveRun.ShouldBeFalse();
    }

    [TimedFact]
    public async Task ExecuteJobHandler_ReflectionDispatchRunsTheHandler_ReportsItEntered()
    {
        // Arrange — no generator saw this type, so it takes the reflection dispatch.
        WarpGeneratedHandlerRegistry.TryGetJobDispatch(typeof(ReflectionEntryRequest), out _).ShouldBeFalse();
        await using var provider = Provider<ReflectionEntryRequest, ReflectionEntryHandler>(throwBeforeTheHandler: false);

        // Act
        await JobDispatcher.ExecuteJobHandler(new ReflectionEntryRequest(), typeof(ReflectionEntryRequest), typeof(ReflectionEntryHandler), provider, Xunit.TestContext.Current.CancellationToken);

        // Assert
        Execution.DispatchStarted.ShouldBeTrue();
        Execution.ReportsHandlerEntry.ShouldBeTrue();
        Execution.HandlerEntered.ShouldBeTrue();
        Execution.HandlerMayHaveRun.ShouldBeTrue();
    }

    [TimedFact]
    public async Task ExecuteJobHandler_ReflectionDispatchBehaviourThrowsBeforeTheHandler_ReportsItNotEntered()
    {
        // Arrange
        WarpGeneratedHandlerRegistry.TryGetJobDispatch(typeof(ReflectionEntryRequest), out _).ShouldBeFalse();
        await using var provider = Provider<ReflectionEntryRequest, ReflectionEntryHandler>(throwBeforeTheHandler: true);

        // Act
        await Should.ThrowAsync<ObjectDisposedException>(JobDispatcher.ExecuteJobHandler(new ReflectionEntryRequest(), typeof(ReflectionEntryRequest), typeof(ReflectionEntryHandler), provider, Xunit.TestContext.Current.CancellationToken));

        // Assert
        Execution.DispatchStarted.ShouldBeTrue();
        Execution.ReportsHandlerEntry.ShouldBeTrue();
        Execution.HandlerEntered.ShouldBeFalse();
        Execution.HandlerMayHaveRun.ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteJobHandler_GeneratedDispatch_ReportsWhetherTheHandlerWasEntered(bool throwBeforeTheHandler)
    {
        // Arrange
        WarpGeneratedHandlerRegistry.TryGetJobDispatch(typeof(HandlerEntryRequest), out _).ShouldBeTrue();
        await using var provider = Provider<HandlerEntryRequest, HandlerEntryCommand>(throwBeforeTheHandler);

        // Act
        var execute = JobDispatcher.ExecuteJobHandler(new HandlerEntryRequest(), typeof(HandlerEntryRequest), typeof(HandlerEntryCommand), provider, Xunit.TestContext.Current.CancellationToken);
        if (throwBeforeTheHandler)
        {
            await Should.ThrowAsync<ObjectDisposedException>(execute);
        }
        else
        {
            await execute;
        }

        // Assert
        Execution.DispatchStarted.ShouldBeTrue();
        Execution.ReportsHandlerEntry.ShouldBeTrue();
        Execution.HandlerEntered.ShouldBe(!throwBeforeTheHandler);
        Execution.HandlerMayHaveRun.ShouldBe(!throwBeforeTheHandler);
    }

    [TimedFact]
    public async Task ExecuteJobHandler_LegacyDispatchThatReportsNothing_IsTakenToHaveRunTheHandler()
    {
        // Arrange — a dispatch as an older generator wrote it: no Begin, no Enter. It fails before any handler, and
        // still must not read as "never ran", since nothing tells the worker it did not.
        WarpGeneratedHandlerRegistry.AddJobDispatch(typeof(LegacyEntryRequest), (_, _, _, _) => throw new ObjectDisposedException(nameof(IServiceProvider)));
        await using var provider = new ServiceCollection().BuildServiceProvider();

        // Act
        await Should.ThrowAsync<ObjectDisposedException>(async () => await JobDispatcher.ExecuteJobHandler(new LegacyEntryRequest(), typeof(LegacyEntryRequest), typeof(LegacyEntryHandler), provider, Xunit.TestContext.Current.CancellationToken));

        // Assert
        Execution.DispatchStarted.ShouldBeTrue();
        Execution.ReportsHandlerEntry.ShouldBeFalse();
        Execution.HandlerMayHaveRun.ShouldBeTrue();
    }

    private static ServiceProvider Provider<TRequest, THandler>(bool throwBeforeTheHandler)
        where TRequest : IJob
        where THandler : class, IJobHandler<TRequest>
    {
        var services = new ServiceCollection();
        services.AddTransient<IJobHandler<TRequest>, THandler>();
        if (throwBeforeTheHandler)
        {
            services.AddTransient<IPipelineBehavior<TRequest, Unit>, ThrowingBehaviour<TRequest>>();
        }

        return services.BuildServiceProvider();
    }

    // What a policy behaviour's store read throws once the host's services are disposed.
    private sealed class ThrowingBehaviour<TRequest> : IPipelineBehavior<TRequest, Unit>
        where TRequest : IJob
    {
        public Task<Unit> HandleAsync(TRequest request, RequestHandlerDelegate<TRequest, Unit> next, CancellationToken cancellationToken) =>
            throw new ObjectDisposedException(nameof(IServiceProvider));
    }
}
