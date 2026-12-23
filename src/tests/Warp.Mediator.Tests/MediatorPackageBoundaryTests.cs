using System.Reflection;
using System.Text.Json;
using Shouldly;
using Warp.Core.Handlers;

namespace Warp.Mediator.Tests;

/// <summary>
/// The mediator package is the light one: no Warp.Core, no EF Core, one dependency. Read from this project's own
/// dependency file, whose only Warp references are the mediator and a handler library built on it.
/// </summary>
public class MediatorPackageBoundaryTests
{
    [TimedFact]
    public void Dependencies_OfTheMediator_AreTheContainerAbstractionsOnly()
    {
        var mediator = Libraries().Single(x => x.Name.StartsWith("Warp.Mediator/", StringComparison.Ordinal));

        // The .NET 11 SDK leaves out a package the shared framework already has, so none is fine too.
        mediator.Dependencies
            .Except(["Microsoft.Extensions.DependencyInjection.Abstractions"], StringComparer.Ordinal)
            .ShouldBeEmpty();
    }

    [TimedFact]
    public void Dependencies_OfAnApplicationWithTheMediator_HaveNoCoreAndNoEntityFramework()
    {
        var names = Libraries().Select(x => x.Name).ToList();

        names.ShouldContain(x => x.StartsWith("Warp.Mediator/", StringComparison.Ordinal));
        names.ShouldNotContain(x => x.StartsWith("Warp.Core/", StringComparison.Ordinal));
        names.ShouldNotContain(x => x.Contains("EntityFrameworkCore", StringComparison.Ordinal));
    }

    [TimedFact]
    public void ReferencedAssemblies_OfTheMediator_AreTheFrameworkAndTheContainerAbstractions()
    {
        var unexpected = typeof(IMediator).Assembly.GetReferencedAssemblies()
            .Select(x => x.Name!)
            .Where(x => !x.StartsWith("System.", StringComparison.Ordinal))
            .Where(x => !string.Equals(x, "Microsoft.Extensions.DependencyInjection.Abstractions", StringComparison.Ordinal));

        unexpected.ShouldBeEmpty();
    }

    private static IReadOnlyList<(string Name, List<string> Dependencies)> Libraries()
    {
        var file = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.deps.json");
        using var document = JsonDocument.Parse(File.ReadAllText(file));

        return
        [
            .. document.RootElement
                .GetProperty("targets")
                .EnumerateObject()
                .SelectMany(x => x.Value.EnumerateObject())
                .Select(x => (x.Name, Dependencies(x.Value))),
        ];
    }

    private static List<string> Dependencies(JsonElement library) =>
        library.TryGetProperty("dependencies", out var dependencies)
            ? [.. dependencies.EnumerateObject().Select(x => x.Name)]
            : [];
}
