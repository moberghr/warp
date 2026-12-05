using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Bridging;

namespace Warp.Tests.Bridging;

// Registration-time validation of Core's listener and send: a misconfigured bridge fails when the host is built.
[Trait("Category", "NoDb")]
public sealed class BridgeRegistrationTests
{
    private const string Address = "memory://in";

    [TimedFact]
    public void AddBridgeListener_NoMapper_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Register(opt => opt.AddBridgeListener(InMemoryBridgeBroker.Kind, new BridgeListenerOptions(Address))));

        ex.Message.ShouldContain("needs a Mapper");
    }

    [TimedFact]
    public void AddBridgeListener_NoMessagesPerReceive_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Register(opt => opt.AddBridgeListener(
            InMemoryBridgeBroker.Kind,
            new BridgeListenerOptions(Address) { Mapper = BridgeMappers.OneType<BridgePurchaseEvent>(), MaxMessages = 0 })));

        ex.Message.ShouldContain("MaxMessages must be at least 1");
    }

    [TimedFact]
    public void AddBridgeListener_TwoListenersWithOneName_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Register(opt => opt
            .AddBridgeListener(InMemoryBridgeBroker.Kind, new BridgeListenerOptions("memory://a") { Name = "in", Mapper = BridgeMappers.OneType<BridgePurchaseEvent>() })
            .AddBridgeListener(InMemoryBridgeBroker.Kind, new BridgeListenerOptions("memory://b") { Name = "in", Mapper = BridgeMappers.OneType<BridgePurchaseEvent>() })));

        ex.Message.ShouldContain("'in'");
    }

    [TimedTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AddBridgeListener_ErrorDelayNotPositive_Throws(int milliseconds)
    {
        // Zero would retry a failing receive in a tight loop.
        var ex = Should.Throw<InvalidOperationException>(() => Register(opt => opt.AddBridgeListener(
            InMemoryBridgeBroker.Kind,
            new BridgeListenerOptions(Address) { Mapper = BridgeMappers.OneType<BridgePurchaseEvent>(), ErrorDelay = TimeSpan.FromMilliseconds(milliseconds) })));

        ex.Message.ShouldContain("ErrorDelay");
    }

    [TimedTheory]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public void AddWarp_BridgeRetentionNotPositive_Throws(bool received, int hours)
    {
        // A zero inbox retention would sweep the rows that recognise a redelivery.
        var services = new ServiceCollection();
        services.AddDbContext<RegistrationContext>(x => x.UseInMemoryDatabase("bridge-retention"));

        var ex = Should.Throw<InvalidOperationException>(() => services.AddWarp<RegistrationContext>(opt =>
        {
            if (received)
            {
                opt.ReceivedMessageRetention = TimeSpan.FromHours(hours);
            }
            else
            {
                opt.SentMessageRetention = TimeSpan.FromHours(hours);
            }
        }));

        ex.Message.ShouldContain(received ? "ReceivedMessageRetention" : "SentMessageRetention");
    }

    [TimedFact]
    public void AddBridgeSend_SameTypeTwice_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Register(opt =>
        {
            opt.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, "memory://out");
            opt.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, "memory://other");
        }));

        ex.Message.ShouldContain("already sent");
    }

    private static void Register(Action<IWarpBuilder<RegistrationContext>> configure)
    {
        var services = new ServiceCollection();
        services.AddDbContext<RegistrationContext>(x => x.UseInMemoryDatabase("bridge-registration"));
        services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, new InMemoryBridgeBroker());
        services.AddWarp<RegistrationContext>(configure);
    }

    public sealed class RegistrationContext(DbContextOptions<RegistrationContext> options) : DbContext(options);
}
