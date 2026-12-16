using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Admin;

[GenerateDatabaseTests]
public abstract class FailedJobTypeFilterTestsBase : IAsyncLifetime
{
    private const string NightlyShortName = "Reports.Jobs.NightlySummaryJob";

    private const string NightlyV1 = NightlyShortName + ", Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";

    private const string NightlyV2 = NightlyShortName + ", Reports, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null";

    private readonly IDatabaseFixture _fixture;

    protected FailedJobTypeFilterTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetFailedJobTypeCounts_ReturnsCorrectGroupings()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 5; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeA",
            });
        }

        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeB",
            });
        }

        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            Type = "TypeC",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetFailedJobTypeCounts();

        // Assert
        result.Count.ShouldBe(3);
        result[0].Type.ShouldBe("TypeA");
        result[0].Count.ShouldBe(5);
        result[1].Type.ShouldBe("TypeB");
        result[1].Count.ShouldBe(3);
        result[2].Type.ShouldBe("TypeC");
        result[2].Count.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetFailedJobTypeCounts_ExcludesNonFailedJobs()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeA",
            });
        }

        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Completed,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            Type = "TypeA",
        });
        ctx.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            Type = "TypeB",
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetFailedJobTypeCounts();

        // Assert
        result.Count.ShouldBe(1);
        result[0].Type.ShouldBe("TypeA");
        result[0].Count.ShouldBe(3);
    }

    [TimedFact]
    public async Task GetFailedJobsByType_ReturnsOnlyMatchingType()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 4; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeA",
            });
        }

        for (var i = 0; i < 2; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeB",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetFailedJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, "TypeA");

        // Assert
        result.TotalCount.ShouldBe(4);
        result.Items.Count.ShouldBe(4);
        result.Items.ShouldAllBe(j => j.Type == "TypeA");
    }

    [TimedFact]
    public async Task DeleteFailedJobsByType_DeletesAllMatchingJobs()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 5; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeA",
            });
        }

        for (var i = 0; i < 3; i++)
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = Guid.NewGuid(),
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeB",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.DeleteFailedJobsByType("TypeA");

        // Assert
        result.Succeeded.ShouldBe(5);

        var readCtx = _fixture.CreateContext();
        var remainingTypeA = await readCtx.Set<Job>()
            .Where(j => j.Type == "TypeA" && j.CurrentState == State.Failed)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        remainingTypeA.ShouldBe(0);

        var remainingTypeB = await readCtx.Set<Job>()
            .Where(j => j.Type == "TypeB" && j.CurrentState == State.Failed)
            .CountAsync(Xunit.TestContext.Current.CancellationToken);
        remainingTypeB.ShouldBe(3);
    }

    [TimedFact]
    public async Task RequeueFailedJobsByType_RequeuesAllMatchingJobs()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var typeAIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            typeAIds.Add(id);
            ctx.Set<Job>().Add(new Job
            {
                Id = id,
                Kind = JobKind.Job,
                CurrentState = State.Failed,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow,
                Queue = "default",
                Type = "TypeA",
            });
        }

        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.RequeueFailedJobsByType("TypeA");

        // Assert
        result.Succeeded.ShouldBe(3);

        var readCtx = _fixture.CreateContext();
        foreach (var id in typeAIds)
        {
            var job = await readCtx.Set<Job>().FindAsync([id], Xunit.TestContext.Current.CancellationToken);
            job.ShouldNotBeNull();
            job.CurrentState.ShouldBe(State.Enqueued);
        }
    }

    [TimedFact]
    public async Task RequeueFailedJobsByType_MoreThanOneRound_RequeuesOldestRoundFirst()
    {
        // Arrange: one round is 1000 jobs, so 1001 forces a second round. The newest job is
        // inserted first AND carries the earliest ScheduleTime, so neither physical row order nor
        // a ScheduleTime-ordered index scan can put it in the second round by accident.
        var baseTime = DateTime.UtcNow;
        var newestId = Guid.NewGuid();

        var ctx = _fixture.CreateContext();
        var newest = FailedJobCreatedAt(newestId, baseTime);
        newest.ScheduleTime = baseTime.AddDays(-1);
        ctx.Set<Job>().Add(newest);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var olderCtx = _fixture.CreateContext();
        for (var i = 1; i <= 1000; i++)
        {
            olderCtx.Set<Job>().Add(FailedJobCreatedAt(Guid.NewGuid(), baseTime.AddMinutes(-i)));
        }

        await olderCtx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = Warp.Tests.Helpers.TestTasks.CreateJobCommandService(_fixture.CreateContext());
        var result = await svc.RequeueFailedJobsByType("OrderedType");

        // Assert: the 1000 older jobs were requeued in the first round, so all of them are
        // scheduled strictly before the newest job, which went in the second round.
        result.Succeeded.ShouldBe(1001);

        var readCtx = _fixture.CreateContext();
        var newestScheduleTime = await readCtx.Set<Job>()
            .Where(x => x.Id == newestId)
            .Select(x => x.ScheduleTime)
            .SingleAsync(Xunit.TestContext.Current.CancellationToken);
        var latestOlderScheduleTime = await readCtx.Set<Job>()
            .Where(x => x.Type == "OrderedType")
            .Where(x => x.Id != newestId)
            .MaxAsync(x => x.ScheduleTime, Xunit.TestContext.Current.CancellationToken);

        latestOlderScheduleTime.ShouldBeLessThan(newestScheduleTime);
    }

    [TimedFact]
    public async Task GetJobsByType_NoStateFilter_ReturnsAllStatesForThatType()
    {
        // #1: the clickable-type list spans every state, unlike GetFailedJobsByType.
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(TypedJob("SyncBooking", State.Completed));
        ctx.Set<Job>().Add(TypedJob("SyncBooking", State.Failed));
        ctx.Set<Job>().Add(TypedJob("SyncBooking", State.Processing));
        ctx.Set<Job>().Add(TypedJob("OtherJob", State.Completed));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, "SyncBooking", null);

        result.TotalCount.ShouldBe(3);
        result.Items.ShouldAllBe(j => j.Type == "SyncBooking");
    }

    [TimedFact]
    public async Task GetJobsByType_WithStateFilter_ReturnsOnlyThatState()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().Add(TypedJob("SyncBooking", State.Completed));
        ctx.Set<Job>().Add(TypedJob("SyncBooking", State.Failed));
        ctx.Set<Job>().Add(TypedJob("SyncBooking", State.Failed));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, "SyncBooking", State.Failed);

        result.TotalCount.ShouldBe(2);
        result.Items.ShouldAllBe(j => j.CurrentState == State.Failed);
    }

    // #478: an issue's culprit is the type without its assembly (WarpTelemetry.GetShortTypeName), while the job row
    // stores the assembly-qualified name. The lookup by that short name finds the rows in every state.
    [TimedFact]
    public async Task GetJobsByType_ShortTypeName_FindsAssemblyQualifiedJobsInEveryState()
    {
        var states = Enum.GetValues<State>();
        var ctx = _fixture.CreateContext();
        var expected = new List<Guid>();
        foreach (var state in states)
        {
            var job = TypedJob(NightlyV1, state);
            expected.Add(job.Id);
            ctx.Set<Job>().Add(job);
        }

        var otherVersion = TypedJob(NightlyV2, State.Completed);
        expected.Add(otherVersion.Id);
        ctx.Set<Job>().Add(otherVersion);
        ctx.Set<Job>().AddRange(NightlyLookAlikes().Select(x => TypedJob(x, State.Completed)));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, NightlyShortName, null);

        result.TotalCount.ShouldBe(expected.Count);
        result.Items.Select(x => x.Id).ShouldBe(expected, ignoreOrder: true);
        result.Items.Select(x => x.CurrentState).Distinct().ShouldBe(states, ignoreOrder: true);
    }

    // The count, the page count and the pages are one query: they agree for a short name as for a full one.
    [TimedFact]
    public async Task GetJobsByType_ShortTypeNamePaged_CountAndPagesAgree()
    {
        var ctx = _fixture.CreateContext();
        var expected = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var job = TypedJob(i % 2 == 0 ? NightlyV1 : NightlyV2, i == 0 ? State.Deleted : State.Failed);
            expected.Add(job.Id);
            ctx.Set<Job>().Add(job);
        }

        ctx.Set<Job>().AddRange(NightlyLookAlikes().Select(x => TypedJob(x, State.Failed)));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var first = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 2 }, NightlyShortName, null);
        var second = await svc.GetJobsByType(new BaseListRequest { Page = 1, PageSize = 2 }, NightlyShortName, null);
        var third = await svc.GetJobsByType(new BaseListRequest { Page = 2, PageSize = 2 }, NightlyShortName, null);
        var deleted = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 2 }, NightlyShortName, State.Deleted);

        first.TotalCount.ShouldBe(5);
        first.PageCount.ShouldBe(3);
        third.Items.Count.ShouldBe(1);
        first.Items.Concat(second.Items).Concat(third.Items).Select(x => x.Id).ShouldBe(expected, ignoreOrder: true);
        deleted.TotalCount.ShouldBe(1);
        deleted.Items.Select(x => x.Id).ShouldBe([expected[0]]);
    }

    // A name that carries its assembly is matched as before: exactly, or in any version with AnyVersion.
    [TimedFact]
    public async Task GetJobsByType_AssemblyQualifiedName_MatchesExactlyUnlessAnyVersion()
    {
        var v1 = TypedJob(NightlyV1, State.Completed);
        var v2 = TypedJob(NightlyV2, State.Completed);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(v1, v2);
        ctx.Set<Job>().AddRange(NightlyLookAlikes().Select(x => TypedJob(x, State.Completed)));
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var exact = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, NightlyV1, null);
        var anyVersion = await svc.GetJobsByType(
            new BaseListRequest { Page = 0, PageSize = 100 },
            new JobListFilter { Type = NightlyShortName + ", Reports", AnyVersion = true });
        var unversioned = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, NightlyShortName + ", Reports", null);

        exact.Items.Select(x => x.Id).ShouldBe([v1.Id]);
        exact.TotalCount.ShouldBe(1);
        anyVersion.Items.Select(x => x.Id).ShouldBe([v1.Id, v2.Id], ignoreOrder: true);
        unversioned.TotalCount.ShouldBe(0);
    }

    // The short name is a literal: `_`, `%`, `[` and the escape character in it match only themselves. A generic
    // job's culprit is cut inside its first type argument, which is where the brackets come from.
    [TimedTheory]
    [InlineData("Shop_Jobs.Send%Mail", "Shop_Jobs.Send%Mail, Shop, Version=1.0.0.0", "ShopXJobs.SendAnyMail, Shop, Version=1.0.0.0")]
    [InlineData("Shop.Wrap`1[[Shop.Send", "Shop.Wrap`1[[Shop.Send, Shop, Version=1.0.0.0]], Shop, Version=1.0.0.0", "Shop.Wrap`1[[Shop.SendLater, Shop, Version=1.0.0.0]], Shop, Version=1.0.0.0")]
    [InlineData("Shop.Outer\\+Odd", "Shop.Outer\\+Odd, Shop, Version=1.0.0.0", "Shop.Outer+Odd, Shop, Version=1.0.0.0")]
    public async Task GetJobsByType_ShortTypeNameWithLikeMetacharacters_IsMatchedLiterally(string shortName, string stored, string lookAlike)
    {
        var match = TypedJob(stored, State.Failed);
        var other = TypedJob(lookAlike, State.Failed);
        var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(match, other);
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var svc = new JobQueryService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var result = await svc.GetJobsByType(new BaseListRequest { Page = 0, PageSize = 100 }, shortName, null);

        result.TotalCount.ShouldBe(1);
        result.Items.Select(x => x.Id).ShouldBe([match.Id]);
    }

    // Types that share text with the short name and are other types: a longer name, a nested type, a generic one,
    // the same name in another namespace, and the name as a generic argument.
    private static string[] NightlyLookAlikes() =>
    [
        NightlyShortName + "V2, Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        NightlyShortName + "+Step, Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        NightlyShortName + "`1[[System.Int32, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]], Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        "Legacy." + NightlyShortName + ", Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        "Reports.Wrap`1[[" + NightlyV1 + "]], Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        NightlyShortName + " , Reports",
    ];

    private static Job FailedJobCreatedAt(Guid id, DateTime createTime) =>
        new()
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = State.Failed,
            CreateTime = createTime,
            ScheduleTime = createTime,
            Queue = "default",
            Type = "OrderedType",
        };

    private static Job TypedJob(string type, State state) =>
        new()
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = state,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
            Queue = "default",
            Type = type,
        };
}
