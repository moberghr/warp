using System.Text.Json;
using Shouldly;
using Warp.Core.Services;

namespace Warp.Tests.Applications;

/// <summary>
/// The deploy verdict writes durations into its reasons the way the dashboard's <c>formatMs</c> shows them beside it.
/// Both read <c>duration-cases.json</c> (the TS side in <c>src/ui/src/utils/format.test.ts</c>), so the two copies
/// cannot drift apart.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class DurationCasesTests
{
    private static readonly DurationCases Fixture = JsonSerializer.Deserialize<DurationCases>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Applications", "duration-cases.json")),
        JsonSerializerOptions.Web)!;

    public static TheoryData<double, string> FixtureCases
    {
        get
        {
            var data = new TheoryData<double, string>();
            foreach (var x in Fixture.Cases)
            {
                data.Add(x.Ms, x.Text);
            }

            return data;
        }
    }

    [TimedTheory]
    [MemberData(nameof(FixtureCases))]
    public void Duration_FixtureCase_ReadsAsTheDashboardShowsIt(double ms, string text)
    {
        DeployVerdictMath.Duration(ms).ShouldBe(text);
    }

    private sealed record DurationCases(IReadOnlyList<DurationCase> Cases);

    private sealed record DurationCase(double Ms, string Text);
}
