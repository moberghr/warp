using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core.Handlers;

/// <summary>
/// Drop-off point for the job side of Warp's source generator: each assembly built with it hands over the
/// dispatch of its job and message types, and its job contracts, when it loads.
/// </summary>
public static class WarpGeneratedHandlerRegistry
{
    private static readonly ConcurrentDictionary<Type, GeneratedJobDispatch> _jobDispatches = new();
    private static readonly ConcurrentDictionary<Type, byte> _jobContracts = new();

    /// <summary>
    /// Hands one assembly's handler and behaviour registrations to <see cref="WarpGeneratedMediatorRegistry"/>.
    /// Assemblies compiled against Warp 10 or earlier call it.
    /// </summary>
    public static void Add(Action<IServiceCollection> register)
    {
        WarpGeneratedMediatorRegistry.Add(register);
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
}
