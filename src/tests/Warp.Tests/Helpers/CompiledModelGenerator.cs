using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Tests.Helpers;

/// <summary>
/// An EF Core compiled model for a context, as an application gets one from <c>dotnet ef dbcontext optimize</c>:
/// the context's design-time model is written out as C# by EF's own compiled-model generator (the code the tool
/// writes), and that code is compiled by Roslyn into a new in-memory assembly, which (like the application's) sees
/// only the PUBLIC API of Warp and of the test assembly. Generated at test time from the current Warp model, so it
/// cannot go stale; nothing generated is checked in.
/// </summary>
internal static class CompiledModelGenerator
{
    public static IModel Generate(DbContext context, string modelNamespace)
    {
        var model = context.GetService<IDesignTimeModel>().Model;
        var designServices = new ServiceCollection()
            .AddEntityFrameworkDesignTimeServices()
            .AddDbContextDesignTimeServices(context);
        ProviderDesignTimeServices(context).ConfigureDesignTimeServices(designServices);
        using var design = designServices.BuildServiceProvider();

        var options = new CompiledModelCodeGenerationOptions
        {
            ContextType = context.GetType(),
            ModelNamespace = modelNamespace,
            Language = "C#",
            UseNullableReferenceTypes = true,
        };
        var files = design.GetRequiredService<ICompiledModelCodeGeneratorSelector>().Select(options).GenerateModel(model, options);

        var assembly = Compile(files.Select(x => CSharpSyntaxTree.ParseText(x.Code, path: x.Path)));
        var modelType = assembly.GetType($"{modelNamespace}.{context.GetType().Name}Model", throwOnError: true)!;

        return (IModel)modelType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
    }

    // The provider's design-time services, found the way dotnet ef finds them: the assembly attribute on the
    // provider's assembly names the IDesignTimeServices type.
    private static IDesignTimeServices ProviderDesignTimeServices(DbContext context)
    {
        var providerAssembly = context.GetService<IDbContextOptions>().Extensions
            .OfType<Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension>()
            .Single()
            .GetType()
            .Assembly;
        var attribute = providerAssembly.GetCustomAttribute<DesignTimeProviderServicesAttribute>()
            ?? throw new InvalidOperationException($"{providerAssembly.GetName().Name} declares no design-time services.");

        return (IDesignTimeServices)Activator.CreateInstance(providerAssembly.GetType(attribute.TypeName, throwOnError: true)!)!;
    }

    private static Assembly Compile(IEnumerable<SyntaxTree> trees)
    {
        // Everything the test process can load (the framework, EF, the providers, Warp, this assembly) is a reference,
        // as the application's own build would have them. No InternalsVisibleTo names this assembly.
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => MetadataReference.CreateFromFile(x));
        var compilation = CSharpCompilation.Create(
            $"Warp.Tests.CompiledModel.{Guid.NewGuid():N}",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        if (!result.Success)
        {
            var errors = result.Diagnostics
                .Where(x => x.Severity == DiagnosticSeverity.Error)
                .Select(x => x.ToString())
                .ToList();

            throw new InvalidOperationException(
                $"The generated compiled model does not compile outside Warp ({errors.Count} errors):{Environment.NewLine}"
                + string.Join(Environment.NewLine, errors.Take(10)));
        }

        return Assembly.Load(image.ToArray());
    }
}
