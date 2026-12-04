using Microsoft.Extensions.DependencyInjection;

namespace Warp.Core.Bridging;

// One sent type: where it goes and the handler factory the startup check recognises as the bridge's own. Marker is the
// SendAll marker that selected the type (null for an explicit Send<T>); Descriptors are the service registrations it
// added, so an explicit Send<T> of the same type can take its place.
internal sealed class BridgeSendRegistration
{
    public BridgeSendRegistration(Type jobType, string brokerKind, string address, BridgeSendOptions options, Type? marker = null)
    {
        JobType = jobType;
        BrokerKind = brokerKind;
        Address = address;
        Options = options;
        Marker = marker;
    }

    public Type JobType { get; }

    public string BrokerKind { get; }

    public string Address { get; }

    public BridgeSendOptions Options { get; }

    public Type? Marker { get; }

    public Func<IServiceProvider, object>? HandlerFactory { get; set; }

    public List<ServiceDescriptor> Descriptors { get; } = [];
}
