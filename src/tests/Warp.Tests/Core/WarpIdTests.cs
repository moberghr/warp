using System.Collections.Concurrent;
using Shouldly;
using Warp.Core.Data;
using Warp.Core.Entities;

namespace Warp.Tests.Core;

/// <summary>
/// The ids Warp writes in volume (<see cref="WarpId"/>) keep <see cref="Guid.CreateVersion7()"/>'s layout while
/// taking their random bytes from a per-thread block, and a job only generates one when its id is read unset.
/// </summary>
[Trait("Category", "NoDb")]
public class WarpIdTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 2, 10, 15, 30, 123, TimeSpan.Zero);

    [TimedFact]
    public void Next_AnInstant_HasCreateVersion7sTimestampVersionAndVariant()
    {
        // Act
        var id = WarpId.Next(At);

        // Assert — the first 48 bits (12 hex digits) are the Unix milliseconds, as CreateVersion7 writes them.
        var reference = Guid.CreateVersion7(At);
        id.ToString()[..13].ShouldBe(reference.ToString()[..13]);
        id.Version.ShouldBe(7);
        (id.Variant & 0xC).ShouldBe(0x8);
    }

    [TimedFact]
    public void Next_ALaterMillisecond_SortsAfterAsPostgreSqlComparesUuids()
    {
        // PostgreSQL compares a uuid byte by byte in its text order: a later id must sort after an earlier one.
        var earlier = WarpId.Next(At);

        // Act
        var later = WarpId.Next(At.AddMilliseconds(1));

        // Assert
        string.CompareOrdinal(later.ToString(), earlier.ToString()).ShouldBeGreaterThan(0);
    }

    [TimedFact]
    public void Next_ManyIdsOnManyThreads_AreAllDistinctAndVersion7()
    {
        // Enough per thread to refill each thread's random block many times over, on several threads at once.
        const int threads = 8;
        const int perThread = 5_000;
        var ids = new ConcurrentBag<Guid>();

        // Act
        Parallel.For(0, threads, _ =>
        {
            for (var i = 0; i < perThread; i++)
            {
                ids.Add(WarpId.Next(At));
            }
        });

        // Assert
        ids.Distinct().Count().ShouldBe(threads * perThread);
        ids.ShouldAllBe(x => x.Version == 7);
    }

    [TimedFact]
    public void JobId_ReadBeforeItIsSet_IsGeneratedOnceAndKept()
    {
        var job = new Job();

        // Act
        var first = job.Id;
        var second = job.Id;

        // Assert
        first.ShouldNotBe(Guid.Empty);
        second.ShouldBe(first);
        first.Version.ShouldBe(7);
    }

    [TimedFact]
    public void JobId_Set_ReturnsTheValueSet()
    {
        var id = Guid.NewGuid();

        // Act
        var job = new Job { Id = id };

        // Assert
        job.Id.ShouldBe(id);
    }
}
