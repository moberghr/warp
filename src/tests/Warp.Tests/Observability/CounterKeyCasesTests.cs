using System.Text.Json;
using Shouldly;
using Warp.Core.Adapters;
using Warp.Core.Endpoints;

namespace Warp.Tests.Observability;

/// <summary>
/// The adapter and endpoint counter keys in <c>counter-key-cases.json</c> are the ones Core builds and parses. The
/// dashboard's Counters page tests (<c>src/ui/src/pages/counters/counterModel.test.ts</c>) parse the same keys, so a
/// value holding ':' (which Core reads to the trailing outcome) cannot land in the page's "other" bucket again.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class CounterKeyCasesTests
{
    private static readonly KeyCases Fixture = JsonSerializer.Deserialize<KeyCases>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Observability", "counter-key-cases.json")),
        JsonSerializerOptions.Web)!;

    public static TheoryData<string> AdapterKeys => Keys("adapter");

    public static TheoryData<string> EndpointKeys => Keys("endpoint");

    [TimedTheory]
    [MemberData(nameof(AdapterKeys))]
    public void AdapterCounterKeys_FixtureCase_BuildsAndParsesTheSameKey(string key)
    {
        var item = Fixture.Cases.Single(x => string.Equals(x.Key, key, StringComparison.Ordinal));

        var built = item.Dimension switch
        {
            "total" => AdapterCounterKeys.Total(item.Name, item.Outcome),
            "op" => AdapterCounterKeys.Operation(item.Name, item.Value, item.Outcome),
            "grp" => AdapterCounterKeys.Group(item.Name, item.Value, item.Outcome),
            _ => throw new InvalidOperationException($"Unknown dimension '{item.Dimension}'."),
        };

        built.ShouldBe(item.Key);
        AdapterCounterKeys.TryParse(item.Key, out var parsed).ShouldBeTrue();
        parsed.Adapter.ShouldBe(item.Name);
        parsed.Value.ShouldBe(item.Value);
        parsed.Outcome.ShouldBe(item.Outcome);
    }

    [TimedTheory]
    [MemberData(nameof(EndpointKeys))]
    public void EndpointCounterKeys_FixtureCase_BuildsAndParsesTheSameKey(string key)
    {
        var item = Fixture.Cases.Single(x => string.Equals(x.Key, key, StringComparison.Ordinal));

        var built = item.Dimension switch
        {
            "total" => EndpointCounterKeys.Total(item.Name, item.Outcome),
            "grp" => EndpointCounterKeys.Group(item.Name, item.Value, item.Outcome),
            _ => throw new InvalidOperationException($"Unknown dimension '{item.Dimension}'."),
        };

        built.ShouldBe(item.Key);
        EndpointCounterKeys.TryParse(item.Key, out var parsed).ShouldBeTrue();
        parsed.Route.ShouldBe(item.Name);
        parsed.Group.ShouldBe(item.Value);
        parsed.Outcome.ShouldBe(item.Outcome);
    }

    private static TheoryData<string> Keys(string family)
    {
        var data = new TheoryData<string>();
        foreach (var item in Fixture.Cases.Where(x => string.Equals(x.Family, family, StringComparison.Ordinal)))
        {
            data.Add(item.Key);
        }

        return data;
    }

    private sealed record KeyCases(List<KeyCase> Cases);

    private sealed record KeyCase(string Family, string Dimension, string Name, string Value, string Outcome, string Key, string Subject);
}
