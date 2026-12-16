using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Warp.Core.ClientObservability;

/// <summary>
/// How a browser frontend is identified (§8.27): by the name its page sends (<c>data-app</c>), or, without one, by the host
/// of its origin behind a marker that no name can start with.
/// </summary>
internal static class ClientFrontend
{
    // Neither the marker nor what replaces ':' may be a separator of a counter key: the application is a segment of them
    // and is read back from there.
    private const char Marker = '~';

    public const int MaxNameLength = 100;

    public const int MaxOriginLength = 200;

    /// <summary>Whether <paramref name="application"/> is the stored form of a frontend that sends no name.</summary>
    public static bool IsUnnamed(string application) => application.StartsWith(Marker);

    /// <summary>The stored application of a frontend that sends no name: <c>https://shop.test:8443</c> is <c>~shop.test~8443</c>.</summary>
    public static string Unnamed(string normalizedOrigin)
        => Marker + normalizedOrigin[(normalizedOrigin.IndexOf("://", StringComparison.Ordinal) + 3)..].Replace(':', Marker);

    /// <summary>1 to <see cref="MaxNameLength"/> ASCII letters, digits, spaces, dots, underscores and hyphens, with a letter or digit at both ends.</summary>
    public static bool IsValidName([NotNullWhen(true)] string? name)
        => name is { Length: > 0 and <= MaxNameLength }
            && char.IsAsciiLetterOrDigit(name[0])
            && char.IsAsciiLetterOrDigit(name[^1])
            && name.All(x => char.IsAsciiLetterOrDigit(x) || x is ' ' or '.' or '_' or '-');

    /// <summary>
    /// Normalizes an origin to what a browser sends in its <c>Origin</c> header: lowercase scheme and host, punycode, no
    /// default port. A path or a wildcard is refused: neither would ever match.
    /// </summary>
    public static bool TryNormalizeOrigin(string? value, [NotNullWhen(true)] out string? origin)
    {
        origin = null;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || trimmed.Contains('*', StringComparison.Ordinal)
            || !TryParseHttpUrl(trimmed, out var uri)
            || !string.Equals(uri.PathAndQuery, "/", StringComparison.Ordinal)
            || uri.Fragment.Length > 0)
        {
            return false;
        }

        var result = Origin(uri);
        if (result.Length > MaxOriginLength)
        {
            return false;
        }

        origin = result;

        return true;
    }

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
