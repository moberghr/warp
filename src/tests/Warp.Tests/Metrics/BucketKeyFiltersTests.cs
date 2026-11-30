using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Metrics;

/// <summary>
/// NoDb coverage for <see cref="BucketKeyFilters"/>, the SQL LIKE pre-filters on time-bucketed metric keys
/// (§8.30). The patterns are pinned exactly: the readers' SQL depends on them. The expression builders run
/// on the EF Core in-memory provider, which evaluates <c>EF.Functions.Like</c> itself.
/// </summary>
[Trait("Category", "NoDb")]
public class BucketKeyFiltersTests
{
    private static readonly string[] Keys =
    [
        "stats:succeeded",
        "qwait:h1:count",
        "stats:succeeded:2026-11-30-10",
        "jobstat:type:X:hist:succeeded:m5:2026-11-30-10-05",
        "jobstat:type:X:hist:succeeded:h1:2026-11-30-10",
        "jobstat:type:X:hist:succeeded:d1:2026-11-30",
    ];

    [TimedFact]
    public void AnyBucketKey_MatchesEachTierAnchoredAtTheEndOfTheKey()
    {
        BucketKeyFilters.AnyBucketKey.ShouldBe(
        [
            "%:m5:____-__-__-__-__",
            "%:h1:____-__-__-__",
            "%:d1:____-__-__",
            "%:____-__-__-__",
        ]);
    }

    [TimedFact]
    public void ForWindow_FewerDaysThanTheCap_ReturnsThreePatternsPerDay()
    {
        var patterns = BucketKeyFilters.ForWindow(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), maxDays: 14);

        patterns.ShouldBe(
        [
            "%:2026-11-29-__",
            "%:2026-11-29-__-__",
            "%:d1:2026-11-29",
            "%:2026-11-30-__",
            "%:2026-11-30-__-__",
            "%:d1:2026-11-30",
        ]);
    }

    [TimedFact]
    public void ForWindow_ExactlyTheCap_StillReturnsPerDayPatterns()
    {
        var patterns = BucketKeyFilters.ForWindow(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), maxDays: 2);

        patterns.Length.ShouldBe(6);
    }

    [TimedFact]
    public void ForWindow_MoreDaysThanTheCap_ReturnsTheAnyBucketPatterns()
    {
        var patterns = BucketKeyFilters.ForWindow(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc), maxDays: 2);

        patterns.ShouldBe(BucketKeyFilters.AnyBucketKey);
    }

    [TimedFact]
    public void WithoutBucketKeys_MixedKeys_KeepsOnlyTheNonBucketKeys()
    {
        using var ctx = SeedKeys();

        var kept = BucketKeyFilters.WithoutBucketKeys(ctx.Set<Statistic>(), x => x.Key)
            .Select(x => x.Key)
            .ToList();

        kept.Order(StringComparer.Ordinal).ShouldBe(["qwait:h1:count", "stats:succeeded"]);
    }

    [TimedFact]
    public void WhereKeyLikeAny_TwoPatterns_KeepsKeysMatchingEither()
    {
        using var ctx = SeedKeys();

        var kept = BucketKeyFilters.WhereKeyLikeAny(ctx.Set<Statistic>(), x => x.Key, ["%:m5:%", "%:d1:%"])
            .Select(x => x.Key)
            .ToList();

        kept.Order(StringComparer.Ordinal).ShouldBe(["jobstat:type:X:hist:succeeded:d1:2026-11-30", "jobstat:type:X:hist:succeeded:m5:2026-11-30-10-05"]);
    }

    private static TestContext SeedKeys()
    {
        var ctx = new TestContext(
            new DbContextOptionsBuilder<TestContext>()
                .UseInMemoryDatabase($"bucket-keys-{Guid.NewGuid():N}")
                .Options,
            schema: null);
        ctx.Set<Statistic>().AddRange(Keys.Select(x => new Statistic { Key = x, Value = 1 }));
        ctx.SaveChanges();
        ctx.ChangeTracker.Clear();

        return ctx;
    }
}
