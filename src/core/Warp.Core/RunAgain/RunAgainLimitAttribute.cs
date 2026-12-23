namespace Warp.Core.RunAgain;

/// <summary>
/// The most times a job may be run again through <see cref="RunAgainExtensions.RunAgainIn"/>. Applies to a
/// job/message type, to its handler class, or to both; the handler's wins. Without one, the default given to
/// <c>AddRunAgain</c> applies. It bounds how many times the job is run again, not how many times its handler runs:
/// with <c>maxRuns: 3</c> the job can be run again three times, and a fourth request to run again ends it
/// <c>Failed</c> with <c>OutcomeReason.RunAgainLimitReached</c>. A retry or a crash recovery runs the handler again
/// without counting toward the limit.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RunAgainLimitAttribute : Attribute
{
    public RunAgainLimitAttribute(int maxRuns)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRuns);
        MaxRuns = maxRuns;
    }

    public int MaxRuns { get; }
}
