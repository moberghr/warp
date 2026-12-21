using System.Text.RegularExpressions;
using Shouldly;
using Warp.Core.BackgroundServices;
using Warp.Core.ClientObservability;
using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Tests.Core;

/// <summary>
/// Every numeric const object in the dashboard's <c>src/ui/src/types/*.ts</c> mirrors a C# enum the API sends as a
/// number. This reads each mirror and compares its members and values with the enum, so a member added, renamed or
/// renumbered on one side fails here instead of showing a wrong label (or none) on the page. A new const object in
/// those files must be listed in <see cref="Mirrors"/>.
/// </summary>
[Trait("Category", "NoDb")]
public sealed partial class EnumMirrorTests
{
    private static readonly Dictionary<string, Type> Mirrors = new(StringComparer.Ordinal)
    {
        ["JobKind"] = typeof(JobKind),
        ["State"] = typeof(State),
        ["CancellationMode"] = typeof(CancellationMode),
        ["AdapterCallOutcome"] = typeof(AdapterCallOutcome),
        ["ServiceScope"] = typeof(ServiceScope),
        ["BackgroundServiceStatus"] = typeof(BackgroundServiceStatus),
        ["BackgroundServiceLogSource"] = typeof(BackgroundServiceLogSource),
        ["LogLevel"] = typeof(Microsoft.Extensions.Logging.LogLevel),
        ["MetricTileKind"] = typeof(MetricTileKind),
        ["MetricTileStatusRule"] = typeof(MetricTileStatusRule),
        ["MetricDeviationDirection"] = typeof(MetricDeviationDirection),
        ["SloKind"] = typeof(SloKind),
        ["SloComparison"] = typeof(SloComparison),
        ["SloGaugeAggregate"] = typeof(SloGaugeAggregate),
        ["SloState"] = typeof(SloState),
        ["MetricAnnotationTarget"] = typeof(MetricAnnotationTarget),
        ["WebhookDeliveryStatus"] = typeof(WebhookDeliveryStatus),
        ["WebhookEndpointState"] = typeof(WebhookEndpointState),
        ["WebhookFailureReason"] = typeof(WebhookFailureReason),
        ["WebhookSigning"] = typeof(WebhookSigning),
        ["ClientEventType"] = typeof(ClientEventType),
        ["ErrorSource"] = typeof(ErrorSource),
        ["ErrorGroupKind"] = typeof(ErrorKind),
        ["ErrorGroupStatus"] = typeof(ErrorGroupStatus),
        ["ApplicationInstanceEventType"] = typeof(ApplicationInstanceEventType),
        ["MetricKind"] = typeof(MetricKind),
        ["MetricTier"] = typeof(MetricTier),
        ["ClientIngestRejection"] = typeof(ClientIngestRejection),
        ["MissedRunPolicy"] = typeof(Warp.Core.MissedRunPolicy),
    };

    private static readonly Lazy<Dictionary<string, Dictionary<string, long>>> Declared = new(ReadMirrors);

    public static TheoryData<string> MirrorNames => [.. Mirrors.Keys];

    [TimedTheory]
    [MemberData(nameof(MirrorNames))]
    public void Mirror_MembersAndValues_EqualTheEnum(string name)
    {
        Declared.Value.ShouldContainKey(name, $"'export const {name} = {{ ... }} as const' not found in src/ui/src/types");
        var enumType = Mirrors[name];
        var expected = Enum.GetNames(enumType)
            .ToDictionary(x => x, x => Convert.ToInt64(Enum.Parse(enumType, x), System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);

        Declared.Value[name].ShouldBe(expected);
    }

    [TimedFact]
    public void Mirrors_EveryConstObjectInTheTypes_IsListed()
    {
        Declared.Value.Keys.Order(StringComparer.Ordinal).ShouldBe(Mirrors.Keys.Order(StringComparer.Ordinal));
    }

    private static Dictionary<string, Dictionary<string, long>> ReadMirrors()
    {
        var result = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(TypesDirectory(), "*.ts"))
        {
            var source = BlockComment().Replace(File.ReadAllText(file), string.Empty);
            source = LineComment().Replace(source, string.Empty);
            foreach (Match match in ConstObject().Matches(source))
            {
                result[match.Groups["name"].Value] = Member().Matches(match.Groups["body"].Value)
                    .ToDictionary(
                        x => x.Groups["member"].Value,
                        x => long.Parse(x.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture),
                        StringComparer.Ordinal);
            }
        }

        return result;
    }

    // The repo's src/ui/src/types, found by walking up from the test binaries (bin/<config>/<tfm> under src/tests).
    private static string TypesDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "ui", "src", "types");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("src/ui/src/types was not found above the test binaries.");
    }

    [GeneratedRegex(@"export const (?<name>[A-Z]\w*) = \{(?<body>[^{}]*)\} as const", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ConstObject();

    [GeneratedRegex(@"(?<member>[A-Za-z_]\w*)\s*:\s*(?<value>-?\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Member();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BlockComment();

    [GeneratedRegex(@"//[^\n]*", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LineComment();
}
