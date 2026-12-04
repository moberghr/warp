namespace Warp.Bridge.Sqs;

internal static class SqsTraceContext
{
    // X-Ray: Root=1-{8 hex epoch}-{24 hex};Parent={16 hex};Sampled=1 → W3C traceparent. The trace id is the 32 hex
    // digits of the root without the version and dashes. Null when the header is missing or malformed.
    public static string? AwsTraceHeaderToTraceParent(string? header)
    {
        if (string.IsNullOrEmpty(header))
        {
            return null;
        }

        string? root = null;
        string? parent = null;
        var sampled = false;
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var key = part[..separator];
            var value = part[(separator + 1)..];
            if (string.Equals(key, "Root", StringComparison.Ordinal))
            {
                root = value;
            }
            else if (string.Equals(key, "Parent", StringComparison.Ordinal))
            {
                parent = value;
            }
            else if (string.Equals(key, "Sampled", StringComparison.Ordinal))
            {
                sampled = string.Equals(value, "1", StringComparison.Ordinal);
            }
        }

        var rootParts = root?.Split('-');
        if (rootParts is not { Length: 3 } || rootParts[1].Length != 8 || rootParts[2].Length != 24 || parent is not { Length: 16 })
        {
            return null;
        }

        return $"00-{rootParts[1]}{rootParts[2]}-{parent}-{(sampled ? "01" : "00")}".ToLowerInvariant();
    }
}
