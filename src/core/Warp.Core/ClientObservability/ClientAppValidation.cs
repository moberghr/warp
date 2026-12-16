using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace Warp.Core.ClientObservability;

/// <summary>Limits, normalization and key generation for the frontend applications managed in the dashboard (§8.27).</summary>
public static class ClientAppValidation
{
    /// <summary>What every generated key starts with, so a key is recognizable in a bundle, a log or a search.</summary>
    public const string KeyPrefix = "warp_pk_";

    public const int MaxNameLength = 200;

    public const int MaxLabelLength = 100;

    public const int MaxIngestUrlLength = 500;

    /// <summary>The stored length of all origins of one application together.</summary>
    public const int MaxOriginsLength = 4000;

    /// <summary>Applications and keys are read whole into every ingest process's memory, so both are capped.</summary>
    public const int MaxApps = 200;

    public const int MaxKeysPerApp = 20;

    private const int KeyRandomCharacters = 32;

    // The prefix and the first four random characters: enough to tell keys apart in a log line.
    private const int LoggedKeyCharacters = 12;

    /// <summary>
    /// A new key: <see cref="KeyPrefix"/> and 128 random bits in lowercase hex. One letter case only, so a database
    /// with a case-insensitive collation cannot take two keys for one.
    /// </summary>
    public static string GenerateKey() => KeyPrefix + RandomNumberGenerator.GetHexString(KeyRandomCharacters, lowercase: true);

    /// <summary>The part of a key an audit line may carry.</summary>
    public static string LoggedKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return key.Length > LoggedKeyCharacters ? key[..LoggedKeyCharacters] : key;
    }

    public static bool TryNormalizeName(string? value, [NotNullWhen(true)] out string? name, [NotNullWhen(false)] out string? error)
    {
        name = null;
        error = null;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "The application needs a name.";

            return false;
        }

        if (trimmed.Length > MaxNameLength)
        {
            error = $"The name is longer than {MaxNameLength} characters.";

            return false;
        }

        if (trimmed.Any(char.IsControl))
        {
            error = "The name contains a control character.";

            return false;
        }

        name = trimmed;

        return true;
    }

    public static bool TryNormalizeLabel(string? value, out string? label, [NotNullWhen(false)] out string? error)
    {
        error = null;
        label = value?.Trim();
        if (string.IsNullOrEmpty(label))
        {
            label = null;

            return true;
        }

        if (label.Length > MaxLabelLength || label.Any(char.IsControl))
        {
            error = $"The label must be at most {MaxLabelLength} characters, on one line.";

            return false;
        }

        return true;
    }

    /// <summary>
    /// Normalizes origins to what a browser sends in its <c>Origin</c> header: lowercase scheme and host, punycode, no
    /// default port. Blank entries are skipped. A path or a wildcard is refused: neither would ever match.
    /// </summary>
    public static bool TryNormalizeOrigins(IEnumerable<string?>? values, out IReadOnlyList<string> origins, [NotNullWhen(false)] out string? error)
    {
        origins = [];
        error = null;
        var result = new List<string>();
        foreach (var value in values ?? [])
        {
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (!TryParseHttpUrl(trimmed, out var uri)
                || trimmed.Contains('*', StringComparison.Ordinal)
                || !string.Equals(uri.PathAndQuery, "/", StringComparison.Ordinal)
                || uri.Fragment.Length > 0)
            {
                error = $"'{trimmed}' is not an origin. Use scheme, host and port only, such as https://shop.example.com.";

                return false;
            }

            var origin = Origin(uri);
            if (!result.Contains(origin, StringComparer.Ordinal))
            {
                result.Add(origin);
            }
        }

        if (string.Join('\n', result).Length > MaxOriginsLength)
        {
            error = $"The origins are longer than {MaxOriginsLength} characters together.";

            return false;
        }

        origins = result;

        return true;
    }

    /// <summary>
    /// Normalizes the public URL of the ingest endpoint. Null or blank is valid and means "not set". The URL of the
    /// script (<c>.../client.js</c>) is accepted and cut back to the endpoint.
    /// </summary>
    public static bool TryNormalizeIngestUrl(string? value, out string? url, [NotNullWhen(false)] out string? error)
    {
        const string script = "/client.js";

        url = null;
        error = null;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        if (!TryParseHttpUrl(trimmed, out var uri) || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = $"'{trimmed}' is not an ingest URL. Use the full address of the endpoint, such as https://api.example.com/warp/ingest.";

            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(script, StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^script.Length];
        }

        url = Origin(uri) + path;
        if (url.Length > MaxIngestUrlLength)
        {
            url = null;
            error = $"The ingest URL is longer than {MaxIngestUrlLength} characters.";

            return false;
        }

        return true;
    }

    internal static string? JoinOrigins(IReadOnlyList<string> origins) => origins.Count == 0 ? null : string.Join('\n', origins);

    internal static string[] SplitOrigins(string? origins) => origins?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string Origin(Uri uri)
    {
        // IdnHost drops the brackets of an IPv6 address.
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        var port = uri.IsDefaultPort ? string.Empty : string.Create(CultureInfo.InvariantCulture, $":{uri.Port}");

        return $"{uri.Scheme}://{host.ToLowerInvariant()}{port}";
    }

    private static bool TryParseHttpUrl(string value, [NotNullWhen(true)] out Uri? uri)
        => Uri.TryCreate(value, UriKind.Absolute, out uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            && uri.UserInfo.Length == 0
            && uri.Host.Length > 0;
}
