using Shouldly;
using Warp.Core.Enums;
using Warp.FaultSuite.Ledger;
using Warp.Tests.TestData;

namespace Warp.Tests.FaultSuite;

// The fault suite's parent rules (L11, L12), against trees staged by hand: one good message and one good batch with
// a released continuation pass; each test breaks one thing and asserts the rule that names it.
[Trait("Category", "NoDb")]
public sealed class ParentLedgerTests
{
    private const string First = "FirstHandler, Suite";
    private const string Second = "SecondHandler, Suite";

    private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

    private readonly Guid _message = Guid.NewGuid();
    private readonly Guid _batch = Guid.NewGuid();
    private readonly Guid _continuation = Guid.NewGuid();

    [TimedFact]
    public void Evaluate_GoodTrees_Pass()
    {
        var (parents, rows, logs) = Good();

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        violations.ShouldBeEmpty();
    }

    [TimedFact]
    public void Evaluate_MessageRoutedTwiceToOneHandler_FailsL12()
    {
        var (parents, rows, logs) = Good();
        rows.Add(Child(_message, State.Completed, First));
        parents[0] = parents[0] with { JobChildren = 3 };

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldBe(["L12"]);
    }

    [TimedFact]
    public void Evaluate_MessageRoutedToAnUnexpectedHandlerInsteadOfOne_FailsL12()
    {
        var (parents, rows, logs) = Good();
        rows.RemoveAll(x => string.Equals(x.HandlerType, Second, StringComparison.Ordinal));
        rows.Add(Child(_message, State.Completed, "OtherHandler, Suite"));

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldBe(["L12"]);
    }

    [TimedFact]
    public void Evaluate_MessageWithTwoRoutedRows_FailsL12()
    {
        var (parents, rows, logs) = Good();
        logs.Add(new LogRow(_message, ParentLedger.Routed, T0.AddSeconds(5), null));

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldBe(["L12"]);
    }

    [TimedFact]
    public void Evaluate_ParentEndedWhileAChildRuns_FailsL11()
    {
        var (parents, rows, logs) = Good();
        var item = rows.First(x => x.ParentJobId == _batch && x.Kind == JobKind.Job);
        rows[rows.IndexOf(item)] = item with { State = State.Processing };

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldContain("L11");
    }

    [TimedFact]
    public void Evaluate_ContinuationStillAwaitingUnderACompletedBatch_FailsL11()
    {
        var (parents, rows, logs) = Good();
        var continuation = rows.Single(x => x.Id == _continuation);
        rows[rows.IndexOf(continuation)] = continuation with { State = State.Awaiting };

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldBe(["L11"]);
    }

    [TimedFact]
    public void Evaluate_ContinuationReleasedUnderAFailedBatch_FailsL11()
    {
        var (parents, rows, logs) = Good();
        var batch = rows.Single(x => x.Id == _batch);
        rows[rows.IndexOf(batch)] = batch with { State = State.Failed };
        var item = rows.First(x => x.ParentJobId == _batch && x.Kind == JobKind.Job);
        rows[rows.IndexOf(item)] = item with { State = State.Failed };
        parents[1] = parents[1] with { ExpectedState = State.Failed };

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldBe(["L11"]);
    }

    [TimedFact]
    public void Evaluate_ParentRowLeftWithARunId_FailsL11()
    {
        var (parents, rows, logs) = Good();
        var message = rows.Single(x => x.Id == _message);
        rows[rows.IndexOf(message)] = message with { RunId = Guid.NewGuid() };

        var violations = ParentLedger.Evaluate(parents, rows, logs);

        Codes(violations).ShouldBe(["L11"]);
    }

    private static string[] Codes(IReadOnlyList<LedgerViolation> violations) =>
        [.. violations.Select(x => x.Invariant).Distinct(StringComparer.Ordinal)];

    private static TreeRow Row(Guid id, Guid? parent, JobKind kind, State state, string? handler = null, ContinuationOptions? options = null) =>
        new(id, parent, kind, state, handler, options, null, null, CancellationMode.None, null);

    private static TreeRow Child(Guid parent, State state, string? handler = null) =>
        Row(Guid.NewGuid(), parent, JobKind.Job, state, handler);

    private (List<ExpectedParent> Parents, List<TreeRow> Rows, List<LogRow> Logs) Good()
    {
        List<ExpectedParent> parents =
        [
            new ExpectedParent(_message, JobKind.Message, State.Completed, JobChildren: 2, Handlers: new HashSet<string>(["FirstHandler", "SecondHandler"], StringComparer.Ordinal)),
            new ExpectedParent(_batch, JobKind.Batch, State.Completed, JobChildren: 2, BatchChildren: 1),
            new ExpectedParent(_continuation, JobKind.Batch, State.Completed, JobChildren: 1),
        ];
        List<TreeRow> rows =
        [
            Row(_message, null, JobKind.Message, State.Completed),
            Child(_message, State.Completed, First),
            Child(_message, State.Completed, Second),
            Row(_batch, null, JobKind.Batch, State.Completed),
            Child(_batch, State.Completed),
            Child(_batch, State.Completed),
            Row(_continuation, _batch, JobKind.Batch, State.Completed, options: ContinuationOptions.OnlyOnSucceeded),
            Child(_continuation, State.Completed),
        ];
        List<LogRow> logs = [new LogRow(_message, ParentLedger.Routed, T0, null)];

        return (parents, rows, logs);
    }
}
