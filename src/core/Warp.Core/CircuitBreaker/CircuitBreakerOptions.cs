namespace Warp.Core.CircuitBreaker;

public sealed class CircuitBreakerOptions
{
    // Floor of the probe's lease, so a short Duration does not start a second probe beside a merely slow one.
    internal static readonly TimeSpan MinProbeLease = TimeSpan.FromMinutes(1);

    public int Threshold { get; set; } = 3;

    public TimeSpan Duration { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan ResetJitter { get; set; } = TimeSpan.FromSeconds(10);
}
