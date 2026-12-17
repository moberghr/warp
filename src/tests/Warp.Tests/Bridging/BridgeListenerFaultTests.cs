using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Bridging;

// Broker faults through the in-memory broker and an in-memory SQLite database.
[Trait("Category", "NoDb")]
public sealed class BridgeListenerFaultTests : IAsyncLifetime
{
    private const string Address = "memory://in";

    private readonly InMemoryBridgeBroker _broker = new();
    private readonly FailingSaveInterceptor _saves = new();
    private SqliteConnection _connection = null!;
    private ServiceProvider _provider = null!;

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync(CT);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<HarnessContext>(o => o.UseSqlite(_connection).AddInterceptors(_saves));

        // A server runs the listener on its server context (§2.14); SQLite has no server-context provider, so the harness
        // hands it the SQLite context directly.
        services.AddScoped<IWarpServerContext>(sp => new TestServerContext(sp.GetRequiredService<HarnessContext>()));
        services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, _broker);
        services.AddSingleton<Warp.Core.Data.IDatabaseExceptionClassifier, FakeExceptionClassifier>();
        services.AddWarp<HarnessContext>(opt =>
        {
            opt.Schema = null;
            opt.UseInProcessLock();
            opt.AddBridgeListener(InMemoryBridgeBroker.Kind, new BridgeListenerOptions(Address) { Mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent") });
        });

        // The Warp context over the test's own SQLite context too: Warp's own context on SQLite would be a new EF
        // options shape, and EF throws past twenty cached internal service providers in the NoDb run (rule 2.14).
        services.AddScoped<IWarpContext>(sp => new TestWarpContext(sp.GetRequiredService<HarnessContext>()));

        _provider = services.BuildServiceProvider(validateScopes: true);

        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<HarnessContext>().Database.EnsureCreatedAsync(CT);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [TimedFact]
    public async Task PollOnceAsync_AcknowledgeEntryFails_KeepsTheJobAndReportsTheFailure()
    {
        AddPurchase();
        var second = AddPurchase();
        _broker.FailAcknowledge = x => string.Equals(x.MessageId, second, StringComparison.Ordinal)
            ? new BridgeAcknowledgeFailure(x.MessageId, "ReceiptHandleIsInvalid", "expired")
            : null;

        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 2, Duplicates: 0, Unmapped: 0, Failed: 0, AcknowledgeFailures: 1));
        (await CountAsync<Job>()).ShouldBe(2);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_AcknowledgeFails_CountsAFailedReceiveAndMarksTheListenerFailing()
    {
        // A listener whose deletes keep failing (no sqs:DeleteMessage) must not look healthy on the Bridges page.
        var id = AddPurchase();
        _broker.FailAcknowledge = x => new BridgeAcknowledgeFailure(x.MessageId, "AccessDenied", "not allowed");
        var listener = Listener();

        (await listener.PollOnceAsync(CT)).AcknowledgeFailures.ShouldBe(1);

        await using var scope = _provider.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<HarnessContext>();
        (await ctx.Set<Counter>().Select(x => x.Key).ToListAsync(CT)).ShouldContain(x => x.Contains(BridgeQueueKeys.ReceiveFailed, StringComparison.Ordinal));
        (await ctx.Set<Statistic>().AnyAsync(x => x.Key == BridgeListenerStats.LastError(listener.Name), CT)).ShouldBeTrue();
        (await ctx.Set<Statistic>().AnyAsync(x => x.Key == BridgeListenerStats.LastReceive(listener.Name), CT)).ShouldBeFalse();
        id.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task PollOnceAsync_AcknowledgeThrowsAfterCommit_KeepsTheJobs()
    {
        AddPurchase();
        _broker.AcknowledgeException = new InvalidOperationException("broker unavailable");

        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 1, Created: 1, Duplicates: 0, Unmapped: 0, Failed: 0, AcknowledgeFailures: 1));
        (await CountAsync<Job>()).ShouldBe(1);
        (await CountAsync<ReceivedMessage>()).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_ReceiveThrows_ThrowsAndCreatesNothing()
    {
        AddPurchase();
        _broker.ReceiveException = new InvalidOperationException("throttled");

        await Should.ThrowAsync<InvalidOperationException>(() => Listener().PollOnceAsync(CT));

        (await CountAsync<Job>()).ShouldBe(0);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_EmptyReceive_DoesNothing()
    {
        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(BridgePollOutcome.Empty);
    }

    [TimedFact]
    public async Task PollOnceAsync_MapperThrows_LeavesTheMessageAtTheBroker()
    {
        AddPurchase();
        var listener = CreateListenerWithMapper(new ThrowingMapper());

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Unmapped.ShouldBe(1);
        (await CountAsync<Job>()).ShouldBe(0);
        _broker.Count(Address).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_SaveFailsForAnotherReason_CountsAFailedReceiveAndCommitsTheRest()
    {
        AddPurchase("o-good");
        AddPurchase("o-bad");
        _saves.FailWhen = x => x.ChangeTracker.Entries<Job>().Any(y => y.State == EntityState.Added && y.Entity.Message!.Contains("o-bad", StringComparison.Ordinal));

        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(new BridgePollOutcome(Received: 2, Created: 1, Duplicates: 0, Unmapped: 0, Failed: 1, AcknowledgeFailures: 0));
        _broker.Count(Address).ShouldBe(1);
        await using var scope = _provider.CreateAsyncScope();
        var counters = await scope.ServiceProvider.GetRequiredService<HarnessContext>().Set<Counter>().Select(x => x.Key).ToListAsync(CT);
        counters.ShouldContain(x => x.Contains(BridgeQueueKeys.ReceiveFailed, StringComparison.Ordinal), "the Bridges page reads failed saves as failed receives");
        var listenerName = Listener().Name;
        var gauges = scope.ServiceProvider.GetRequiredService<HarnessContext>().Set<Statistic>();
        (await gauges.AnyAsync(x => x.Key == BridgeListenerStats.LastError(listenerName), CT)).ShouldBeTrue("a failed save marks the listener failing");
        (await gauges.AnyAsync(x => x.Key == BridgeListenerStats.LastReceive(listenerName), CT)).ShouldBeFalse();
    }

    private BridgeListenerService<HarnessContext> Listener() =>
        _provider.GetServices<WarpBackgroundService>()
            .OfType<BridgeListenerService<HarnessContext>>()
            .Single();

    [TimedFact]
    public async Task PollOnceAsync_StagingThrowsWithTheBodyInItsMessage_LogsNoneOfTheMessage()
    {
        // The exception a host's Enqueue delegate throws may quote the body; the service log shows what is logged (§1.2).
        AddPurchase("secret-4111");
        var logger = new CapturingLogger();
        var listener = CreateListenerWithMapper(new BodyQuotingEnqueueMapper(), logger);

        var outcome = await listener.PollOnceAsync(CT);

        outcome.Unmapped.ShouldBe(1);
        logger.Lines.ShouldNotBeEmpty();
        logger.Lines.ShouldAllBe(x => !x.Contains("secret-4111", StringComparison.Ordinal));
        logger.Lines.ShouldContain(x => x.Contains(nameof(FormatException), StringComparison.Ordinal));
    }

    private BridgeListenerService<HarnessContext> CreateListenerWithMapper(IBridgeMessageMapper mapper, Microsoft.Extensions.Logging.ILogger<BridgeListenerService<HarnessContext>>? logger = null) =>
        new(
            new BridgeListenerOptions(Address) { Mapper = mapper },
            _broker,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<Warp.Core.ErrorGrouping.IErrorOccurrenceRecorder>(),
            TimeProvider.System,
            new Warp.Core.WarpConfiguration(),
            _provider.GetRequiredService<Warp.Core.Events.ServerTaskSignals<HarnessContext>>(),
            _provider.GetRequiredService<Warp.Core.Notifications.IWarpNotificationTransport>(),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<BridgeListenerService<HarnessContext>>.Instance);

    private string AddPurchase(string orderId = "o-1") =>
        _broker.Add(Address, $"{{\"orderId\":\"{orderId}\"}}", new() { ["Type"] = "PurchaseEvent" });

    private async Task<int> CountAsync<T>()
        where T : class
    {
        await using var scope = _provider.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<HarnessContext>().Set<T>().CountAsync(CT);
    }

    public sealed class HarnessContext(DbContextOptions<HarnessContext> options) : DbContext(options);

    // Maps, but staging the job throws an exception whose message quotes the body.
    private sealed class BodyQuotingEnqueueMapper : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) =>
            BridgeMapResult.Mapped(message, "PurchaseEvent", (_, _) => throw new FormatException($"cannot read {message.Body}"));
    }

    // Records what a log provider would print: the formatted line and the exception's full text, as the service log does.
    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<BridgeListenerService<HarnessContext>>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{formatter(state, exception)} {exception}");
    }

    private sealed class ThrowingMapper : IBridgeMessageMapper
    {
        public BridgeMapResult Map(BridgeInboundMessage message) => throw new InvalidOperationException("bad mapper");
    }

    // Fails a save that is not a key clash (a full disk, a lost connection) when FailWhen says so.
    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        public Func<DbContext, bool>? FailWhen { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context && FailWhen?.Invoke(context) == true)
            {
                throw new DbUpdateException("the disk is full");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
