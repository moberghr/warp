namespace Warp.Core.Bridging;

// Column lengths of ReceivedMessage's list columns, shared by the model and the listener that fills them.
internal static class ReceivedMessageLimits
{
    // A queue id is 16 hex characters (BridgeQueueKeys.QueueId); room for a future kind's longer id.
    public const int QueueId = 32;

    // An SQS message id is a UUID; other brokers' ids are longer but bounded.
    public const int MessageId = 256;

    public const int TypeName = 256;
}
