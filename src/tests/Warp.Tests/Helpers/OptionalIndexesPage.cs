using Shouldly;

namespace Warp.Tests.Helpers;

/// <summary>
/// The statements of <c>website/docs/operations/optional-indexes.md</c>, as the page prints them, so a test can run them
/// and the page cannot drift from what works.
/// </summary>
internal static class OptionalIndexesPage
{
    /// <summary>The code after <paramref name="heading"/> (a SQL comment line), up to the end of its code block.</summary>
    public static string Statement(string heading)
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Docs", "optional-indexes.md")).ReplaceLineEndings("\n");
        var start = page.IndexOf(heading, StringComparison.Ordinal);
        start.ShouldBeGreaterThan(0, heading);

        return page[(start + heading.Length)..].Split("\n```", 2)[0].Trim();
    }
}
