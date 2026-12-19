namespace Warp.Core;

// The queue a job lands on when nothing names one, and the "empty means default" rule a wake or a meter applies to a
// row's queue. A caller that knows the configuration resolves to WarpConfiguration.DefaultQueue instead (JobStaging,
// BatchPublisher): the literal is only the last fallback.
internal static class WarpQueues
{
    public const string Default = "default";

    public static string OrDefault(string? queue) => string.IsNullOrEmpty(queue) ? Default : queue;
}
