namespace Warp.Core.Data.Entities;

/// <summary>
/// When an issue (§8.29) was first seen in one release of one application. Written by <c>ErrorGroupAggregator</c> for
/// every occurrence that carries a version, at most 50 per issue: a browser sends its own release, so it is not
/// bounded. Deleted with its <see cref="ErrorGroup"/>.
/// </summary>
public class ErrorGroupRelease
{
    public Guid Id { get; set; } = WarpId.Next();

    public Guid ErrorGroupId { get; set; }

    /// <summary>The application of the occurrence; empty when it had none.</summary>
    public string Application { get; set; } = string.Empty;

    public string Release { get; set; } = string.Empty;

    public DateTime FirstSeenAt { get; set; }
}
