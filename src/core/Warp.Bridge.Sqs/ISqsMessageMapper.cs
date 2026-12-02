namespace Warp.Bridge.Sqs;

/// <summary>Turns a received message into a job. Built with <see cref="SqsMappers"/>.</summary>
public interface ISqsMessageMapper
{
    /// <summary>Maps <paramref name="message"/>; must not throw for a malformed message.</summary>
    SqsMapResult Map(SqsInboundMessage message);
}
