using Shouldly;
using Warp.Core;
using Warp.Core.Enums;
using Warp.Worker;

namespace Warp.Tests.Worker;

// How the check counts the rows of its per-state reads (#558): each job once, its read's bound flag kept.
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
            Drained);

        stored.Select(x => (x.Type, x.Count, x.AtLeast)).ShouldBe([(Type, 2, true)]);
    }

    private static UnhandledJobTypeCheck.OldestRow Row() =>
        new()
        {
            Id = Guid.NewGuid(),
            Type = Type,
            Queue = WarpQueues.Default,
        };
}
