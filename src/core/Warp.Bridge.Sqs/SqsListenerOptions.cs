namespace Warp.Bridge.Sqs;

/// <summary>One inbound listener. Configured in <c>AddSqsListener</c>.</summary>
public sealed class SqsListenerOptions
{
    internal SqsListenerOptions(string queueUrl)
    {
        QueueUrl = queueUrl;
    }

    /// <summary>The SQS queue the listener receives from.</summary>
    public string QueueUrl { get; }

    /// <summary>The Warp queue the jobs go to (null: the default queue).</summary>
    public string? Queue { get; set; }

    /// <summary>Turns each message into a job. Required.</summary>
    public ISqsMessageMapper? Mapper { get; set; }

    /// <summary>Background-service name, shown in the dashboard; defaults to <c>sqs:{queue name}</c>.</summary>
    public string? Name { get; set; }

    /// <summary>Long-poll wait, 0–20 seconds. Default 20.</summary>
    public int WaitTimeSeconds { get; set; } = 20;

    /// <summary>Messages per receive, 1–10. Default 10.</summary>
    public int MaxMessages { get; set; } = 10;

    /// <summary>Pause after a failed receive before the next one. Default 5 seconds.</summary>
    public TimeSpan ErrorDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal Action<SqsInboundMessage, IDictionary<string, object>>? MetadataHook { get; private set; }

    internal string ResolvedName => Name ?? $"sqs:{QueueUrl[(QueueUrl.LastIndexOf('/') + 1)..]}";

    /// <summary>Adds job metadata from each mapped message (a tenant, for example), after its attributes are copied.</summary>
    public void Metadata(Action<SqsInboundMessage, IDictionary<string, object>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        MetadataHook = configure;
    }

    internal void Validate()
    {
        if (Mapper is null)
        {
            throw new InvalidOperationException($"SQS listener '{ResolvedName}' needs a Mapper (see SqsMappers).");
        }

        if (WaitTimeSeconds is < 0 or > 20)
        {
            throw new InvalidOperationException($"SQS listener '{ResolvedName}': WaitTimeSeconds must be 0–20.");
        }

        if (MaxMessages is < 1 or > 10)
        {
            throw new InvalidOperationException($"SQS listener '{ResolvedName}': MaxMessages must be 1–10.");
        }
    }
}
