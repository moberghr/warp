using Warp.Core.Handlers;

namespace Warp.Core.RunAgain;

/// <summary>
/// What the run-again addon keeps on the job row: how many times the job has been run again, and the limit
/// resolved for it (stamped once, like the other policies).
/// </summary>
public partial interface IRunAgainMetadata : IJobMetadata
{
    /// <summary>How many times the job has been run again so far; 0 on its first run.</summary>
    int RunAgainCount { get; set; }

    /// <summary>The most times the job may be run again, from the row or a <see cref="RunAgainLimitAttribute"/>.</summary>
    int? RunAgainMaxRuns { get; set; }
}
