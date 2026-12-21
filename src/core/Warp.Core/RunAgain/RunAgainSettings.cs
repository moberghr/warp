namespace Warp.Core.RunAgain;

internal sealed class RunAgainSettings
{
    public RunAgainSettings(int defaultMaxRuns)
    {
        DefaultMaxRuns = defaultMaxRuns;
    }

    public int DefaultMaxRuns { get; }
}
