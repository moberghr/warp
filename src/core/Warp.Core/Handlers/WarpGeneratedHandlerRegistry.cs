using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core.Handlers;

/// <summary>
/// Drop-off point for the Warp source generator. Each consumer assembly with
/// <c>Warp.SourceGenerator</c> referenced emits a <c>[ModuleInitializer]</c> that
/// pushes its handler/behavior DI registrations here at assembly load, and
/// <c>AddWarp</c> replays them onto the user's <see cref="IServiceCollection"/>.
/// </summary>
public static class WarpGeneratedHandlerRegistry
{
    private static readonly Lock _gate = new();
    private static readonly List<Action<IServiceCollection>> _registrations = [];
    private static readonly ConcurrentDictionary<Type, GeneratedJobDispatch> _jobDispatches = new();
    private static readonly ConcurrentDictionary<Type, byte> _jobContracts = new();

    public static void Add(Action<IServiceCollection> register)
    {
        ArgumentNullException.ThrowIfNull(register);

        lock (_gate)
        {
            _registrations.Add(register);
        }
    }

    /// <summary>
    /// Registers the generated, typed dispatch of one job or message type. Several assemblies may
    /// declare handlers for one message type; their dispatches are equivalent, so the first is kept.
    /// </summary>
    public static void AddJobDispatch(Type messageType, GeneratedJobDispatch dispatch)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(dispatch);

        _jobDispatches.TryAdd(messageType, dispatch);
    }

    /// <summary>
    /// Records the job contracts (<c>IJob</c> types, handled or not; a generic one as its definition) one assembly
    /// declares. Called by the generated module initializer; read at registration time by registrations that select
    /// job types by a host's marker type (a bridge's <c>AddBridgeSendAll&lt;TMarker&gt;</c>).
    /// </summary>
    public static void AddJobContracts(IEnumerable<Type> jobTypes)
    {
        ArgumentNullException.ThrowIfNull(jobTypes);

        foreach (var jobType in jobTypes)
        {
            _jobContracts.TryAdd(jobType, 0);
        }
    }

    internal static IReadOnlyCollection<Type> JobContracts => [.. _jobContracts.Keys];

    internal static bool TryGetJobDispatch(Type messageType, out GeneratedJobDispatch dispatch) =>
        _jobDispatches.TryGetValue(messageType, out dispatch!);

    internal static void ApplyAll(IServiceCollection services)
    {
        Action<IServiceCollection>[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _registrations];
        }

        foreach (var register in snapshot)
        {
            register(services);
        }
    }
}
