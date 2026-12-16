using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;

namespace Warp.Tests.Observability;

// Rot guard, not a proof. SQL Server holds two spellings of a Statistic / Counter key (case, trailing spaces) as one,
// so code that reads those rows and matches a key, or a name parsed out of one, in memory must compare as the database
// does (StoreKeyComparer, StoreKeySpellings). Every member of src/core that READS either table must mention one of the
// two, or be listed below with the reason it cannot meet two spellings. It does not see an ordinal match added to a
// member that already mentions one, nor one made by a caller of a listed member.
[Trait("Category", "NoDb")]
public sealed class StatisticReaderGuardTests
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["BacklogSampler.SetStatisticAsync"] = "Matches the key in SQL only.",
        ["BridgeListenerStats.MarkAsync"] = "Matches the key in SQL only.",
        ["BridgeListenerStats.SetAsync"] = "Matches the key in SQL only.",
        ["BridgeQueueQueryService.BucketsAsync"] = "The name in these keys is a queue id, a lowercase hash of the exact address.",
        ["BridgeQueueQueryService.HasQueuesAsync"] = "Asks only whether a row exists, in SQL.",
        ["ClientFrontendQueryService.GetRejectionsAsync"] = "The name in these keys is an origin, stored in one normalized form.",
        ["CounterAggregator.AggregateCountersAsync"] = "Hands the rows to StatisticFold.Sum and StageAsync, which compare as the database does.",
        ["DashboardStatsService.GetCombinedStatValue"] = "Matches the key in SQL only.",
        ["DashboardStatsService.GetDroppedInWindow"] = "Constant keys, summed without matching a name.",
        ["DashboardStatsService.GetStatsHistory"] = "Constant keys (stats:succeeded, stats:failed), summed per hour.",
        ["ErrorGroupQueryService.LoadTrendAsync"] = "One fingerprint (lowercase hex), matched in SQL and summed per hour.",
        ["JobQueryService.LoadMergedStatsAsync"] = "Only sums; its callers pass every parsed name through StoreKeySpellings.",
        ["SloEvaluator.LoadMergedAsync"] = "Only sums; its callers match the objective's name with StoreKeyComparer.",
        ["StatisticFold.TryFoldOneAsync"] = "Matches the key in SQL only.",
        ["TopologyQueryService.LoadHistory"] = "Returns the rows; its callers pass every parsed name through StoreKeySpellings.",
        ["TopologyQueryService.RecordedListenerJobTypes"] = "Returns the parsed rows; BridgeTopology.Add matches them with the comparer it is given.",
    };

    [TimedFact]
    public void StatisticReaders_EveryMember_ComparesAsTheDatabaseOrSaysWhyNot()
    {
        var readers = Readers();

        var unexplained = readers
            .Where(x => !x.ComparesAsTheDatabase)
            .Select(x => x.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        unexplained.ShouldBe(Exempt.Keys, ignoreOrder: true, "A reader of Statistic/Counter rows must match keys and parsed names with StoreKeyComparer or StoreKeySpellings, or be listed in Exempt with the reason it cannot meet two spellings of one key. A listed member that is gone or now uses one must leave the list.");
    }

    private static List<(string Name, bool ComparesAsTheDatabase)> Readers()
    {
        var core = CoreDirectory();

        return
        [
            .. Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories)
                .Where(x => !IsBuildOutput(Path.GetRelativePath(core, x)))
                .SelectMany(x => CSharpSyntaxTree.ParseText(File.ReadAllText(x)).GetRoot().DescendantNodes())
                .OfType<GenericNameSyntax>()
                .Where(IsStatisticSet)
                .Where(x => !IsWrite(x))
                .Select(x => x.FirstAncestorOrSelf<MemberDeclarationSyntax>()!)
                .Select(x => (NameOf(x), x.DescendantNodes().OfType<IdentifierNameSyntax>().Any(y => y.Identifier.Text is "StoreKeyComparer" or "StoreKeySpellings"))),
        ];
    }

    private static bool IsStatisticSet(GenericNameSyntax name)
        => name.Identifier.Text is "Set"
            && name.TypeArgumentList.Arguments is [IdentifierNameSyntax { Identifier.Text: "Statistic" or "Counter" }];

    // Set<Counter>().Add(...) and .RemoveRange(...) read nothing.
    private static bool IsWrite(GenericNameSyntax name)
        => name.FirstAncestorOrSelf<InvocationExpressionSyntax>()?.Parent is MemberAccessExpressionSyntax { Name.Identifier.Text: "Add" or "AddRange" or "RemoveRange" };

    private static string NameOf(MemberDeclarationSyntax member)
    {
        var type = member.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.Text;
        var name = member switch
        {
            MethodDeclarationSyntax x => x.Identifier.Text,
            PropertyDeclarationSyntax x => x.Identifier.Text,
            _ => member.Kind().ToString(),
        };

        return $"{type}.{name}";
    }

    private static bool IsBuildOutput(string path)
    {
        var parts = path.Split(Separators);

        return parts.Contains("bin", StringComparer.OrdinalIgnoreCase) || parts.Contains("obj", StringComparer.OrdinalIgnoreCase);
    }

    private static string CoreDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "core", "Warp.Core");
            if (Directory.Exists(candidate))
            {
                return Path.GetDirectoryName(candidate)!;
            }
        }

        throw new DirectoryNotFoundException("src/core was not found above the test binaries.");
    }
}
