using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Warp.Core.Handlers;
using Warp.SourceGenerator;

namespace Warp.Tests.Core;

/// <summary>
/// Drives <see cref="WarpMediatorGenerator"/> against ad-hoc source, optionally with a separately
/// compiled "contracts" assembly referenced by the primary compilation. Lets the cross-assembly
/// handler-discovery tests exercise shared-contract layouts without standing up real projects.
/// </summary>
internal static class MediatorGeneratorTestHarness
{
    /// <summary>
    /// Runs the generator over <paramref name="primarySource"/>. When <paramref name="referencedSource"/>
    /// is supplied it is compiled into its own assembly first and added as a metadata reference, so
    /// types it declares are visible to the primary compilation exactly as a referenced package would be.
    /// </summary>
    public static string RunAndConcatGeneratedSources(
        string primarySource,
        string? referencedSource = null,
        string primaryAssemblyName = "Worker",
        string referencedAssemblyName = "Contracts")
    {
        var compilation = CreateCompilation(primarySource, referencedSource, primaryAssemblyName, referencedAssemblyName);

        var driver = CSharpGeneratorDriver.Create(new WarpMediatorGenerator());
        var result = driver.RunGenerators(compilation).GetRunResult();

        return string.Join("\n", result.GeneratedTrees.Select(x => x.ToString()));
    }

    /// <summary>
    /// Returns the diagnostics the GENERATOR reported (WARP001-003). These live on the run result and
    /// never appear in <c>Compilation.GetDiagnostics</c>, so this and
    /// <see cref="RunAndGetCompilationErrors"/> see disjoint sets.
    /// </summary>
    public static IReadOnlyList<Diagnostic> RunAndGetGeneratorDiagnostics(
        string primarySource,
        string? referencedSource = null,
        string primaryAssemblyName = "Worker",
        string referencedAssemblyName = "Contracts")
    {
        var compilation = CreateCompilation(primarySource, referencedSource, primaryAssemblyName, referencedAssemblyName);

        var driver = CSharpGeneratorDriver.Create(new WarpMediatorGenerator());

        return [.. driver.RunGenerators(compilation).GetRunResult().Diagnostics];
    }

    /// <summary>
    /// Runs the generator and compiles the resulting code together with <paramref name="primarySource"/>,
    /// returning the error-severity diagnostics. Lets tests assert the generated mediator is valid C#
    /// (e.g. no duplicate-member collisions, CS0102 / CS0111).
    /// </summary>
    public static IReadOnlyList<Diagnostic> RunAndGetCompilationErrors(
        string primarySource,
        string? referencedSource = null,
        string primaryAssemblyName = "Worker",
        string referencedAssemblyName = "Contracts")
    {
        var compilation = CreateCompilation(primarySource, referencedSource, primaryAssemblyName, referencedAssemblyName);

        var driver = CSharpGeneratorDriver.Create(new WarpMediatorGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);

        return [.. updated.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error)];
    }

    /// <summary>
    /// Runs the generator over <paramref name="source"/> with <c>Warp.Mediator</c> referenced and nothing else of Warp,
    /// as in an application that uses the mediator package alone.
    /// </summary>
    public static (string Generated, IReadOnlyList<Diagnostic> Diagnostics) RunWithoutCore(string source)
    {
        var mediatorAssembly = typeof(IRequest<>).Assembly;
        var references = BuildBaseReferences()
            .Where(x => !Path.GetFileName(x.Display!).StartsWith("Warp.", StringComparison.OrdinalIgnoreCase))
            .Append(ReferenceCache.GetOrAdd(mediatorAssembly.Location, static y => MetadataReference.CreateFromFile(y)));

        var updated = RunGenerator(CreateLibrary("Worker", source, references), out var generated);

        return (generated, WarningsAndErrors(updated));
    }

    /// <summary>
    /// Compiles <paramref name="librarySource"/> and <paramref name="hostSource"/> as two assemblies that BOTH use the
    /// generator, the host referencing the library, and returns the host's warnings and errors.
    /// </summary>
    public static IReadOnlyList<Diagnostic> CompileHostAndLibrary(string hostSource, string librarySource)
    {
        var references = BuildBaseReferences();
        var library = RunGenerator(CreateLibrary("Library", librarySource, references), out _);
        using var stream = new MemoryStream();
        var emitted = library.Emit(stream);
        if (!emitted.Success)
        {
            throw new InvalidOperationException($"The library did not compile:\n{string.Join("\n", emitted.Diagnostics)}");
        }

        var host = CreateLibrary("Host", hostSource, [.. references, MetadataReference.CreateFromImage(stream.ToArray())]);

        return WarningsAndErrors(RunGenerator(host, out _));
    }

    private static CSharpCompilation CreateLibrary(string assemblyName, string source, IEnumerable<MetadataReference> references) =>
        CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static Compilation RunGenerator(CSharpCompilation compilation, out string generated)
    {
        var driver = CSharpGeneratorDriver.Create(new WarpMediatorGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);
        generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(x => x.ToString()));

        return updated;
    }

    private static IReadOnlyList<Diagnostic> WarningsAndErrors(Compilation compilation) =>
        [.. compilation.GetDiagnostics().Where(x => x.Severity >= DiagnosticSeverity.Warning)];

    private static CSharpCompilation CreateCompilation(
        string primarySource,
        string? referencedSource,
        string primaryAssemblyName,
        string referencedAssemblyName)
    {
        var baseReferences = BuildBaseReferences();

        var references = baseReferences;
        if (referencedSource is not null)
        {
            references = references.Add(CompileToReference(referencedSource, referencedAssemblyName, baseReferences));
        }

        return CSharpCompilation.Create(
            assemblyName: primaryAssemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(primarySource)],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static PortableExecutableReference CompileToReference(
        string source,
        string assemblyName,
        ImmutableArray<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var emitResult = compilation.Emit(stream);
        if (!emitResult.Success)
        {
            var diagnostics = string.Join("\n", emitResult.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Failed to compile referenced assembly '{assemblyName}':\n{diagnostics}");
        }

        stream.Position = 0;
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    // One MetadataReference per assembly file for the whole test run. A reference holds the metadata it
    // has parsed, so a fresh one per compilation made every generator test read and parse a few hundred
    // framework assemblies again. The LIST is still built from the assemblies loaded right now, so a
    // test that runs after more have loaded sees them.
    private static readonly ConcurrentDictionary<string, MetadataReference> ReferenceCache = new(StringComparer.OrdinalIgnoreCase);

    private static ImmutableArray<MetadataReference> BuildBaseReferences()
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location))
            .Select(x => ReferenceCache.GetOrAdd(x.Location, static y => MetadataReference.CreateFromFile(y)))
            .ToImmutableArray();

        // Be explicit about the two assemblies that define the contracts (IRequest and its family; IJob, IMessage and
        // their handlers). The AppDomain scan normally includes both already via the project references.
        foreach (var assembly in new[] { typeof(IRequest<>).Assembly, typeof(IJob).Assembly })
        {
            if (!references.Any(x => string.Equals(x.Display, assembly.Location, StringComparison.OrdinalIgnoreCase)))
            {
                references = references.Add(ReferenceCache.GetOrAdd(assembly.Location, static y => MetadataReference.CreateFromFile(y)));
            }
        }

        return references;
    }
}
