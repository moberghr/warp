using System.ComponentModel;

namespace Warp.Core.Adapters;

/// <summary>
/// Decides which captured header values are stored as <c>***</c>, for every place Warp captures headers: outbound
/// adapter calls, inbound endpoint calls and webhook attempt responses. A header is hidden when its name is in the
/// caller's redacted names, or when its name contains one of the caller's redacted name parts, both ignoring case.
/// </summary>
/// <remarks>
/// A seam for Warp's own packages, not for applications: an application configures the names and name parts on its
/// capture options. Hidden from IntelliSense for that reason.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CapturedHeaderRedaction
{
    /// <summary>The value stored in place of a hidden header's value.</summary>
    public const string Mask = "***";

    /// <summary>
    /// The name parts every capture option starts with: <c>authorization</c>, <c>token</c>, <c>secret</c>, <c>key</c>,
    /// <c>password</c>, <c>signature</c>, <c>cookie</c> and <c>credential</c>.
    /// </summary>
    public static IReadOnlyList<string> DefaultNameParts { get; } =
    [
        "authorization",
        "token",
        "secret",
        "key",
        "password",
        "signature",
        "cookie",
        "credential",
    ];

    /// <summary>Whether the value of the header <paramref name="headerName"/> is stored as <see cref="Mask"/>.</summary>
    /// <param name="headerName">The header's name.</param>
    /// <param name="redactedHeaders">Header names to hide, compared as the set compares them.</param>
    /// <param name="redactedNameParts">Name parts: a header whose name contains one of them, ignoring case, is hidden.</param>
    /// <returns><see langword="true"/> when the value is hidden.</returns>
    public static bool Hides(string headerName, ISet<string> redactedHeaders, IEnumerable<string> redactedNameParts)
    {
        ArgumentNullException.ThrowIfNull(headerName);
        ArgumentNullException.ThrowIfNull(redactedHeaders);
        ArgumentNullException.ThrowIfNull(redactedNameParts);

        return redactedHeaders.Contains(headerName)
            || redactedNameParts.Any(x => headerName.Contains(x, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The headers as <c>Name: value</c> lines, hidden values as <see cref="Mask"/>, cut to <paramref name="maxBytes"/>
    /// UTF-8 bytes on a character boundary.
    /// </summary>
    /// <param name="headers">The headers to write.</param>
    /// <param name="redactedHeaders">Header names to hide.</param>
    /// <param name="redactedNameParts">Name parts that hide a header whose name contains one.</param>
    /// <param name="maxBytes">The most UTF-8 bytes of the result, a cut marker included.</param>
    /// <returns>The captured text.</returns>
    public static string Redact(
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers,
        ISet<string> redactedHeaders,
        IEnumerable<string> redactedNameParts,
        int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(headers);

        var lines = headers.Select(x => $"{x.Key}: {(Hides(x.Key, redactedHeaders, redactedNameParts) ? Mask : string.Join(", ", x.Value))}");

        return HttpCaptureHelpers.TruncateToBytes(string.Join('\n', lines), maxBytes);
    }
}
