using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Handlers;

namespace Warp.Tests.Bridging;

[Trait("Category", "NoDb")]
public class BridgeMapperTests
{
    private static readonly BridgeTypeAttributeMapper Mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("PurchaseEvent");

    [TimedFact]
    public void TypeAttribute_KnownType_Maps()
    {
        var result = Mapper.Map(Message("{\"orderId\":\"o-1\"}", ("Type", "PurchaseEvent")));

        result.IsMapped.ShouldBeTrue();
        result.TypeName.ShouldBe("PurchaseEvent");
    }

    [TimedFact]
    public void TypeAttribute_NoAttribute_IsUnmapped()
    {
        Mapper.Map(Message("{}")).Failure.ShouldBe("no 'Type' attribute");
    }

    [TimedFact]
    public void TypeAttribute_UnknownType_IsUnmapped()
    {
        Mapper.Map(Message("{}", ("Type", "Other"))).Failure.ShouldBe("unknown type 'Other'");
    }

    [TimedFact]
    public void TypeAttribute_BodyNotJson_IsUnmappedWithoutQuotingTheBody()
    {
        var result = Mapper.Map(Message("card 4111111111111111", ("Type", "PurchaseEvent")));

        result.IsMapped.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure.ShouldNotContain("4111");
    }

    [TimedFact]
    public void TypeAttribute_SameTypeNameTwice_Throws()
    {
        var mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>("A");

        Should.Throw<InvalidOperationException>(() => mapper.Map<BridgeOutboundCommand>("A"));
    }

    private static BridgeInboundMessage Message(string body, params (string Name, string Value)[] attributes) =>
        new("m-1", body, attributes.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));
}

[Trait("Category", "NoDb")]
public class BridgeWireNameTests
{
    [TimedFact]
    public void DefaultFor_PlainType_IsItsSimpleName()
    {
        BridgeTypeNames.DefaultFor(typeof(BridgePurchaseEvent)).ShouldBe(nameof(BridgePurchaseEvent));
    }

    [TimedFact]
    public void DefaultFor_GenericType_IsNone()
    {
        BridgeTypeNames.DefaultFor(typeof(BridgeEnvelope<BridgePurchaseEvent>)).ShouldBeNull();
    }

    [TimedFact]
    public void Map_WithoutAName_ReceivesWhatASendOfTheSameClassWrites()
    {
        var sent = new BridgeSendOptions(typeof(BridgePurchaseEvent));
        var mapper = BridgeMappers.TypeAttribute().Map<BridgePurchaseEvent>();

        var result = mapper.Map(new BridgeInboundMessage(
            "m-1",
            "{\"orderId\":\"o-1\"}",
            new Dictionary<string, string>(StringComparer.Ordinal) { [sent.TypeAttributeName] = sent.TypeAttributeValue! }));

        result.IsMapped.ShouldBeTrue();
        result.TypeName.ShouldBe(nameof(BridgePurchaseEvent));
    }

    [TimedFact]
    public void Map_WithoutANameForAGenericType_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(() => BridgeMappers.TypeAttribute().Map<BridgeEnvelope<BridgePurchaseEvent>>());

        ex.Message.ShouldContain("explicit type name");
    }

    [TimedFact]
    public void AddBridgeSend_GenericTypeWithoutAName_Throws()
    {
        var services = new ServiceCollection();
        services.AddDbContext<BridgeSendHandlerTests.BridgeCheckContext>(x => x.UseInMemoryDatabase("bridge-wire-name"));

        Should.Throw<InvalidOperationException>(() => services.AddWarp<BridgeSendHandlerTests.BridgeCheckContext>(opt =>
            opt.AddBridgeSend<BridgeEnvelope<BridgePurchaseEvent>>(InMemoryBridgeBroker.Kind, "memory://q")));
    }

    [TimedFact]
    public void AddBridgeSend_GenericTypeWithAName_Registers()
    {
        var services = new ServiceCollection();
        services.AddDbContext<BridgeSendHandlerTests.BridgeCheckContext>(x => x.UseInMemoryDatabase("bridge-wire-name"));

        services.AddWarp<BridgeSendHandlerTests.BridgeCheckContext>(opt =>
            opt.AddBridgeSend<BridgeEnvelope<BridgePurchaseEvent>>(InMemoryBridgeBroker.Kind, "memory://q", x => x.TypeAttributeValue = "PurchaseEnvelope"));

        services.Where(x => x.ImplementationInstance is BridgeSendRegistration)
            .Select(x => ((BridgeSendRegistration)x.ImplementationInstance!).Options.TypeAttributeValue)
            .ShouldBe(["PurchaseEnvelope"]);
    }
}

