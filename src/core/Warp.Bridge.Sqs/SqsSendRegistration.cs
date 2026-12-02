namespace Warp.Bridge.Sqs;

internal sealed record SqsSendRegistration(Type JobType, Type HandlerInterface, Type BridgeHandler);
