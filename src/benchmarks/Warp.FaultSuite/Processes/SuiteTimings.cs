using Warp.Worker;

namespace Warp.FaultSuite.Processes;

/// <summary>
/// The shortened settings every worker runs with, all public and all per process; the shipped defaults are not
/// touched. At the defaults a killed worker's job waits up to <c>InvisibilityTimeout</c> (5 min) plus a recovery
/// interval (30 s). These keep the ratios the code relies on: the dispatcher's fresh-claim window,
/// <c>InvisibilityTimeout / 2 - CancellationCheckInterval</c>, stays positive (8 s), and the heartbeat stays well
/// inside the 30 s singleton lease.
/// </summary>
public static class SuiteTimings
{
    public static readonly TimeSpan InvisibilityTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan CancellationCheckInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan StaleJobRecoveryInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan OrchestrationInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest a killed worker's job can wait at these settings: the keep-alive goes stale, the recovery lease
    /// the dead process may have held lapses (at most one and a half intervals), and the next sweep runs.
    /// </summary>
    public static TimeSpan RecoveryBound =>
        CancellationCheckInterval + InvisibilityTimeout + (StaleJobRecoveryInterval * 3);

    public static void Apply(WarpServerConfiguration configuration)
    {
        configuration.InvisibilityTimeout = InvisibilityTimeout;
        configuration.CancellationCheckInterval = CancellationCheckInterval;
        configuration.StaleJobRecoveryInterval = StaleJobRecoveryInterval;
        configuration.HealthCheckInterval = HealthCheckInterval;
        configuration.OrchestrationInterval = OrchestrationInterval;
    }
}
