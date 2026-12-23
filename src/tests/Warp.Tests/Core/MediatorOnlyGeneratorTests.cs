using Shouldly;

namespace Warp.Tests.Core;

[Trait("Category", "NoDb")]
public class MediatorOnlyGeneratorTests
{
    private const string HandlerTemplate = """
        using System.Threading;
        using System.Threading.Tasks;
        using Warp.Core.Handlers;

        ATTRIBUTES
        namespace NAME;

        public sealed class Ping : IRequest<string>;

        public sealed class PingHandler : IRequestHandler<Ping, string>
        {
            public Task<string> HandleAsync(Ping request, CancellationToken cancellationToken) => Task.FromResult("pong");
        }
        """;

    [TimedFact]
    public void Run_CompilationWithoutCore_EmitsOnlyMediatorCodeThatCompiles()
    {
        var (generated, diagnostics) = MediatorGeneratorTestHarness.RunWithoutCore(Handlers("App"));

        diagnostics.ShouldBeEmpty();
        generated.ShouldContain("IRequestHandler<global::App.Ping, string>, global::App.PingHandler>();");
        generated.ShouldContain("WarpGeneratedMediatorRegistry.Add(");
        generated.ShouldNotContain("WarpGeneratedHandlerRegistry");
        generated.ShouldNotContain("GeneratedJobDispatcher");
    }

    // Warnings are errors in many projects, so CS0436 between a host and a library that both have handlers broke builds.
    [TimedTheory]
    [InlineData("")]
    [InlineData("[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Host\")]")]
    public void Compile_HostAndLibraryBothHaveHandlers_NoWarnings(string libraryAttributes)
    {
        var diagnostics = MediatorGeneratorTestHarness.CompileHostAndLibrary(
            Handlers("Host"),
            Handlers("Library", libraryAttributes));

        diagnostics.ShouldBeEmpty();
    }

    private static string Handlers(string name, string attributes = "") => HandlerTemplate
        .Replace("ATTRIBUTES", attributes, StringComparison.Ordinal)
        .Replace("NAME", name, StringComparison.Ordinal);
}
