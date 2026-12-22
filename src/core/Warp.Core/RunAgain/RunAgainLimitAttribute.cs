namespace Warp.Core.RunAgain;

/// <summary>
/// The most times a job may be run again through <see cref="RunAgainExtensions.RunAgainIn"/>. Applies to a
/// job/message type, to its handler class, or to both; the handler's wins. Without one, the default given to
/// <c>AddRunAgain</c> applies. The first run does not count: with <c>maxRuns: 3</c> a job runs at most four
/// times, and a fourth request to run again ends it <c>Failed</c> with <c>OutcomeReason.RunAgainLimitReached</c>.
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
