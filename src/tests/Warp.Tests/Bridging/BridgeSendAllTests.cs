using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Handlers;

namespace Warp.Tests.Bridging;

// AddBridgeSendAll<TMarker>: every job contract assignable to the host's marker is sent, each like an explicit
// AddBridgeSend<T> with its default type name, and the conflicts are refused at registration or at startup.
[Trait("Category", "NoDb")]
public class BridgeSendAllTests
{
    private const string Events = "memory://events";
    private const string Audit = "memory://audit";

    [TimedFact]
    public void SendAll_EveryMatchedType_IsSentWithItsDefaultName()
    {
        var services = Services(opt => opt.AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Events));

        var sends = Registrations(services);

        sends.Select(x => x.JobType).ShouldBe([typeof(BridgeOrderEvent), typeof(BridgeRefundEvent)], ignoreOrder: true);
        sends.ShouldAllBe(x => x.Address == Events && x.Marker == typeof(IBridgeTestEvent));
        sends.Single(x => x.JobType == typeof(BridgeOrderEvent)).Options.TypeAttributeValue.ShouldBe(nameof(BridgeOrderEvent));
        services.Count(x => x.ServiceType == typeof(IJobHandler<BridgeOrderEvent>)).ShouldBe(1);
        services.Count(x => x.ServiceType == typeof(IJobHandler<BridgeRefundEvent>)).ShouldBe(1);
    }

    [TimedFact]
    public void SendThenSendAll_TheExplicitSendWins()
    {
        var services = Services(opt => opt
            .AddBridgeSend<BridgeRefundEvent>(InMemoryBridgeBroker.Kind, Audit)
            .AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Events));

        AssertRefundGoesToAudit(services);
    }

    [TimedFact]
    public void SendAllThenSend_TheExplicitSendWins()
    {
        var services = Services(opt => opt
            .AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Events)
            .AddBridgeSend<BridgeRefundEvent>(InMemoryBridgeBroker.Kind, Audit));

        AssertRefundGoesToAudit(services);
    }

    [TimedFact]
    public void TwoMarkersMatchingOneType_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Services(opt => opt
            .AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Events)
            .AddBridgeSendAll<IBridgeAuditEvent>(InMemoryBridgeBroker.Kind, Audit)));

        ex.Message.ShouldContain(nameof(BridgeRefundEvent));
        ex.Message.ShouldContain(nameof(IBridgeTestEvent));
        ex.Message.ShouldContain(nameof(IBridgeAuditEvent));
    }

    [TimedFact]
    public void MarkerMatchingNoJobType_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Services(opt => opt.AddBridgeSendAll<IBridgeUnusedMarker>(InMemoryBridgeBroker.Kind, Events)));

        ex.Message.ShouldContain(nameof(IBridgeUnusedMarker));
    }

    [TimedFact]
    public void MatchedGenericType_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Services(opt => opt.AddBridgeSendAll<IBridgeGenericMarker>(InMemoryBridgeBroker.Kind, Events)));

        ex.Message.ShouldContain("BridgeGenericEvent");
        ex.Message.ShouldContain("generic");
    }

    [TimedFact]
    public void MatchedTypeWithALocalHandler_FailsTheStartupCheck()
    {
        var services = Services(opt => opt.AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Events));

        // A factory, not a handler class: the mediator generator would register a class for every test host.
        services.AddTransient<IJobHandler<BridgeOrderEvent>>(_ => throw new InvalidOperationException("never resolved"));

        Should.Throw<InvalidOperationException>(() => BridgeStartupCheck.Check(services)).Message.ShouldContain(nameof(BridgeOrderEvent));
    }

    [TimedFact]
    public void SendAll_EachMatchedType_IsASendTargetForTheTopology()
    {
        var services = Services(opt => opt.AddBridgeSendAll<IBridgeTestEvent>(InMemoryBridgeBroker.Kind, Events));
        services.AddKeyedSingleton<IBridgeBroker>(InMemoryBridgeBroker.Kind, new InMemoryBridgeBroker());
        using var provider = services.BuildServiceProvider();

        var endpoints = provider.GetServices<BridgeSendEndpoint>().ToList();

        endpoints.Select(x => x.JobType).ShouldBe([typeof(BridgeOrderEvent), typeof(BridgeRefundEvent)], ignoreOrder: true);
        endpoints.ShouldAllBe(x => x.Address == Events && x.Kind == InMemoryBridgeBroker.Kind);
    }

    [TimedFact]
    public void MatchedJobTypes_FindsImplementationsAndGenericDefinitionsOnly()
    {
        var matched = BridgeServiceConfiguration.MatchedJobTypes(
            typeof(IBridgeTestEvent),
            [typeof(BridgeOrderEvent), typeof(BridgeRefundEvent), typeof(BridgePurchaseEvent), typeof(BridgeGenericEvent<>)]);

        matched.ShouldBe([typeof(BridgeOrderEvent), typeof(BridgeRefundEvent)]);
        BridgeServiceConfiguration.MatchedJobTypes(typeof(IBridgeGenericMarker), [typeof(BridgeGenericEvent<>), typeof(BridgeOrderEvent)])
            .ShouldBe([typeof(BridgeGenericEvent<>)]);
    }

    private static void AssertRefundGoesToAudit(IServiceCollection services)
    {
        var sends = Registrations(services);
        var refund = sends.Single(x => x.JobType == typeof(BridgeRefundEvent));
        (refund.Address, refund.Marker).ShouldBe((Audit, (Type?)null));
        sends.Single(x => x.JobType == typeof(BridgeOrderEvent)).Address.ShouldBe(Events);
        services.Count(x => x.ServiceType == typeof(IJobHandler<BridgeRefundEvent>)).ShouldBe(1);
        services.Count(x => x.ServiceType == typeof(BridgeSendEndpoint)).ShouldBe(2);
    }

    private static List<BridgeSendRegistration> Registrations(IServiceCollection services) =>
        [.. services.Select(x => x.ImplementationInstance).OfType<BridgeSendRegistration>()];

    private static ServiceCollection Services(Action<IWarpBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddDbContext<BridgeSendHandlerTests.BridgeCheckContext>(x => x.UseInMemoryDatabase("bridge-send-all"));
        services.AddWarp<BridgeSendHandlerTests.BridgeCheckContext>(opt => configure(opt));

        return services;
    }
}
