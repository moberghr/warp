using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Topology;

/// <summary>
/// The job list narrowed to one topology edge (§8.35): <c>GetJobsByType(request, JobListFilter)</c> matches the
/// publishing job (SpawnedByJobId) or the parent (ParentJobId) by type or handler, the handler, and a CreateTime
/// window. Both providers.
/// </summary>
[GenerateDatabaseTests]
public abstract class JobListEdgeFilterTestsBase : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected JobListEdgeFilterTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task GetJobsByType_SpawnedByTypeAndWindow_OnlyThatEdgesJobsInTheWindow()
    {
        var placeOrder = NewJob("Shop.PlaceOrder", Now.AddMinutes(-30));
        var refund = NewJob("Shop.Refund", Now.AddMinutes(-30));
        var fromOrder = NewJob("Shop.SendEmail", Now.AddMinutes(-20), spawnedBy: placeOrder.Id);
        var fromRefund = NewJob("Shop.SendEmail", Now.AddMinutes(-20), spawnedBy: refund.Id);
        var tooOld = NewJob("Shop.SendEmail", Now.AddHours(-3), spawnedBy: placeOrder.Id);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(placeOrder, refund, fromOrder, fromRefund, tooOld);
        await ctx.SaveChangesAsync(Ct);

        var result = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobsByType(
            new BaseListRequest { PageSize = 20 },
            new JobListFilter { Type = "Shop.SendEmail", SpawnedByType = "Shop.PlaceOrder", From = Now.AddHours(-1), To = Now });

        result.Items.Select(x => x.Id).ShouldBe([fromOrder.Id]);
    }

    [TimedFact]
    public async Task GetJobsByType_ParentTypeAndHandler_OnlyThatMessagesRoutedHandler()
    {
        var message = new Job { Kind = JobKind.Message, Type = "Shop.OrderPlaced", CurrentState = State.Completed, CreateTime = Now.AddMinutes(-10), ScheduleTime = Now.AddMinutes(-10), Queue = "default" };
        var billing = NewJob("Shop.OrderPlaced", Now.AddMinutes(-9), parent: message.Id, handler: "Shop.BillingHandler");
        var email = NewJob("Shop.OrderPlaced", Now.AddMinutes(-9), parent: message.Id, handler: "Shop.EmailHandler");
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(message, billing, email);
        await ctx.SaveChangesAsync(Ct);

        var result = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobsByType(
            new BaseListRequest { PageSize = 20 },
            new JobListFilter { Type = "Shop.OrderPlaced", ParentType = "Shop.OrderPlaced", Handler = "Shop.BillingHandler" });

        result.Items.Select(x => x.Id).ShouldBe([billing.Id]);
    }

    [TimedFact]
    public async Task GetJobsByType_SpawnedByHandler_MatchesThePublishersHandler()
    {
        var handlerRun = NewJob("Shop.OrderPlaced", Now.AddMinutes(-10), handler: "Shop.FulfilmentHandler");
        var otherRun = NewJob("Shop.OrderPlaced", Now.AddMinutes(-10), handler: "Shop.EmailHandler");
        var shipped = NewJob("Shop.Ship", Now.AddMinutes(-9), spawnedBy: handlerRun.Id);
        var notShipped = NewJob("Shop.Ship", Now.AddMinutes(-9), spawnedBy: otherRun.Id);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(handlerRun, otherRun, shipped, notShipped);
        await ctx.SaveChangesAsync(Ct);

        var result = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobsByType(
            new BaseListRequest { PageSize = 20 },
            new JobListFilter { Type = "Shop.Ship", SpawnedByHandler = "Shop.FulfilmentHandler" });

        result.Items.Select(x => x.Id).ShouldBe([shipped.Id]);
    }

    // The topology names types without the assembly version; with AnyVersion the list matches every version, generic
    // arguments included, and not a type whose name merely starts the same.
    [TimedFact]
    public async Task GetJobsByType_AnyVersion_MatchesEveryAssemblyVersion()
    {
        var v1 = NewJob("Shop.Send, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", Now.AddMinutes(-20));
        var v2 = NewJob("Shop.Send, Shop, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null", Now.AddMinutes(-10));
        var other = NewJob("Shop.SendLater, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", Now.AddMinutes(-10));
        var generic = NewJob("Shop.Wrap`1[[Shop.Send, Shop, Version=3.0.0.0, Culture=neutral, PublicKeyToken=null]], Shop, Version=3.0.0.0, Culture=neutral, PublicKeyToken=null", Now.AddMinutes(-5));
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(v1, v2, other, generic);
        await ctx.SaveChangesAsync(Ct);
        var service = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);

        var plain = await service.GetJobsByType(new BaseListRequest { PageSize = 20 }, new JobListFilter { Type = "Shop.Send, Shop", AnyVersion = true });
        var wrapped = await service.GetJobsByType(new BaseListRequest { PageSize = 20 }, new JobListFilter { Type = "Shop.Wrap`1[[Shop.Send, Shop]], Shop", AnyVersion = true });

        plain.Items.Select(x => x.Id).ShouldBe([v1.Id, v2.Id], ignoreOrder: true);
        wrapped.Items.Select(x => x.Id).ShouldBe([generic.Id]);
    }

    // An unnamed batch stores no Type: its children are found by a nameless batch parent.
    [TimedFact]
    public async Task GetJobsByType_ParentUnnamedBatch_OnlyChildrenOfANamelessBatch()
    {
        var unnamed = new Job { Kind = JobKind.Batch, Type = null, CurrentState = State.Completed, CreateTime = Now.AddMinutes(-10), ScheduleTime = Now.AddMinutes(-10), Queue = "default" };
        var named = new Job { Kind = JobKind.Batch, Type = "Nightly import", CurrentState = State.Completed, CreateTime = Now.AddMinutes(-10), ScheduleTime = Now.AddMinutes(-10), Queue = "default" };
        var inUnnamed = NewJob("Shop.ImportRow", Now.AddMinutes(-9), parent: unnamed.Id);
        var inNamed = NewJob("Shop.ImportRow", Now.AddMinutes(-9), parent: named.Id);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(unnamed, named, inUnnamed, inNamed);
        await ctx.SaveChangesAsync(Ct);

        var result = await new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System).GetJobsByType(
            new BaseListRequest { PageSize = 20 },
            new JobListFilter { Type = "Shop.ImportRow", ParentKind = JobKind.Batch, ParentUnnamed = true });

        result.Items.Select(x => x.Id).ShouldBe([inUnnamed.Id]);
    }

    private static Job NewJob(string type, DateTime createTime, Guid? spawnedBy = null, Guid? parent = null, string? handler = null) => new()
    {
        Kind = JobKind.Job,
        Type = type,
        CurrentState = State.Completed,
        CreateTime = createTime,
        ScheduleTime = createTime,
        Queue = "default",
        SpawnedByJobId = spawnedBy,
        ParentJobId = parent,
        HandlerType = handler,
    };
}
