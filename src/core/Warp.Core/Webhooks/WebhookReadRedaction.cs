using System.Text;
using System.Text.Json;
using Warp.Core.Adapters;

namespace Warp.Core.Webhooks;

/// <summary>
/// What a read of a stored delivery hides: the header names in <see cref="Names"/>, any header whose name contains one of
/// <see cref="NameParts"/> (both ignoring case), and the user-info, query and fragment of the receiver URL. Set per
/// process through <see cref="WarpWebhookOptions.RedactedHeaders"/> and <see cref="WarpWebhookOptions.RedactedHeaderNameParts"/>.
/// The executor sends the stored values unchanged, and uses <see cref="NameParts"/> again to hide the response headers
/// it captures for an attempt, so set the parts on every process that executes webhook attempts as well as where the
/// dashboard runs.
/// </summary>
internal sealed class WebhookReadRedaction
{
    internal const string Mask = "***";

    internal static readonly string[] DefaultNames =
    [
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Set-Cookie",
        "X-Api-Key",
    ];

    internal static readonly IReadOnlyList<string> DefaultNameParts = CapturedHeaderRedaction.DefaultNameParts;

    public WebhookReadRedaction()
    {
        Names = new HashSet<string>(DefaultNames, StringComparer.OrdinalIgnoreCase);
        NameParts = [.. DefaultNameParts];
    }

    internal static WebhookReadRedaction Default { get; } = new();

    internal IReadOnlySet<string> Names { get; private set; }

    internal IReadOnlyList<string> NameParts { get; private set; }

    internal void ReplaceNames(IEnumerable<string> names) => Names = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    internal void ReplaceNameParts(IEnumerable<string> parts) => NameParts = [.. parts.Distinct(StringComparer.OrdinalIgnoreCase)];

    internal bool Hides(string headerName)
        => Names.Contains(headerName)
            || NameParts.Any(x => headerName.Contains(x, StringComparison.OrdinalIgnoreCase));

    // Replaces each hidden header's value with the fixed mask, never a part of the value. A blob that does not parse
    // as a string map is dropped whole: nothing in it can be told apart from a header to hide.
    internal string? RedactHeaders(string? headersJson)
    {
        if (string.IsNullOrWhiteSpace(headersJson))
        {
            return null;
        }

        Dictionary<string, string>? headers;
        try
        {
            headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        foreach (var key in headers.Keys.Where(Hides).ToArray())
        {
            headers[key] = Mask;
        }

        return JsonSerializer.Serialize(headers);
    }

    // An adapter request summary is "METHOD url": the URL part is masked like MaskUrl; anything else is kept.
    internal static string? MaskRequestSummary(string? summary)
    {
        if (string.IsNullOrEmpty(summary))
        {
            return summary;
        }

        var space = summary.IndexOf(' ', StringComparison.Ordinal);

        return space < 0 ? MaskUrl(summary) : string.Concat(summary.AsSpan(0, space + 1), MaskUrl(summary[(space + 1)..]));
    }

    // Scheme, host, port and path as stored; user-info, query and fragment each become the mask. A value that is not
    // an absolute URL is masked whole (SendAsync accepts only absolute http(s) URLs, so that is a hand-written row).
    internal static string MaskUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return Mask;
        }

        var builder = new StringBuilder()
            .Append(uri.Scheme)
            .Append(Uri.SchemeDelimiter);

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            builder
                .Append(Mask)
                .Append('@');
        }

        builder
            .Append(uri.Authority)
            .Append(uri.AbsolutePath);

        if (uri.Query.Length > 0)
        {
            builder
                .Append('?')
                .Append(Mask);
        }

        if (uri.Fragment.Length > 0)
        {
            builder
                .Append('#')
                .Append(Mask);
        }

        return builder.ToString();
    }
}
