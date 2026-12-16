using System.Diagnostics.CodeAnalysis;
using Warp.Core.Services;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Counter keys of refused ingest requests (§8.27): <c>clientreject:{reason}:{origin}:h1:{hour}</c>, a family of its own
/// (disjoint first segment). Hourly, with no lifetime total, so a fixed site drops out of the dashboard
/// after a day; <c>StatisticRollup</c> rolls and removes the rows like any other series. The origin is percent-escaped rather than base64: SQL Server compares keys
/// ignoring case.
/// </summary>
internal static class ClientIngestRejectionKeys
{
    public const string Prefix = "clientreject";

    private static readonly Dictionary<ClientIngestRejection, string> Tokens = new()
    {
        [ClientIngestRejection.OriginNotAllowed] = "origin-not-allowed",
        [ClientIngestRejection.OriginMissing] = "origin-missing",
        [ClientIngestRejection.UnknownKey] = "unknown-key",
        [ClientIngestRejection.InvalidName] = "invalid-name",
        [ClientIngestRejection.TooManyNames] = "too-many-names",
        [ClientIngestRejection.RateLimited] = "rate-limited",
        [ClientIngestRejection.TooLarge] = "too-large",
        [ClientIngestRejection.Malformed] = "malformed",
    };

    public static string Token(ClientIngestRejection reason) => Tokens.GetValueOrDefault(reason, "unknown");

    public static string Build(ClientIngestRejection reason, string origin, DateTime now)
        => $"{Prefix}:{Token(reason)}:{Uri.EscapeDataString(origin)}{MetricTiers.Suffix(MetricTier.Hourly, now, fineMinutes: 5)}";

    public static bool TryParse(string key, out ClientIngestRejection reason, [NotNullWhen(true)] out string? origin, out DateTime bucketStart)
        => TryParse(key, out reason, out origin, out _, out bucketStart);

    /// <summary>Also a key that <c>StatisticRollup</c> rolled to a daily bucket.</summary>
    public static bool TryParse(string key, out ClientIngestRejection reason, [NotNullWhen(true)] out string? origin, out MetricTier tier, out DateTime bucketStart)
    {
        tier = default;
        reason = default;
        origin = null;
        bucketStart = default;
        var parts = key.Split(':');
        if (parts.Length != 5 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        reason = Tokens
            .Where(x => string.Equals(x.Value, parts[1], StringComparison.Ordinal))
            .Select(x => x.Key)
            .FirstOrDefault();
        origin = Uri.UnescapeDataString(parts[2]);

        return reason != default && MetricTiers.TryParse(parts[3], parts[4], out tier, out bucketStart);
    }
}
