using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Warp.SourceGenerator;

/// <summary>
/// Reports WARP003: an <c>IJob</c> / <c>IMessage</c> contract nothing handles. The generator already
/// walks every contract and every handler beside it to build the dispatch map — a contract missing
/// from that map is a build-time fact, and §8.8's criterion for a diagnostic ("what no execution path
/// can honour") covers it: publishing succeeds and the job fails on a worker instead.
/// </summary>
/// <remarks>
/// Warning, never error. The compilation cannot see an assembly that references it, so a contract
/// handled downstream is indistinguishable from one handled nowhere. Two things keep that from being
/// noisy: a compilation declaring no job-family handler at all is a contracts assembly and is skipped
/// entirely, and what survives is suppressible per type.
/// </remarks>
internal static class UnhandledJobValidator
{
    private const string ISagaHandlerMetadataName = "Warp.Core.Sagas.ISagaHandler`2";
    private const string RegistersJobHandlerAttributeMetadataName = "Warp.Core.Handlers.RegistersJobHandlerAttribute";

    public static void Validate(
        SourceProductionContext context,
        Compilation compilation,
        ImmutableArray<INamedTypeSymbol?> candidates,
        INamedTypeSymbol? iJobSymbol,
        INamedTypeSymbol? iMessageSymbol,
        INamedTypeSymbol? iJobHandlerSymbol,
        INamedTypeSymbol? iMessageHandlerSymbol,
        Dictionary<string, INamedTypeSymbol> jobHandlerMap,
        Dictionary<string, List<INamedTypeSymbol>> messageHandlerMap)
    {
        if (iJobSymbol is null && iMessageSymbol is null)
        {
            return;
        }

        var iSagaHandlerSymbol = compilation.GetTypeByMetadataName(ISagaHandlerMetadataName);

        var declaresHandler = false;
        var unhandled = new List<Unhandled>();

        // A partial contract reaches the syntax provider once per declaration, and the two entries
        // carry different locations — Roslyn would not collapse them.
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            if (!IsLocalConcreteType(candidate, compilation))
            {
                continue;
            }

            if (DeclaresJobFamilyHandler(candidate!, iJobHandlerSymbol, iMessageHandlerSymbol, iSagaHandlerSymbol))
            {
                declaresHandler = true;
            }

            var contract = ClassifyContract(candidate!, iJobSymbol, iMessageSymbol);
            if (contract is null)
            {
                continue;
            }

            var fullName = candidate!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (jobHandlerMap.ContainsKey(fullName) || messageHandlerMap.ContainsKey(fullName))
            {
                continue;
            }

            if (!seen.Add(fullName))
            {
                continue;
            }

            unhandled.Add(new Unhandled(candidate, fullName, contract));
        }

        // A compilation with no job-family handler of its own is a contracts assembly: every contract in
        // it is handled by something downstream that this compilation cannot see.
        if (!declaresHandler || unhandled.Count == 0)
        {
            return;
        }

        // Only walked once something would otherwise be reported — it is a full scan of the compilation
        // and every reference, and the clean case must not pay for it.
        var sagaHandled = CollectSagaHandledMessages(compilation, iSagaHandlerSymbol);
        var (registered, markers) = CollectRegisteredByCall(compilation);

