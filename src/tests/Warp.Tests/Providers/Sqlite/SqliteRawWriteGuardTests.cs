using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;

namespace Warp.Tests.Providers.Sqlite;

// Rot guard, not a proof: it reads the provider's source, so it catches a new raw write written the usual way, not
// every way one could be written.
//
// A raw command (one EF's interceptors never see) must not write without Warp's write gate. The provider routes every
// raw command through ReadAsync, which runs on a Raw handle that only the two gated helpers (OnConnectionAsync,
// InTransactionAsync) make. Every .cs file under the provider is parsed (comments and strings are not code), and each
// call is attributed to the member that contains it, whatever its modifiers.
[Trait("Category", "NoDb")]
public sealed class SqliteRawWriteGuardTests
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    [TimedFact]
    public void CreateCommand_InTheProvider_OnlyInReadAsyncAndTheReadOnlyStartupCheck()
    {
        var sites = CallSites(x => Invoked(x) is "CreateCommand");

        sites.ShouldBe(["SqliteDatabaseCheck.EnsureAsync", "SqliteWarpSqlQueries.ReadAsync"], ignoreOrder: true);
    }

    [TimedFact]
    public void RawHandle_InTheQueries_MadeOnlyByTheTwoGatedHelpers()
    {
        var sites = CallSites(x => x is ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "Raw" } });

        sites.Distinct().ShouldBe(["SqliteWarpSqlQueries.InTransactionAsync", "SqliteWarpSqlQueries.OnConnectionAsync"], ignoreOrder: true);
    }

    // On any receiver, so each site is a decision: the raw helper and the interceptor begin on the raw connection once
    // they hold the gate; RunUnderTransactionLockAsync begins through EF (context.Database), which the interceptor gates.
    [TimedFact]
    public void BeginTransaction_OnAnyReceiver_OnlyWhereTheGateIsHeld()
    {
        var sites = CallSites(x => Invoked(x) is "BeginTransaction" or "BeginTransactionAsync");

        sites.Distinct().ShouldBe(
            [
                "SqliteWarpSqlQueries.InTransactionAsync",
                "SqliteWarpSqlQueries.RunUnderTransactionLockAsync",
                "SqliteWriteGateInterceptor.TransactionStarting",
                "SqliteWriteGateInterceptor.TransactionStartingAsync",
            ],
            ignoreOrder: true);
    }

    // "Type.Member" for every node the predicate matches, in every .cs file under the provider (bin and obj skipped).
    private static List<string> CallSites(Func<SyntaxNode, bool> matches)
    {
        var root = ProviderDirectory();

        return
        [
            .. Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(x => !IsBuildOutput(Path.GetRelativePath(root, x)))
                .SelectMany(x => CSharpSyntaxTree.ParseText(File.ReadAllText(x)).GetRoot().DescendantNodes())
                .Where(matches)
                .Select(Site),
        ];
    }

    private static string? Invoked(SyntaxNode node) => node is InvocationExpressionSyntax invocation
        ? invocation.Expression switch
        {
            MemberAccessExpressionSyntax x => x.Name.Identifier.Text,
            MemberBindingExpressionSyntax x => x.Name.Identifier.Text,
            SimpleNameSyntax x => x.Identifier.Text,
            _ => null,
        }
        : null;

    private static string Site(SyntaxNode node)
    {
        var type = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "<none>";
        var member = node.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault(x => x is not BaseTypeDeclarationSyntax) switch
        {
            MethodDeclarationSyntax x => x.Identifier.Text,
            ConstructorDeclarationSyntax => ".ctor",
            PropertyDeclarationSyntax x => x.Identifier.Text,
            FieldDeclarationSyntax x => x.Declaration.Variables[0].Identifier.Text,
            _ => "<none>",
        };

        return $"{type}.{member}";
    }

    private static bool IsBuildOutput(string path)
    {
        var parts = path.Split(Separators);

        return parts.Contains("bin", StringComparer.OrdinalIgnoreCase) || parts.Contains("obj", StringComparer.OrdinalIgnoreCase);
    }

    private static string ProviderDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "core", "providers", "Warp.Provider.Sqlite");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("src/core/providers/Warp.Provider.Sqlite was not found above the test binaries.");
    }
}
