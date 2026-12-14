using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Handlers;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Core;

// Issue #321 end to end, through the real AddWarp registration and a real database. One long-lived
// scope stands in for a Blazor Server circuit (the circuit's scope is an ordinary IServiceScope that
// lives as long as the browser tab); the second test drives it from a real Blazor component. Two sends
// are in flight from it at the same time, pinned inside their handlers. Without ScopePerSend they would
// share the circuit's one DbContext and EF would throw "A second operation was started on this context
// instance"; with it each handler has its own context, and its IPublisher stages onto that same
// context, so one SaveChanges commits the business row and the job together.
[GenerateDatabaseTests]
public abstract class ScopePerSendCircuitTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ScopePerSendCircuitTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task TwoConcurrentSendsFromOneLongLivedScope_EachCommitsItsRowAndJobOnItsOwnContext()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var provider = BuildProvider(barrier);
        await using var circuit = provider.CreateAsyncScope();
        var mediator = circuit.ServiceProvider.GetRequiredService<IMediator>();
        var circuitContext = circuit.ServiceProvider.GetRequiredService<TestContext>();

        var first = mediator.Send(new CircuitWriteRequest(), ct);
        var second = mediator.Send(new CircuitWriteRequest(), ct);

        // Both handlers are inside their critical section at once, each holding unsaved changes.
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the first handler never started");
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second handler never started");
        barrier.CanFinish.Release(2);

        var results = await Task.WhenAll(first, second);

        results[0].Context.ShouldNotBeSameAs(results[1].Context);
        results[0].Context.ShouldNotBeSameAs(circuitContext);
        results[1].Context.ShouldNotBeSameAs(circuitContext);

        await using var assertCtx = _fixture.CreateContext();
        (await assertCtx.TestLogs.CountAsync(ct)).ShouldBe(2);
        var jobIds = results.Select(x => x.JobId).ToList();
        (await assertCtx.Set<Job>().CountAsync(x => jobIds.Contains(x.Id), ct)).ShouldBe(2);

        // The circuit's own context was never used, so nothing piled up in it.
        circuitContext.ChangeTracker.Entries().ShouldBeEmpty();
    }

    // The same thing from a real Blazor component: Blazor's own renderer runs the component's lifecycle
    // and fills its [Inject] properties from one long-lived scope, as a circuit does, and the component
    // fires two sends at once from OnInitializedAsync, as a page loading two things does. No browser and
    // no SignalR transport are involved; Warp touches neither.
    [TimedFact]
    public async Task BlazorComponent_TwoConcurrentSendsWhileInitializing_EachCommitsOnItsOwnContext()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var barrier = new BarrierSignal();
        await using var provider = BuildProvider(barrier);
        await using var circuit = provider.CreateAsyncScope();
        var circuitContext = circuit.ServiceProvider.GetRequiredService<TestContext>();
        await using var renderer = new HtmlRenderer(circuit.ServiceProvider, circuit.ServiceProvider.GetRequiredService<ILoggerFactory>());

        var rendering = renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent<TwoSendsPage>();
            await root.QuiescenceTask;

            return root.ToHtmlString();
        });

        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the first handler never started");
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("the second handler never started");
        barrier.CanFinish.Release(2);

        var html = await rendering.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // The component renders how many distinct contexts its two sends ran on.
        html.ShouldContain("contexts:2");

        await using var assertCtx = _fixture.CreateContext();
        (await assertCtx.TestLogs.CountAsync(ct)).ShouldBe(2);
        circuitContext.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private ServiceProvider BuildProvider(BarrierSignal barrier)
    {
        using var probe = _fixture.CreateContext();
        var connectionString = probe.Database.GetConnectionString()!;
        var isPostgres = probe.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var isSqlite = probe.Database.IsSqlite();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(barrier);
        services.AddDbContext<TestContext>(options =>
        {
            if (isPostgres)
            {
                options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
            }
            else if (isSqlite)
            {
                options.UseSqlite(connectionString);
            }
            else
            {
                options.UseSqlServer(connectionString);
            }
        });
        services.AddWarp<TestContext>(opt => opt.Mediator.ScopePerSend = true);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    // Written in C# rather than .razor so the test project needs no Razor compilation.
    public sealed class TwoSendsPage : ComponentBase
    {
        private int _distinctContexts;

        [Inject]
        public IMediator Mediator { get; set; } = null!;

        protected override async Task OnInitializedAsync()
        {
            var results = await Task.WhenAll(
                Mediator.Send(new CircuitWriteRequest()),
                Mediator.Send(new CircuitWriteRequest()));

            _distinctContexts = results.Select(x => x.Context).Distinct(ReferenceEqualityComparer.Instance).Count();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"contexts:{_distinctContexts}");
    }

    public sealed record CircuitWriteResult(object Context, Guid JobId);

    public sealed class CircuitWriteRequest : IRequest<CircuitWriteResult>;

    // Resolves when it runs, not in the constructor: the source generator registers this handler in the
    // shared GeneratedMediator, which resolves every handler at construction in hosts without these services.
    public sealed class CircuitWriteHandler(IServiceProvider services) : IRequestHandler<CircuitWriteRequest, CircuitWriteResult>
    {
        public async Task<CircuitWriteResult> HandleAsync(CircuitWriteRequest request, CancellationToken cancellationToken)
        {
            var db = services.GetRequiredService<TestContext>();
            var publisher = services.GetRequiredService<IPublisher>();
            var barrier = services.GetRequiredService<BarrierSignal>();

            db.TestLogs.Add(new TestLog { ProcessedTime = DateTime.UtcNow });
            var jobId = await publisher.Enqueue(new UnitRequest());

            barrier.Running.Release();
            await barrier.CanFinish.WaitAsync(cancellationToken);

            // One save on the handler's own context: the business row and the staged job together.
            await db.SaveChangesAsync(cancellationToken);

            return new CircuitWriteResult(db, jobId);
        }
    }
}
