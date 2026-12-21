namespace Warp.Core.Models;

/// <summary>One server's report of an <see cref="UnhandledJobTypeModel"/>, taken when the server started.</summary>
public sealed class UnhandledJobTypeServerModel
{
    public string Server { get; set; } = string.Empty;

    public string? Version { get; set; }

    /// <summary>When the server started, which is when it counted; the count is not updated later.</summary>
    public DateTime CheckedAt { get; set; }

    /// <summary>Unfinished jobs of the type on the server's queues when it started; a lower bound when <see cref="JobsAtLeast"/>.</summary>
    public long Jobs { get; set; }

    /// <summary>
    /// True when the server's read stopped at its bound (the oldest 5,000 jobs of a state) before it had seen every job of
    /// the type: there are at least <see cref="Jobs"/>.
    /// </summary>
    public bool JobsAtLeast { get; set; }
}
