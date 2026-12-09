using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;

namespace Warp.Tests.Bridge.Aws;

// A real client against the emulator whose deletes can be dropped: the listener commits, the delete "succeeds",
// and the message comes back, which is SQS redelivering after a lost delete.
internal sealed class SqsClientWithDroppedDeletes : AmazonSQSClient
{
    public SqsClientWithDroppedDeletes(AmazonSQSClient emulatorClient)
        : base(new BasicAWSCredentials("test", "test"), (AmazonSQSConfig)emulatorClient.Config)
    {
    }

    public bool DropDeletes { get; set; }

    public override Task<DeleteMessageBatchResponse> DeleteMessageBatchAsync(DeleteMessageBatchRequest request, CancellationToken cancellationToken = default)
    {
        if (!DropDeletes)
        {
            return base.DeleteMessageBatchAsync(request, cancellationToken);
        }

        return Task.FromResult(new DeleteMessageBatchResponse
        {
            Successful = [.. request.Entries.Select(x => new DeleteMessageBatchResultEntry { Id = x.Id })],
            Failed = [],
        });
    }
}
