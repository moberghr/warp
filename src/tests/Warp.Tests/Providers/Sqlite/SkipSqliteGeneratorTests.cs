using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Warp.Tests.SourceGenerator;

namespace Warp.Tests.Providers.Sqlite;

// [GenerateDatabaseTests(SkipSqlite = ...)] takes a base off SQLite, and the reason is what the skip review reads,
// so a blank one is a build error rather than a silent skip.
[Trait("Category", "NoDb")]
public sealed class SkipSqliteGeneratorTests
{
    [TimedTheory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public void Generate_BlankSkipSqlite_ReportsWtest001AndStillEmitsTheSqliteClass(string reason)
    {
        var result = Run($$"""
            namespace Samples;

            [Warp.Tests.GenerateDatabaseTests(SkipSqlite = {{reason}})]
            public abstract class ThingTestsBase;
            """);

        result.Diagnostics.ShouldHaveSingleItem().Id.ShouldBe("WTEST001");
        result.Diagnostics[0].Severity.ShouldBe(DiagnosticSeverity.Error);
        Generated(result).ShouldContain("class ThingTests_Sqlite");
    }

    [TimedFact]
    public void Generate_SkipSqliteWithAReason_EmitsNoSqliteClassAndNoDiagnostic()
    {
        var result = Run("""
            namespace Samples;

            [Warp.Tests.GenerateDatabaseTests(SkipSqlite = "needs database push")]
            public abstract class ThingTestsBase;
            """);

        result.Diagnostics.ShouldBeEmpty();
        Generated(result).ShouldNotContain("class ThingTests_Sqlite");
    }

    private static GeneratorDriverRunResult Run(string source)
    {
        var references = ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => MetadataReference.CreateFromFile(x))
            .ToImmutableArray<MetadataReference>();
        var compilation = CSharpCompilation.Create(
            "SkipSqliteGeneratorHarness",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        return CSharpGeneratorDriver.Create(new DatabaseTestsGenerator())
            .RunGenerators(compilation)
            .GetRunResult();
    }

    private static string Generated(GeneratorDriverRunResult result) =>
        string.Concat(result.GeneratedTrees.Select(x => x.ToString()));
}
