using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

// The bridge's handler for a sent type: one job, one broker send. A failed send throws, so retry, Decide and the
// Failed state apply as to any job. The target facts go on the job context's metadata, which the worker saves
// with the job's final state (success, failure, cancel).
internal sealed class BridgeSendHandler<T> : IJobHandler<T>
    where T : class, IJob
{
    private readonly IBridgeBroker _broker;
    private readonly BridgeSendRegistration _registration;
    private readonly IJobContext _jobContext;

    public BridgeSendHandler(IBridgeBroker broker, BridgeSendRegistration registration, IJobContext jobContext)
    {
        _broker = broker;
        _registration = registration;
        _jobContext = jobContext;
    }

    public async Task HandleAsync(T message, CancellationToken cancellationToken)
    {
        var endpoint = _broker.Describe(_registration.Address);
        _jobContext.Metadata[BridgeMetadataKeys.TargetKind] = endpoint.Kind;
        _jobContext.Metadata[BridgeMetadataKeys.TargetAddress] = endpoint.Address;

        var outgoing = new BridgeOutgoingMessage
        {
            Body = JsonSerializer.Serialize(message),
            Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [_registration.Options.TypeAttributeName] = _registration.Options.TypeAttributeValue,
                [BridgeAttributeNames.WarpMessageId] = _jobContext.JobId.ToString(),
                [BridgeAttributeNames.TraceParent] = BridgeTrace.CurrentTraceParent(_jobContext.TraceId),
            },
        };

        var result = await _broker.SendAsync(_registration.Address, outgoing, cancellationToken);
        if (result.MessageId is { } messageId)
        {
            _jobContext.Metadata[BridgeMetadataKeys.TargetMessageId] = messageId;
        }
    }
}
