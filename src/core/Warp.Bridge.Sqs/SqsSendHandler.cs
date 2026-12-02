using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Warp.Core;
using Warp.Core.Handlers;

namespace Warp.Bridge.Sqs;

// The bridge's handler for a sent type: one job, one SendMessage. A failed send throws, so retry, Decide and
// the Failed state apply as to any job.
internal sealed class SqsSendHandler<T> : IJobHandler<T>
    where T : class, IJob
{
    private readonly IAmazonSQS _sqs;
    private readonly SqsSendTarget<T> _target;
    private readonly IJobContext _jobContext;

    public SqsSendHandler(IAmazonSQS sqs, SqsSendTarget<T> target, IJobContext jobContext)
    {
        _sqs = sqs;
        _target = target;
        _jobContext = jobContext;
    }

    public async Task HandleAsync(T message, CancellationToken cancellationToken)
    {
        var request = new SendMessageRequest
        {
            QueueUrl = _target.QueueUrl,
            MessageBody = JsonSerializer.Serialize(message),
            MessageAttributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal)
            {
                [_target.TypeAttributeName] = StringAttribute(_target.TypeAttributeValue),
                [SqsAttributeNames.WarpMessageId] = StringAttribute(_jobContext.JobId.ToString()),
                [SqsAttributeNames.TraceParent] = StringAttribute(SqsTraceContext.CurrentTraceParent(_jobContext.TraceId)),
            },
        };

        await _sqs.SendMessageAsync(request, cancellationToken);
    }

    private static MessageAttributeValue StringAttribute(string value) =>
        new()
        {
            DataType = "String",
            StringValue = value,
        };
}
