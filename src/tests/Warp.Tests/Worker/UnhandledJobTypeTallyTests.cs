using Shouldly;
using Warp.Core;
using Warp.Core.Enums;
using Warp.Worker;

namespace Warp.Tests.Worker;

// How the check counts the rows of its per-state reads (#558): each job once, and a type is a lower bound when any
// read that returned one of its jobs was full.
[Trait("Category", "NoDb")]
public sealed class UnhandledJobTypeTallyTests
{
    private const string Type = "Shop.Orders.SendInvoice, Shop.Orders";

    private static readonly string[] Drained = [WarpQueues.Default];

    // The job moved from Enqueued to Processing between the two reads, so both returned it.
    [Fact]
    public void Tally_JobSeenByTwoStateReads_CountsItOnce()
    {
        var moved = Row();

        var stored = UnhandledJobTypeCheck.Tally(
            [
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [moved, Row()], AtLeast: true),
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [moved], AtLeast: false),
            ],
            Drained,
            StringComparer.Ordinal);

        stored.Select(x => (x.Type, x.Count, x.AtLeast)).ShouldBe([(Type, 2, true)]);
    }

    // Seen first in a read that was not full, then again in a full one: counted once, and still a lower bound, since
    // more jobs of the type may lie beyond the full read's bound.
    [Fact]
    public void Tally_JobSeenInAnUnfilledReadThenAgainInAFullOne_CountsItOnceAsALowerBound()
    {
        var moved = Row();

        var stored = UnhandledJobTypeCheck.Tally(
            [
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [moved], AtLeast: false),
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [moved], AtLeast: true),
            ],
            Drained,
            StringComparer.Ordinal);

        stored.Select(x => (x.Type, x.Count, x.AtLeast)).ShouldBe([(Type, 1, true)]);
    }

    private static UnhandledJobTypeCheck.OldestRow Row() =>
        new()
        {
            Id = Guid.NewGuid(),
            Type = Type,
            Queue = WarpQueues.Default,
        };
}
