using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Data;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;

namespace Warp.Tests.Topology;

/// <summary>The pure parts of the topology read (§8.35): window resolution, the graph rules and the cache.</summary>
[Trait("Category", "NoDb")]
public class TopologyUnitTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 17, DateTimeKind.Utc);

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public void Resolve_Preset_EndsAtNowRoundedTo30Seconds()
    {
        var window = TopologyWindow.Resolve(new TopologyQuery { Range = "15m" }, Now, TimeSpan.FromDays(1));

        window.To.ShouldBe(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc));
        window.From.ShouldBe(window.To.AddMinutes(-15));
        window.RetentionClamped.ShouldBeFalse();
    }

    [TimedFact]
    public void Resolve_NoRangeOrDates_DefaultsToLastHour()
    {
        var window = TopologyWindow.Resolve(new TopologyQuery(), Now, TimeSpan.FromDays(1));

        (window.To - window.From).ShouldBe(TimeSpan.FromHours(1));
    }

    [TimedFact]
    public void Resolve_24hWithOneDayRetention_IsNotClamped()
    {
        TopologyWindow.Resolve(new TopologyQuery { Range = "24h" }, Now, TimeSpan.FromDays(1)).RetentionClamped.ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData("2h", null, null)]
    [InlineData("1h", "2026-11-29T10:00:00Z", "2026-11-29T11:00:00Z")]
    [InlineData(null, "2026-11-29T10:00:00Z", null)]
    [InlineData(null, "2026-11-29T11:00:00Z", "2026-11-29T10:00:00Z")]
    public void Resolve_InvalidQuery_Throws(string? range, string? from, string? to)
    {
        var query = new TopologyQuery
        {
            Range = range,
            From = from is null ? null : DateTime.Parse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
            To = to is null ? null : DateTime.Parse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
        };

        Should.Throw<TopologyQueryValidationException>(() => TopologyWindow.Resolve(query, Now, TimeSpan.FromDays(1)));
    }

    [TimedTheory]
    [InlineData("Shop.Jobs.SendInvoice, Shop, Version=1.0.0.0", "SendInvoice")]
    [InlineData("Shop.Jobs.Outer+Inner, Shop", "Inner")]
    [InlineData("Shop.Handler`1[[Shop.OrderPlaced, Shop]], Shop", "Handler")]
    [InlineData("PlainName", "PlainName")]
    public void ShortName_StripsNamespaceGenericsAndAssembly(string fullName, string expected)
    {
        TopologyGraphBuilder.ShortName(fullName).ShouldBe(expected);
    }

    [TimedFact]
    public void Percentile_NearestRank()
    {
        var values = Enumerable.Range(1, 100).Select(x => (double)x).ToList();

        TopologyGraphBuilder.Percentile(values, 0.50).ShouldBe(50);
        TopologyGraphBuilder.Percentile(values, 0.95).ShouldBe(95);
        TopologyGraphBuilder.Percentile([], 0.95).ShouldBeNull();
    }

    [TimedFact]
    public void Build_RoutedJobWithoutHandlerOnRow_IsNamedByType()
    {
        // A routed job always carries HandlerType (it is the routing decision, §8.14); a job without it is named by type.
        var message = Row(JobKind.Message, "Shop.OrderPlaced", parent: null);
        var job = Row(JobKind.Job, "Shop.OrderPlaced", parent: message.Id);

        var (nodes, _) = TopologyGraphBuilder.Build(new TopologyGraphInput { Jobs = [message, job] });

        nodes.Select(x => x.Id).ShouldBe(["external", "job:Shop.OrderPlaced", "message:Shop.OrderPlaced"], ignoreOrder: true);
    }

    [TimedFact]
    public void Build_ParentAgedOut_FallsBackToExternal()
    {
        var orphan = Row(JobKind.Job, "Shop.Ship", parent: Guid.NewGuid());

        var (_, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput { Jobs = [orphan] });

        edges.Single().Source.ShouldBe(TopologyNodeKinds.External);
    }

    [TimedFact]
    public void Build_UnfinishedJobs_CountAsInFlightNotInErrorRate()
    {
        var running = Row(JobKind.Job, "Shop.Ship", parent: null, state: State.Processing);
        var failed = Row(JobKind.Job, "Shop.Ship", parent: null, state: State.Failed);

        var (nodes, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput { Jobs = [running, failed] });

        var node = nodes.Single(x => string.Equals(x.Id, "job:Shop.Ship", StringComparison.Ordinal));
        node.Count.ShouldBe(2);
        node.InFlight.ShouldBe(1);
        node.ErrorRate.ShouldBe(1);
        edges.Single().InFlight.ShouldBe(1);
    }

    [TimedFact]
    public void Build_CallWithoutTrace_FromExternal()
    {
        var call = new TopologyAdapterCall(Guid.NewGuid(), "payments", "Charge", null, Now, AdapterCallOutcome.Success, 10, TraceId: null);

        var (_, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput { AdapterCalls = [call] });

        var edge = edges.Single();
        edge.Source.ShouldBe(TopologyNodeKinds.External);
        edge.Exact.ShouldBeFalse();
    }

    // No job of the trace was running at the call and the trace has no endpoint row: the trace's root job.
    [TimedFact]
    public void Build_CallOutsideEveryExecutionWithoutEndpoint_FromTraceRoot()
    {
        var trace = Guid.NewGuid();
        var root = Row(JobKind.Job, "Shop.Import", parent: null) with { TraceId = trace };
        var call = new TopologyAdapterCall(Guid.NewGuid(), "files", "Download", null, Now, AdapterCallOutcome.Failed, 10, trace.ToString("N"));

        var (_, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput { Jobs = [root], AdapterCalls = [call] });

        edges.Single(x => string.Equals(x.Target, "adapter:files.Download", StringComparison.Ordinal)).Source.ShouldBe("job:Shop.Import");
    }

    // A's request (POST /checkout) calls B's (POST /orders) on one trace, and B's publishes the job: the job belongs to
    // the latest request of the trace that had started by then, not the trace's first.
    [TimedFact]
    public void Build_RootJobInCrossServiceTrace_FromTheRequestThatPublishedIt()
    {
        var trace = Guid.NewGuid();
        var job = Row(JobKind.Job, "Shop.PlaceOrder", parent: null) with { TraceId = trace, CreateTime = Now.AddMilliseconds(-50) };
        var checkout = new TopologyEndpointCall(Guid.NewGuid(), trace, "POST", "checkout", "shop-web", Now, AdapterCallOutcome.Success, 500);
        var orders = new TopologyEndpointCall(Guid.NewGuid(), trace, "POST", "orders", "shop-api", Now.AddMilliseconds(-20), AdapterCallOutcome.Success, 100);

        var (_, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput
        {
            Jobs = [job],
            EndpointCallsByTrace = new Dictionary<Guid, IReadOnlyList<TopologyEndpointCall>> { [trace] = [checkout, orders] },
        });

        edges.Single().Source.ShouldBe("endpoint:POST orders");
    }

    // A type that both publishes another and is continued by it: two edges, each opening exactly its own jobs.
    [TimedFact]
    public void Build_PublishedAndContinuationBetweenSameTypes_TwoEdges()
    {
        var parent = Row(JobKind.Job, "Shop.A", parent: null);
        var published = Row(JobKind.Job, "Shop.B", parent: null) with { SpawnedByJobId = parent.Id };
        var continuation = Row(JobKind.Job, "Shop.B", parent: parent.Id);

        var (_, edges) = TopologyGraphBuilder.Build(new TopologyGraphInput { Jobs = [parent, published, continuation] });

        edges
            .Where(x => string.Equals(x.Target, "job:Shop.B", StringComparison.Ordinal))
            .Select(x => x.Kind)
            .ShouldBe([TopologyEdgeKinds.Continuation, TopologyEdgeKinds.Published], ignoreOrder: true);
    }

    // Deleted jobs are not executions: a folded node's rate is errors over finished, like any other node.
    [TimedFact]
    public void Fold_MergedRate_UsesFinishedNotCount()
    {
        var nodes = new List<TopologyNodeModel>
        {
            Node("job:A", TopologyNodeKinds.Job, 100),
            Node("job:B", TopologyNodeKinds.Job, 1) with { Errors = 1, Finished = 2, Count = 10 },
            Node("job:C", TopologyNodeKinds.Job, 1) with { Errors = 0, Finished = 2, Count = 10 },
        };

        var (folded, _, _) = TopologyPostProcess.Fold(nodes, [], maxNodes: 2);

        folded.Single(x => string.Equals(x.FullName, TopologyPostProcess.OtherName, StringComparison.Ordinal)).ErrorRate.ShouldBe(0.25);
    }

    // Five job nodes in one lane, cap 4: the two smallest fold into one {other}, and their edges merge into one.
    [TimedFact]
    public void Fold_MoreNodesThanCap_FoldsSmallestJobNodesPerLane()
    {
        var nodes = new List<TopologyNodeModel>
        {
            Node("external", TopologyNodeKinds.External, 15),
            Node("job:A", TopologyNodeKinds.Job, 10),
            Node("job:B", TopologyNodeKinds.Job, 3),
            Node("job:C", TopologyNodeKinds.Job, 1),
            Node("job:D", TopologyNodeKinds.Job, 1),
        };
        var edges = new List<TopologyEdgeModel>
        {
            Edge("external", "job:A", 10),
            Edge("external", "job:C", 1, errors: 1),
            Edge("external", "job:D", 1),
            Edge("job:A", "job:B", 3),
        };

        var (folded, foldedEdges, count) = TopologyPostProcess.Fold(nodes, edges, maxNodes: 4);

        count.ShouldBe(2);
        folded.Count.ShouldBe(4);
        var other = folded.Single(x => string.Equals(x.FullName, TopologyPostProcess.OtherName, StringComparison.Ordinal));
        other.Count.ShouldBe(2);
        var merged = foldedEdges.Single(x => string.Equals(x.Target, other.Id, StringComparison.Ordinal));
        merged.Count.ShouldBe(2);
        merged.Errors.ShouldBe(1);
        merged.P95Ms.ShouldBeNull();
        foldedEdges.ShouldContain(x => string.Equals(x.Target, "job:B", StringComparison.Ordinal) && x.Count == 3);
    }

    [TimedFact]
    public void Fold_UnderCap_LeavesGraphAlone()
    {
        var nodes = new List<TopologyNodeModel> { Node("job:A", TopologyNodeKinds.Job, 1) };

        TopologyPostProcess.Fold(nodes, [], maxNodes: 4).Folded.ShouldBe(0);
    }

    [TimedFact]
    public async Task Cache_ConcurrentIdenticalRequests_ShareOneRead()
    {
        var cache = new TopologyCache(new FakeTimeProvider(new DateTimeOffset(Now)));
        var key = new TopologyCacheKey(Now.AddHours(-1), Now);
        var gate = new TaskCompletionSource<TopologyModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;

        Task<TopologyModel> Read(CancellationToken ct)
        {
            Interlocked.Increment(ref reads);

            return gate.Task;
        }

        var first = cache.GetOrCreate(key, Read, Ct);
        var second = cache.GetOrCreate(key, Read, Ct);
        gate.SetResult(new TopologyModel());

        (await second).ShouldBeSameAs(await first);
        reads.ShouldBe(1);
    }

    // Two requests that miss at the same moment (both released by one barrier) share one read.
    [TimedFact]
    public async Task Cache_SimultaneousMisses_ShareOneRead()
    {
        var cache = new TopologyCache(new FakeTimeProvider(new DateTimeOffset(Now)));
        var key = new TopologyCacheKey(Now.AddHours(-1), Now);
        var gate = new TaskCompletionSource<TopologyModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var start = new Barrier(2);
        var reads = 0;

        Task<TopologyModel> Read(CancellationToken ct)
        {
            Interlocked.Increment(ref reads);

            return gate.Task;
        }

        Task<TopologyModel> Request()
        {
            start.SignalAndWait(Ct);

            return cache.GetOrCreate(key, Read, Ct);
        }

        var first = Task.Run(Request, Ct);
        var second = Task.Run(Request, Ct);
        while (Volatile.Read(ref reads) == 0)
        {
            await Task.Yield();
        }

        gate.SetResult(new TopologyModel());

        (await second).ShouldBeSameAs(await first);
        reads.ShouldBe(1);
    }

    [TimedTheory]
    [InlineData("Shop.Send, Shop, Version=1.2.0.0, Culture=neutral, PublicKeyToken=null", "Shop.Send, Shop")]
    [InlineData("Shop.Wrap`1[[Shop.Msg, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=abc]], Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=abc", "Shop.Wrap`1[[Shop.Msg, Shop]], Shop")]
    [InlineData("Shop.Send", "Shop.Send")]
    public void NormalizeTypeName_DropsVersionCultureAndToken(string stored, string expected)
    {
        TopologyGraphBuilder.NormalizeTypeName(stored).ShouldBe(expected);
    }

    [TimedTheory]
    [InlineData("Shop.Send, Shop", true, "Shop.Send, Shop%")]
    [InlineData("Shop.Wrap`1[[Shop.Msg, Shop]], Shop", true, "Shop.Wrap`1\\[\\[Shop.Msg, Shop%]%], Shop%")]
    [InlineData("Shop_Send, Shop", true, "Shop\\_Send, Shop%")]
    [InlineData("Shop.Send, Shop", false, null)]
    [InlineData("Shop.Send", true, null)]
    [InlineData("Shop.Send, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", true, null)]
    public void TypeMatch_AnyVersion_BuildsAnEscapedPatternOnlyForUnversionedQualifiedNames(string value, bool anyVersion, string? pattern)
    {
        TypeMatch.For(value, anyVersion).Pattern.ShouldBe(pattern);
    }

    // Unlinked endpoints fold before job nodes (a busy API has many routes that start nothing), into one per lane.
    [TimedFact]
    public void Fold_UnlinkedEndpoints_FoldFirstPerLane()
    {
        var nodes = new List<TopologyNodeModel>
        {
            Node("endpoint:GET a", TopologyNodeKinds.Endpoint, 50),
            Node("endpoint:GET b", TopologyNodeKinds.Endpoint, 60),
            Node("endpoint:POST c", TopologyNodeKinds.Endpoint, 1),
            Node("job:A", TopologyNodeKinds.Job, 1),
        };
        var edges = new List<TopologyEdgeModel> { Edge("endpoint:POST c", "job:A", 1) };

        var (folded, _, count) = TopologyPostProcess.Fold(nodes, edges, maxNodes: 3);

        count.ShouldBe(2);
        folded.Select(x => x.Id).ShouldBe(["endpoint:POST c", "job:A", "endpoint:{other}:app"], ignoreOrder: true);
    }

    // The previous window is folded with the same plan: a folded node compares with the sum of the same members.
    [TimedFact]
    public void View_ComparingFoldedNodes_PreviousIsTheSumOfTheSameMembers()
    {
        var graph = new TopologyModel
        {
            Nodes = [Node("job:A", TopologyNodeKinds.Job, 100), Node("job:B", TopologyNodeKinds.Job, 2), Node("job:C", TopologyNodeKinds.Job, 3)],
            Edges = [],
        };
        var previous = graph with { Nodes = [Node("job:A", TopologyNodeKinds.Job, 90), Node("job:B", TopologyNodeKinds.Job, 4), Node("job:C", TopologyNodeKinds.Job, 5)] };

        var view = TopologyPostProcess.View(graph, previous, application: null, maxNodes: 2);

        view.Compare.ShouldNotBeNull();
        view.Compare!.Nodes["job:{other}:app"].Count.ShouldBe(9);
    }

    // Each window names a route by the spelling it read first; the comparison is keyed by the current graph's ids.
    [TimedFact]
    public void View_PreviousWindowSpelledTheRouteDifferently_ComparesUnderTheCurrentId()
    {
        var graph = new TopologyModel { Nodes = [Node("endpoint:GET /Orders", TopologyNodeKinds.Endpoint, 5)] };
        var previous = new TopologyModel { Nodes = [Node("endpoint:GET /orders", TopologyNodeKinds.Endpoint, 4)] };

        var view = TopologyPostProcess.View(graph, previous, application: null, nameComparer: StringComparer.OrdinalIgnoreCase);

        view.Compare.ShouldNotBeNull().Nodes["endpoint:GET /Orders"].Count.ShouldBe(4);
    }

    // A database can keep apart ids the comparer holds as one (a case-sensitive collation, names that are not counter
    // keys): the comparison must not fail on them.
    [TimedFact]
    public void View_IdsDifferingOnlyInCaseInEitherWindow_ComparesWithoutFailing()
    {
        var two = new TopologyModel { Nodes = [Node("batch:Nightly", TopologyNodeKinds.Batch, 1), Node("batch:nightly", TopologyNodeKinds.Batch, 2)] };
        var one = new TopologyModel { Nodes = [Node("batch:NIGHTLY", TopologyNodeKinds.Batch, 5)] };

        var same = TopologyPostProcess.View(two, two, application: null, nameComparer: StringComparer.OrdinalIgnoreCase);
        var fewer = TopologyPostProcess.View(one, two, application: null, nameComparer: StringComparer.OrdinalIgnoreCase);

        same.Compare.ShouldNotBeNull().Nodes.ToDictionary(x => x.Key, x => x.Value.Count, StringComparer.Ordinal).ShouldBe(new Dictionary<string, long>(StringComparer.Ordinal) { ["batch:Nightly"] = 1, ["batch:nightly"] = 2 }, ignoreOrder: true);
        fewer.Compare.ShouldNotBeNull().Nodes.Count.ShouldBe(2);
        fewer.Compare.Nodes["batch:NIGHTLY"].Count.ShouldBe(1);
    }

    // Two definitions a case-sensitive SQL Server database keeps apart are one name to the spellings: the ratio of both
    // together, under each name, and no duplicate key.
    [TimedFact]
    public void SamplingByAdapter_TwoDefinitionsDifferingOnlyInCase_BothGetTheRatio()
    {
        var spellings = new StoreKeySpellings(StringComparer.OrdinalIgnoreCase, StringComparer.OrdinalIgnoreCase);
        spellings.Of(StoreKeyDimension.Adapter, "Payments");

        var sampling = TopologySamplings.ByAdapter(
            ["Payments", "payments"],
            spellings,
            new Dictionary<string, (long, long)>(StringComparer.Ordinal) { ["Payments"] = (10, 0) },
            [("Payments", true, 1), ("payments", true, 1)]);

        sampling.Count.ShouldBe(2);
        sampling["Payments"].Scale.ShouldBe(5);
        sampling["payments"].Scale.ShouldBe(5);
    }

    [TimedFact]
    public async Task Cache_SharedReadFails_WaiterReadsForItself()
    {
        var cache = new TopologyCache(new FakeTimeProvider(new DateTimeOffset(Now)));
        var key = new TopologyCacheKey(Now.AddHours(-1), Now);
        var gate = new TaskCompletionSource<TopologyModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var own = new TopologyModel();

        var first = cache.GetOrCreate(key, _ => gate.Task, Ct);
        var second = cache.GetOrCreate(key, _ => Task.FromResult(own), Ct);
        gate.SetException(new InvalidOperationException("first request's read failed"));

        await Should.ThrowAsync<InvalidOperationException>(() => first);
        (await second).ShouldBeSameAs(own);
    }

    [TimedFact]
    public async Task Cache_MoreKeysThanCap_KeepsAtMostMaxEntries()
    {
        var cache = new TopologyCache(new FakeTimeProvider(new DateTimeOffset(Now)));
        for (var i = 0; i < TopologyCache.MaxEntries + 5; i++)
        {
            await cache.GetOrCreate(new TopologyCacheKey(Now.AddMinutes(-i - 60), Now.AddMinutes(-i)), _ => Task.FromResult(new TopologyModel()), Ct);
        }

        cache.Count.ShouldBe(TopologyCache.MaxEntries);
    }

    private static TopologyNodeModel Node(string id, string kind, long count) => new() { Id = id, Kind = kind, Name = id, FullName = id, Count = count, Application = "app" };

    private static TopologyEdgeModel Edge(string source, string target, long count, long errors = 0) => new() { Source = source, Target = target, Kind = TopologyEdgeKinds.Published, Count = count, Errors = errors, P95Ms = 10 };

    private static TopologyJobRow Row(JobKind kind, string type, Guid? parent, State state = State.Completed) =>
        new(Guid.NewGuid(), kind, type, null, state, parent, null, null, Now.AddMinutes(-1), Now.AddMinutes(-1), null);
}
