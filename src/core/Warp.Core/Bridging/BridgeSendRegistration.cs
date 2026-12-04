namespace Warp.Core.Bridging;

// One sent type: where it goes and the handler factory the startup check recognises as the bridge's own.
internal sealed class BridgeSendRegistration
{
    public BridgeSendRegistration(Type jobType, string brokerKind, string address, BridgeSendOptions options)
    {
        JobType = jobType;
        BrokerKind = brokerKind;
        Address = address;
        Options = options;
    }

    public Type JobType { get; }

    public string BrokerKind { get; }

    public string Address { get; }

    public BridgeSendOptions Options { get; }

    public Func<IServiceProvider, object>? HandlerFactory { get; set; }
}
