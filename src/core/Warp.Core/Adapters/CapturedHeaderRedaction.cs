using System.ComponentModel;
using Warp.Core.Webhooks;

namespace Warp.Core.Adapters;

/// <summary>
/// Decides which captured header values are stored as <c>***</c>, for every place Warp captures headers: outbound
/// adapter calls, inbound endpoint calls and webhook attempt responses. A header is hidden when its name is in the
/// caller's redacted set, or when its name contains <c>authorization</c>, <c>token</c>, <c>secret</c>, <c>key</c>,
/// <c>password</c>, <c>signature</c>, <c>cookie</c> or <c>credential</c>, ignoring case.
/// </summary>
/// <remarks>
/// A seam for Warp's own packages, not for applications: an application configures the redacted set on its
/// capture options. Hidden from IntelliSense for that reason.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CapturedHeaderRedaction
{
    /// <summary>The value stored in place of a hidden header's value.</summary>
    public const string Mask = "***";

    /// <summary>Whether the value of the header <paramref name="headerName"/> is stored as <see cref="Mask"/>.</summary>
    /// <param name="headerName">The header's name.</param>
    /// <param name="redactedHeaders">The caller's redacted header names.</param>
    /// <returns><see langword="true"/> when the value is hidden.</returns>
    public static bool Hides(string headerName, ISet<string> redactedHeaders)
    {
        ArgumentNullException.ThrowIfNull(headerName);
        ArgumentNullException.ThrowIfNull(redactedHeaders);

        return redactedHeaders.Contains(headerName)
            || WebhookReadRedaction.DefaultNameParts.Any(x => headerName.Contains(x, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The headers as <c>Name: value</c> lines, hidden values as <see cref="Mask"/>, cut to <paramref name="maxBytes"/>
    /// UTF-8 bytes on a character boundary.
    /// </summary>
    /// <param name="headers">The headers to write.</param>
    /// <param name="redactedHeaders">The caller's redacted header names.</param>
    /// <param name="maxBytes">The most UTF-8 bytes of the result, a cut marker included.</param>
    /// <returns>The captured text.</returns>
    public static string Redact(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers, ISet<string> redactedHeaders, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(headers);

        var lines = headers.Select(x => $"{x.Key}: {(Hides(x.Key, redactedHeaders) ? Mask : string.Join(", ", x.Value))}");

        return HttpCaptureHelpers.TruncateToBytes(string.Join('\n', lines), maxBytes);
    }
}
