using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core.Handlers;

namespace Warp.Mediator.Tests;

public class AddWarpMediatorTests
{
    [TimedFact]
    public async Task Send_RequestWithBehavior_RunsTheBehaviorAroundTheHandler()
    {
        await using var provider = Build(x => x.AddWarpMediator());
        await using var scope = provider.CreateAsyncScope();

        var answer = await Mediator(scope).Send(new Greet("Ana"), TestContext.Current.CancellationToken);

        answer.ShouldBe("Hello Ana");
        provider.GetRequiredService<CallLog>().Entries.ShouldBe(["before Greet", "after Greet"]);
    }

    [TimedFact]
    public async Task CreateStream_StreamWithBehavior_YieldsEveryItemThroughTheBehavior()
    {
        await using var provider = Build(x => x.AddWarpMediator());
        await using var scope = provider.CreateAsyncScope();
        var items = new List<int>();

        await foreach (var item in Mediator(scope).CreateStream(new CountTo(3), TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        items.ShouldBe([10, 20, 30]);
    }

    [TimedFact]
    public async Task AddWarpMediator_CalledTwice_RegistersHandlersAndBehaviorsOnce()
    {
        await using var provider = Build(x => x.AddWarpMediator().AddWarpMediator());
        await using var scope = provider.CreateAsyncScope();

        await Mediator(scope).Send(new Greet("Ana"), TestContext.Current.CancellationToken);

        provider.GetRequiredService<CallLog>().Entries.ShouldBe(["before Greet", "after Greet"]);
        scope.ServiceProvider.GetServices<IRequestHandler<Greet, string>>().Count().ShouldBe(1);
    }

    [TimedFact]
    public async Task Send_ByDefault_RunsInTheCallersScope()
    {
        await using var provider = Build(x => x.AddWarpMediator());
        await using var scope = provider.CreateAsyncScope();

        var id = await Mediator(scope).Send(new WhichScope(), TestContext.Current.CancellationToken);

        id.ShouldBe(scope.ServiceProvider.GetRequiredService<ScopeState>().Id);
    }

    // Whichever of the calls turned it on, and in either order.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Send_ScopePerSendFromOneOfTwoCalls_RunsInAnInitializedScopeOfItsOwn(bool optionFirst)
    {
        await using var provider = Build(x =>
        {
            x.AddWarpMediator(y => y.ScopePerSend = optionFirst);
            x.AddWarpMediator(y => y.ScopePerSend = !optionFirst);
            x.AddSingleton<ISendScopeInitializer, CopyTenant>();
        });
        await using var scope = provider.CreateAsyncScope();
        var callers = scope.ServiceProvider.GetRequiredService<ScopeState>();
        callers.Tenant = "acme";

        var id = await Mediator(scope).Send(new WhichScope(), TestContext.Current.CancellationToken);
        var tenant = await Mediator(scope).Send(new WhichTenant(), TestContext.Current.CancellationToken);

        id.ShouldNotBe(callers.Id);
        tenant.ShouldBe("acme");
    }

    // The second call may be there to add a library, long after the application decorated the mediator.
    [TimedFact]
    public async Task AddWarpMediator_CalledAgainAfterADecorator_KeepsTheDecorator()
    {
        await using var provider = Build(x =>
        {
            x.AddWarpMediator();
            x.Count(y => y.ServiceType == typeof(IMediator)).ShouldBe(1);
            x.AddScoped<IMediator, DecoratedMediator>();
            WarpGeneratedMediatorRegistry.Add(y => AddLateLibrary(y, x));
            x.AddWarpMediator();
        });
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetServices<IMediator>().Count().ShouldBe(2);
        Mediator(scope).ShouldBeOfType<DecoratedMediator>();
        scope.ServiceProvider.GetService<LateLibraryService>().ShouldNotBeNull();
    }

    // One test for both halves: the library's assembly loads once per process.
    [TimedFact]
    public async Task AddWarpMediator_LibraryNotLoadedYet_FoundOnlyWhenItsAssemblyIsPassed()
    {
        var services = new ServiceCollection();
        services.AddWarpMediator();
        services.Any(x => IsFromTheLibrary(x.ServiceType)).ShouldBeFalse();

        AddLibrary(services);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        (await SendToLibrary(Mediator(scope))).ShouldBe("library");
    }

    [TimedFact]
    public async Task SendAndCreateStream_NoHandler_SayWhatToCheck()
    {
        await using var provider = Build(x => x.AddWarpMediator());
        await using var scope = provider.CreateAsyncScope();
        var mediator = Mediator(scope);

        var send = await Should.ThrowAsync<InvalidOperationException>(
            () => mediator.Send(new Unhandled(), TestContext.Current.CancellationToken));
        var stream = Should.Throw<InvalidOperationException>(
            () => mediator.CreateStream(new UnhandledStream(), TestContext.Current.CancellationToken));

        send.Message.ShouldStartWith("No handler registered for Unhandled.");
        send.Message.ShouldContain("AddWarpMediator(null, typeof(SomeTypeInThatAssembly).Assembly)");
        stream.Message.ShouldStartWith("No stream handler registered for UnhandledStream.");
        stream.Message.ShouldContain("AddWarpMediator(null, typeof(SomeTypeInThatAssembly).Assembly)");
    }

    // What generated code hands over for an assembly with handlers: them, and a mediator of its own. The registry is
    // the process's, so only for the host under test.
    private static void AddLateLibrary(IServiceCollection services, IServiceCollection host)
    {
        if (!ReferenceEquals(services, host))
        {
            return;
        }

        services.AddTransient<LateLibraryService>();
        services.AddScoped<IMediator, LateLibraryMediator>();
    }

    private static bool IsFromTheLibrary(Type serviceType) =>
        serviceType.ToString().Contains("LibraryPing", StringComparison.Ordinal);

    // Kept out of the test method: a method that names a library type may load the library when it is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddLibrary(IServiceCollection services) =>
        services.AddWarpMediator(null, typeof(Library.LibraryPing).Assembly);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<string> SendToLibrary(IMediator mediator) =>
        mediator.Send(new Library.LibraryPing(), TestContext.Current.CancellationToken);

    private static IMediator Mediator(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<IMediator>();

    private static ServiceProvider Build(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        services.AddSingleton<CallLog>();
        services.AddScoped<ScopeState>();
        register(services);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
