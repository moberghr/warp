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
    private readonly BridgeSendRecorder _stats;
    private readonly TimeProvider _time;

    public BridgeSendHandler(IBridgeBroker broker, BridgeSendRegistration registration, IJobContext jobContext, BridgeSendRecorder stats, TimeProvider time)
    {
        _broker = broker;
        _registration = registration;
        _jobContext = jobContext;
        _stats = stats;
        _time = time;
    }

    public async Task HandleAsync(T message, CancellationToken cancellationToken)
    {
        var endpoint = _broker.Describe(_registration.Address);

        // Packed before the target facts are added (they are Warp's own keys and would be left out anyway).
        var carried = _registration.Options.CarryMetadata ? BridgeMetadataCarry.Pack(_jobContext.Metadata) : null;
        _jobContext.Metadata[BridgeMetadataKeys.TargetKind] = endpoint.Kind;
        _jobContext.Metadata[BridgeMetadataKeys.TargetAddress] = endpoint.Address;

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [_registration.Options.TypeAttributeName] = _registration.Options.TypeAttributeValue!,
            [BridgeAttributeNames.WarpMessageId] = _jobContext.JobId.ToString(),
            [BridgeAttributeNames.TraceParent] = BridgeTrace.CurrentTraceParent(_jobContext.TraceId),
        };
        if (carried is not null)
        {
            attributes[BridgeAttributeNames.WarpMetadata] = carried;
        }

        var outgoing = new BridgeOutgoingMessage
        {
            Body = JsonSerializer.Serialize(message),
            Attributes = attributes,
        };

        // Counted per target for the Queues page: an in-memory add, written later off the job (BridgeSendStatsFlusher).
        // A send cancelled by a shutdown is not counted: it is neither sent nor a failure of the target.
        var started = _time.GetTimestamp();
        BridgeSendResult result;
        try
        {
            result = await _broker.SendAsync(_registration.Address, outgoing, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            _stats.Record(new BridgeSendSample(endpoint.Kind, endpoint.Address, Succeeded: false, _time.GetElapsedTime(started).TotalMilliseconds, _time.GetUtcNow().UtcDateTime));
            throw;
        }

        _stats.Record(new BridgeSendSample(endpoint.Kind, endpoint.Address, Succeeded: true, _time.GetElapsedTime(started).TotalMilliseconds, _time.GetUtcNow().UtcDateTime)
        {
            JobId = _jobContext.JobId,
            MessageId = result.MessageId,
            TypeName = _registration.Options.TypeAttributeValue,
        });
        if (result.MessageId is { } messageId)
        {
            _jobContext.Metadata[BridgeMetadataKeys.TargetMessageId] = messageId;
        }
    }
}