[Trait("Category", "NoDb")]
public class BridgeOneTypeMapperTests
{
    private static readonly BridgeSingleTypeMapper<BridgePurchaseEvent> Mapper = BridgeMappers.OneType<BridgePurchaseEvent>();

    [TimedFact]
    public void Map_AnyAttributes_MapsTheBody()
    {
        var result = Mapper.Map(new BridgeInboundMessage("m-1", "{\"orderId\":\"o-1\",\"amount\":12.5}", new Dictionary<string, string>(StringComparer.Ordinal) { ["Type"] = "Whatever" }));

        result.IsMapped.ShouldBeTrue();
        result.TypeName.ShouldBe(nameof(BridgePurchaseEvent));
    }

    [TimedFact]
    public void Map_BodyNotJson_IsUnmappedWithoutQuotingTheBody()
    {
        var result = Mapper.Map(new BridgeInboundMessage("m-1", "card 4111111111111111", new Dictionary<string, string>(StringComparer.Ordinal)));

        result.IsMapped.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure.ShouldNotContain("4111");
    }

    [TimedFact]
    public void Map_NullBody_IsUnmapped()
    {
        Mapper.Map(new BridgeInboundMessage("m-1", "null", new Dictionary<string, string>(StringComparer.Ordinal))).Failure.ShouldBe("body is null");
    }

    [TimedFact]
    public void JobTypes_IsTheOneType()
    {
        Mapper.JobTypes.ShouldBe([typeof(BridgePurchaseEvent)]);
    }

    [TimedFact]
    public void Receive_SetsAOneTypeMapper()
    {
        var options = new BridgeListenerOptions("memory://in");

        options.Receive<BridgePurchaseEvent>();

        options.Mapper.ShouldBeOfType<BridgeSingleTypeMapper<BridgePurchaseEvent>>().JobTypes.ShouldBe([typeof(BridgePurchaseEvent)]);
    }
}

[Trait("Category", "NoDb")]
public class BridgeInboxIdTests
{
    [TimedFact]
    public void Create_SameAddressAndKey_GivesTheSameVersion5Id()
    {
        var first = BridgeInboxId.Create("https://sqs/q", "m-1");

        var second = BridgeInboxId.Create("https://sqs/q", "m-1");

        second.ShouldBe(first);
        first.Version.ShouldBe(5);
        (first.Variant & 0b1100).ShouldBe(0b1000);
    }

    [TimedFact]
    public void Create_OtherAddress_GivesAnotherId()
    {
        BridgeInboxId.Create("https://sqs/a", "m-1").ShouldNotBe(BridgeInboxId.Create("https://sqs/b", "m-1"));
    }

    [TimedFact]
    public void Create_KnownInput_MatchesAnIndependentUuid5()
    {
        // Pins the algorithm: a change would re-key every inbox row and let in-flight redeliveries through.
        // Reference: Python's uuid.uuid5(UUID("6f0d6c7e-3f5b-4d55-9a0e-8f3c3b0b6a41"), "q\nk").
        BridgeInboxId.Create("q", "k").ShouldBe(new Guid("120a2388-3c36-578d-98f8-52a5b5c3fa62"));
    }
}

[Trait("Category", "NoDb")]
public class BridgeSendHandlerTests
{
    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task HandleAsync_SendFails_ThrowsSoWarpRetries()
    {
        var broker = new InMemoryBridgeBroker { SendException = new InvalidOperationException("throttled") };
        var jobContext = new JobContext { JobId = Guid.NewGuid() };
        var handler = new BridgeSendHandler<BridgeOutboundCommand>(broker, Registration(), jobContext, new BridgeSendRecorder(), TimeProvider.System);

        await Should.ThrowAsync<InvalidOperationException>(() => handler.HandleAsync(new BridgeOutboundCommand(), CT));

        // The target is recorded before the send, so a failed attempt still shows where it was going.
        jobContext.Metadata[BridgeMetadataKeys.TargetAddress].ShouldBe("memory://q");
    }

