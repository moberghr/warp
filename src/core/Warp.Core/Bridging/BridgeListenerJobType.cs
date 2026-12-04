using Warp.Core.Services;

namespace Warp.Core.Bridging;

// One job type a listener produces, as the topology names job types (TopologyGraphBuilder.NormalizeTypeName of the
// assembly-qualified name): from this process's registration, or from the row a server wrote for it.
internal sealed record BridgeListenerJobType(string Listener, string Kind, string Address, string JobType)
{
    public static IEnumerable<BridgeListenerJobType> Of(BridgeListenerRegistration listener) =>
        listener.JobTypes.Select(x => new BridgeListenerJobType(listener.Name, listener.Kind, listener.Address, NameOf(x)));

    public static string NameOf(Type jobType) =>
        TopologyGraphBuilder.NormalizeTypeName(jobType.AssemblyQualifiedName ?? jobType.FullName ?? jobType.Name);
}
