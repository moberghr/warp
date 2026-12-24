using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Handlers;
using Warp.Core.Logging;
using Warp.Mediator.Tests.Library;
using Warp.Provider.PostgreSql;
using Warp.Tests.Http;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Core;

/// <summary>
/// Warp.Core on top of the Warp.Mediator package: what moved is still found through Warp.Core, and the entry points of
/// both compose on one service collection.
/// </summary>
[Trait("Category", "NoDb")]
public class MediatorPackageCompositionTests
{
    // New in 11.0, so no earlier assembly can look for them in Warp.Core.
    private static readonly string[] NewInTheMediatorPackage =
    [
        "WarpGeneratedMediatorRegistry",
        "WarpMediatorServiceCollectionExtensions",
        "WarpMediatorTelemetry",
    ];

    [TimedFact]
    public void ForwardedTypes_OfCore_AreEveryPublicTypeThatMoved()
    {
        var moved = typeof(IMediator).Assembly.GetExportedTypes()
            .Where(x => !NewInTheMediatorPackage.Contains(x.Name, StringComparer.Ordinal))
            .Select(x => x.FullName);

        var forwarded = typeof(IJob).Assembly.GetForwardedTypes()
            .Select(x => x.FullName);

        forwarded.ShouldBe(moved, ignoreOrder: true);
    }

    [TimedFact]
    public void WarpTelemetry_SourceAndMeter_AreTheMediatorsOwn()
    {
        WarpTelemetry.ActivitySource.ShouldBeSameAs(WarpMediatorTelemetry.ActivitySource);
        WarpTelemetry.Meter.ShouldBeSameAs(WarpMediatorTelemetry.Meter);
        WarpTelemetry.ActivitySource.Name.ShouldBe(WarpTelemetry.ServiceName);
        WarpTelemetry.Meter.Name.ShouldBe(WarpTelemetry.ServiceName);
    }

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddWarpAndAddWarpServer_OnOneHost_RegisterABehaviorAndAMessageHandlerOnce(bool warpFirst)
    {
        var services = CreateServices();

        if (warpFirst)
        {
            services.AddWarp<TestContext>(x => x.UsePostgreSql());
            services.AddWarpServer<TestContext>(_ => { });
        }
        else
        {
            services.AddWarpServer<TestContext>(x => x.UsePostgreSql());
            services.AddWarp<TestContext>(_ => { });
        }

        services.Count(x => x.ServiceType == typeof(IPipelineBehavior<RegisteredOnceMessage, Unit>)).ShouldBe(1);
        services.Count(x => x.ServiceType == typeof(IMessageHandler<RegisteredOnceMessage>)).ShouldBe(1);
    }

    [TimedTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AddWarpAndAddWarpMediator_ScopePerSendFromEither_IsOn(bool warpFirst, bool optionOnWarp)
    {
        var services = CreateServices();
        void AddWarp() => services.AddWarp<TestContext>(x =>
        {
            x.UsePostgreSql();
            x.Mediator.ScopePerSend = optionOnWarp;
        });
        void AddMediator() => services.AddWarpMediator(x => x.ScopePerSend = !optionOnWarp);

        Action[] calls = warpFirst ? [AddWarp, AddMediator] : [AddMediator, AddWarp];
        foreach (var call in calls)
        {
            call();
        }

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IMediator>().ShouldBeAssignableTo<ISendScopeBypass>();
        services.Count(x => x.ServiceType == typeof(IPipelineBehavior<RegisteredOnceMessage, Unit>)).ShouldBe(1);
    }

    // The shape of an ordinary application whose handlers live in a class library that Program.cs names only inside an
    // endpoint: the library is referenced, but not loaded when AddWarp runs. One test for both halves, since the
    // library's assembly loads once per process; nothing else in this project may name it.
    [TimedFact]
    public async Task AddWarp_ReferencedLibraryNotLoadedYet_FoundOnlyWhenItsAssemblyIsPassed()
    {
        var withoutTheLibrary = CreateServices();
        withoutTheLibrary.AddWarp<TestContext>(x => x.UsePostgreSql());
        await using var provider = withoutTheLibrary.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => SendToLibrary(scope.ServiceProvider));
        failure.Message.ShouldContain("No handler registered for LibraryPing");
        failure.Message.ShouldContain("not been used yet when AddWarp or AddWarpMediator ran");

        var withTheLibrary = CreateServices();
        PassLibrary(withTheLibrary);
        withTheLibrary.AddWarp<TestContext>(x => x.UsePostgreSql());
        await using var secondProvider = withTheLibrary.BuildServiceProvider();
        await using var secondScope = secondProvider.CreateAsyncScope();
        (await SendToLibrary(secondScope.ServiceProvider)).ShouldBe("library");
    }

    [TimedTheory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public void AddWarpMediator_AfterAddWarpExcludedTheAssembly_LeavesItsHandlersOut(bool excluded, int expected)
    {
        var services = CreateServices();
        services.AddWarp<TestContext>(x =>
        {
            x.UsePostgreSql();
            if (excluded)
            {
                x.ExcludeHandlersFromAssembly(typeof(EchoHandler).Assembly);
            }
        });

        // As an assembly whose code first runs after AddWarp does. The registry is the process's, so only for this host.
        WarpGeneratedMediatorRegistry.Add(x =>
        {
            if (ReferenceEquals(x, services))
            {
                x.AddTransient<IRequestHandler<EchoRequest, EchoResponse>, EchoHandler>();
            }
        });
        services.AddWarpMediator();

        services.Count(x => x.ServiceType == typeof(IRequestHandler<EchoRequest, EchoResponse>)).ShouldBe(expected);
    }

    [TimedFact]
    public void AddWarpAndAddWarpServer_OnOneHost_RegisterTheMediatorOnce()
    {
        var services = CreateServices();
        services.AddWarp<TestContext>(x => x.UsePostgreSql());
        services.AddWarpServer<TestContext>(_ => { });

        services.Count(x => x.ServiceType == typeof(IMediator)).ShouldBe(1);
    }

    // Outside the test method: compiling a method that names a library type may load the library.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PassLibrary(IServiceCollection services) =>
        services.AddWarpMediator(null, typeof(LibraryPing).Assembly);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<string> SendToLibrary(IServiceProvider scope) =>
        scope.GetRequiredService<IMediator>().Send(new LibraryPing(), Xunit.TestContext.Current.CancellationToken);

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseNpgsql("Host=x;Database=x;Username=x;Password=x"));

        return services;
    }
}
