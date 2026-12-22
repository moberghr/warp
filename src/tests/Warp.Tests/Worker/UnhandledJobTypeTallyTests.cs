using Shouldly;
using Warp.Core;
using Warp.Core.Enums;
using Warp.Worker;

namespace Warp.Tests.Worker;

// How the check counts the rows of its per-state reads (#558): each job once, and a count is exact only when every
// read of its kind came back unfilled.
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

    // Its jobs may lie beyond the full read's bound, though that read returned none of them. A full message read says
    // nothing about job types.
    [Fact]
    public void Tally_TypeOnlyInAnUnfilledReadBesideAFullReadOfItsKind_IsALowerBound()
    {
        var other = Row("Shop.Orders.Other, Shop.Orders");
        var message = Row("Shop.Orders.OrderPlaced, Shop.Orders");

        var stored = UnhandledJobTypeCheck.Tally(
            [
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [Row()], AtLeast: false),
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [other], AtLeast: true),
                new UnhandledJobTypeCheck.StateRead(JobKind.Message, [message], AtLeast: false),
            ],
            Drained,
            StringComparer.Ordinal);

        stored.Select(x => (x.Type, x.Count, x.AtLeast)).ShouldBe(
            [
                (Type, 1, true),
                ("Shop.Orders.Other, Shop.Orders", 1, true),
                ("Shop.Orders.OrderPlaced, Shop.Orders", 1, false),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public void Tally_EveryReadOfAKindUnfilled_CountsAreExact()
    {
        var stored = UnhandledJobTypeCheck.Tally(
            [
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [Row()], AtLeast: false),
                new UnhandledJobTypeCheck.StateRead(JobKind.Job, [Row()], AtLeast: false),
                new UnhandledJobTypeCheck.StateRead(JobKind.Message, [Row()], AtLeast: true),
            ],
            Drained,
            StringComparer.Ordinal);

        stored.Where(x => x.Kind == JobKind.Job).Select(x => (x.Type, x.Count, x.AtLeast)).ShouldBe([(Type, 2, false)]);
    }

    private static UnhandledJobTypeCheck.OldestRow Row(string type = Type) =>
        new()
        {
            Id = Guid.NewGuid(),
            Type = type,
            Queue = WarpQueues.Default,
        };
}