        foreach (var entry in unhandled)
        {
            if (sagaHandled.Contains(entry.FullName) || registered.Contains(entry.FullName) || MatchesAny(entry.Contract, markers))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                Diagnostics.UnhandledJobType,
                entry.Contract.Locations.Length > 0 ? entry.Contract.Locations[0] : Location.None,
                entry.Contract.Name,
                entry.Kind.MarkerName,
                entry.Kind.HandlerName));
        }
    }

    private static bool IsLocalConcreteType(INamedTypeSymbol? candidate, Compilation compilation)
    {
        if (candidate is null || candidate.IsAbstract || candidate.TypeKind == TypeKind.Interface)
        {
            return false;
        }

        // An open generic contract cannot be matched against the handler map by name with any
        // confidence — the map keys a closed type, the declaration keys a type parameter.
        if (candidate.IsGenericType)
        {
            return false;
        }

        return SymbolEqualityComparer.Default.Equals(candidate.ContainingAssembly, compilation.Assembly);
    }

    private static bool DeclaresJobFamilyHandler(
        INamedTypeSymbol candidate,
        INamedTypeSymbol? iJobHandlerSymbol,
        INamedTypeSymbol? iMessageHandlerSymbol,
        INamedTypeSymbol? iSagaHandlerSymbol)
    {
        return candidate.AllInterfaces.Any(x =>
            Matches(x.OriginalDefinition, iJobHandlerSymbol)
            || Matches(x.OriginalDefinition, iMessageHandlerSymbol)
            || Matches(x.OriginalDefinition, iSagaHandlerSymbol));
    }

    private static ContractKind? ClassifyContract(
        INamedTypeSymbol candidate,
        INamedTypeSymbol? iJobSymbol,
        INamedTypeSymbol? iMessageSymbol)
    {
        // Job first, mirroring the emitter: a type implementing both is dispatched as a job.
        if (Implements(candidate, iJobSymbol))
        {
            return ContractKind.Job;
        }

        if (Implements(candidate, iMessageSymbol))
        {
            return ContractKind.Message;
        }

        return null;
    }

    private static bool Implements(INamedTypeSymbol candidate, INamedTypeSymbol? marker) =>
        marker is not null && candidate.AllInterfaces.Any(x => x.Equals(marker, SymbolEqualityComparer.Default));

    /// <summary>
    /// Saga messages are handled through <c>ISagaHandler&lt;TSaga, TMessage&gt;</c>, which
    /// <c>AddSagaHandler</c> registers as a generated <c>SagaHandlerProxy</c>. The user's handler never
    /// implements <c>IMessageHandler&lt;T&gt;</c> itself, so it is absent from the dispatch map and the
    /// message would otherwise read as unhandled.
    /// </summary>
    private static HashSet<string> CollectSagaHandledMessages(
        Compilation compilation,
        INamedTypeSymbol? iSagaHandlerSymbol)
    {
        var handled = new HashSet<string>(StringComparer.Ordinal);
        if (iSagaHandlerSymbol is null)
        {
            return handled;
        }

        foreach (var type in WarpMediatorGenerator.GetAllTypes(compilation))
        {
            if (type.IsAbstract || type.TypeKind == TypeKind.Interface)
            {
                continue;
            }

            foreach (var iface in type.AllInterfaces)
            {
                if (!Matches(iface.OriginalDefinition, iSagaHandlerSymbol))
                {
                    continue;
                }

                handled.Add(iface.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }
        }

        return handled;
    }

    /// <summary>
    /// Types made handled at run time by a registration call rather than a handler class: a bridge send
    /// (<c>AddBridgeSend&lt;T&gt;</c>, <c>Send&lt;T&gt;()</c>) registers the bridge's own handler. The generator
    /// cannot see the registration, only the call, so it looks for direct calls to generic methods marked
    /// <c>[RegistersJobHandler]</c> and counts each concrete type argument. A type argument that is itself a
    /// type parameter (a helper generic over T) is not resolvable here and is skipped: WARP003 stays for it.
    /// </summary>
    private static (HashSet<string> Registered, List<ITypeSymbol> Markers) CollectRegisteredByCall(Compilation compilation)
    {
        var registered = new HashSet<string>(StringComparer.Ordinal);
        var markers = new List<ITypeSymbol>();
        var marker = compilation.GetTypeByMetadataName(RegistersJobHandlerAttributeMetadataName);
        if (marker is null)
        {
            return (registered, markers);
        }

        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                // Only a call that names its type arguments can be one; skips the semantic model for the rest.
                if (!NamesTypeArguments(invocation.Expression))
                {
                    continue;
                }

                model ??= compilation.GetSemanticModel(tree);
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method || !method.IsGenericMethod)
                {
                    continue;
                }

                var definition = method.ReducedFrom ?? method;
                var attribute = definition.OriginalDefinition.GetAttributes().FirstOrDefault(x => Matches(x.AttributeClass, marker));
                if (attribute is null)
                {
                    continue;
                }

                // ByMarker: the type argument is the host's marker; every contract assignable to it is handled.
                var byMarker = attribute.NamedArguments.Any(x => string.Equals(x.Key, "ByMarker", StringComparison.Ordinal) && x.Value.Value is true);
                foreach (var argument in method.TypeArguments)
                {
                    if (argument.TypeKind == TypeKind.TypeParameter)
                    {
                        continue;
                    }

                    if (byMarker)
                    {
                        markers.Add(argument);
                    }
                    else
                    {
                        registered.Add(argument.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                    }
                }
            }
        }

        return (registered, markers);
    }

    private static bool MatchesAny(INamedTypeSymbol contract, List<ITypeSymbol> markers)
    {
        foreach (var marker in markers)
        {
            if (contract.AllInterfaces.Any(x => SymbolEqualityComparer.Default.Equals(x, marker)))
            {
                return true;
            }

            for (var type = (INamedTypeSymbol?)contract; type is not null; type = type.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(type, marker))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool NamesTypeArguments(ExpressionSyntax expression) =>
        expression switch
        {
            GenericNameSyntax => true,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax } => true,
            MemberBindingExpressionSyntax { Name: GenericNameSyntax } => true,
            _ => false,
        };

    private static bool Matches(INamedTypeSymbol? definition, INamedTypeSymbol? handlerInterface) =>
        handlerInterface is not null && SymbolEqualityComparer.Default.Equals(definition, handlerInterface);

    private sealed class ContractKind
    {
        public static readonly ContractKind Job = new("IJob", "IJobHandler");
        public static readonly ContractKind Message = new("IMessage", "IMessageHandler");

        private ContractKind(string markerName, string handlerName)
        {
            MarkerName = markerName;
            HandlerName = handlerName;
        }

        public string MarkerName { get; }

        public string HandlerName { get; }
    }

    private sealed class Unhandled
    {
        public Unhandled(INamedTypeSymbol contract, string fullName, ContractKind kind)
        {
            Contract = contract;
            FullName = fullName;
            Kind = kind;
        }

        public INamedTypeSymbol Contract { get; }

        public string FullName { get; }

        public ContractKind Kind { get; }
    }
}