    [TimedFact]
    public async Task HandleAsync_NoActivity_SendsJobIdTypeAndTraceAndRecordsTheTarget()
    {
        var broker = new InMemoryBridgeBroker();
        var jobContext = new JobContext { JobId = Guid.NewGuid(), TraceId = Guid.NewGuid() };
        var handler = new BridgeSendHandler<BridgeOutboundCommand>(broker, Registration(), jobContext, new BridgeSendRecorder(), TimeProvider.System);

        await handler.HandleAsync(new BridgeOutboundCommand { OrderId = "o-1" }, CT);

        var (address, message) = broker.Sent.ShouldHaveSingleItem();
        address.ShouldBe("memory://q");
        message.Attributes["Type"].ShouldBe(nameof(BridgeOutboundCommand));
        message.Attributes[BridgeAttributeNames.WarpMessageId].ShouldBe(jobContext.JobId.ToString());
        message.Attributes[BridgeAttributeNames.TraceParent].ShouldStartWith($"00-{jobContext.TraceId:N}-");
        jobContext.Metadata[BridgeMetadataKeys.TargetKind].ShouldBe(InMemoryBridgeBroker.Kind);
        jobContext.Metadata[BridgeMetadataKeys.TargetMessageId].ShouldBe("sent-1");
    }

    [TimedFact]
    public async Task HandleAsync_Sent_RecordsTheListFieldsForTheFlusher()
    {
        var recorder = new BridgeSendRecorder();
        var jobContext = new JobContext { JobId = Guid.NewGuid() };
        var handler = new BridgeSendHandler<BridgeOutboundCommand>(new InMemoryBridgeBroker(), Registration(), jobContext, recorder, TimeProvider.System);

        await handler.HandleAsync(new BridgeOutboundCommand(), CT);

        recorder.Reader.TryRead(out var sample).ShouldBeTrue();
        (sample!.Succeeded, sample.JobId, sample.MessageId, sample.TypeName).ShouldBe((true, jobContext.JobId, "sent-1", nameof(BridgeOutboundCommand)));
    }

    [TimedFact]
    public void SentRow_MapsTheSampleWithoutPayload()
    {
        var at = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var jobId = Guid.NewGuid();
        var sample = new BridgeSendSample("sqs", "https://sqs.example/000000000000/orders", Succeeded: true, 7.4, at) { JobId = jobId, MessageId = "m-1", TypeName = new string('T', 300) };

        var row = BridgeSendStatsFlusher.SentRow(sample);

        row.QueueId.ShouldBe(BridgeQueueKeys.QueueId("sqs", "https://sqs.example/000000000000/orders"));
        (row.SentAt, row.JobId, row.MessageId, row.DurationMs).ShouldBe((at, jobId, "m-1", 7));
        row.TypeName!.Length.ShouldBe(256);
        row.Id.ShouldNotBe(Guid.Empty);
    }

    [TimedFact]
    public void Check_SentTypeWithALocalHandler_Throws()
    {
        var services = new ServiceCollection();
        services.AddDbContext<BridgeCheckContext>(x => x.UseInMemoryDatabase("bridge-check"));
        services.AddWarp<BridgeCheckContext>(opt => opt.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, "memory://q"));

        // A factory, not a handler class: the mediator generator would register a class for every test host.
        services.AddTransient<IJobHandler<BridgeOutboundCommand>>(_ => throw new InvalidOperationException("never resolved"));

        var ex = Should.Throw<InvalidOperationException>(() => BridgeStartupCheck.Check(services));

        ex.Message.ShouldContain(nameof(BridgeOutboundCommand));
    }

    [TimedFact]
    public void Check_SentTypeWithoutALocalHandler_Passes()
    {
        var services = new ServiceCollection();
        services.AddDbContext<BridgeCheckContext>(x => x.UseInMemoryDatabase("bridge-check"));
        services.AddWarp<BridgeCheckContext>(opt => opt.AddBridgeSend<BridgeOutboundCommand>(InMemoryBridgeBroker.Kind, "memory://q"));

        Should.NotThrow(() => BridgeStartupCheck.Check(services));
    }

    private static BridgeSendRegistration Registration() =>
        new(typeof(BridgeOutboundCommand), InMemoryBridgeBroker.Kind, "memory://q", new BridgeSendOptions(typeof(BridgeOutboundCommand)));

    public sealed class BridgeCheckContext(DbContextOptions<BridgeCheckContext> options) : DbContext(options);
}
