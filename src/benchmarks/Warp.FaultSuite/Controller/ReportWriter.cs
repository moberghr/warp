using System.Globalization;
using System.Text;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// The run's report.md: the verdict first, one row per trial, then each failure in words. Reported numbers
/// (re-runs, recovery time, the success-count deficit) never fail a trial.
/// </summary>
public static class ReportWriter
{
    public static string OneLine(TrialOutcome outcome)
    {
        var numbers = outcome.Ledger?.Numbers;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{outcome.Verdict,-6}  {outcome.Scenario,-26} #{outcome.Repetition:D2}  jobs {numbers?.Jobs ?? 0}  re-runs {numbers?.Reruns ?? 0}  requeues {numbers?.RecoveryRequeues ?? 0}  hand-backs {numbers?.HandBacks ?? 0}  overlaps {numbers?.ExplainedOverlaps ?? 0}  recovery {Seconds(outcome.Recovery)}  stats deficit {numbers?.StatsDeficit ?? 0}{Extra(outcome)}");
    }

    public static string Render(IReadOnlyList<TrialOutcome> outcomes, string image)
    {
        var text = new StringBuilder();
        var unexpected = outcomes.Count(x => x.Unexpected);
        var known = outcomes.Count(x => !x.Passed && x.ExpectedToFail);
        var missed = outcomes.Count(x => string.Equals(x.Verdict, "MISSED", StringComparison.Ordinal));
        text.AppendLine("# Fault suite report");
        text.AppendLine();
        text.AppendLine(unexpected == 0
            ? $"**PASS** — {outcomes.Count} trials, no unexpected failure."
            : $"**FAIL** — {unexpected} of {outcomes.Count} trials failed unexpectedly.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Known failures (XFAIL): {known}. Trials whose fault missed its moment (MISSED, inconclusive): {missed}.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Database: `{image}`, a fresh database per trial. Timings: the suite's shortened settings (`SuiteTimings`).");
        text.AppendLine();
        text.AppendLine("| Trial | Verdict | Jobs | Completed | Re-runs | Jobs re-run | Recovery requeues | Hand-backs | Explained overlaps | Recovery time | Stats deficit | Other |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var outcome in outcomes)
        {
            var n = outcome.Ledger?.Numbers;
            text.AppendLine(CultureInfo.InvariantCulture, $"| {outcome.Scenario} #{outcome.Repetition:D2} | {outcome.Verdict} | {n?.Jobs} | {n?.Completed} | {n?.Reruns} | {n?.JobsRerun} | {n?.RecoveryRequeues} | {n?.HandBacks} | {n?.ExplainedOverlaps} | {Seconds(outcome.Recovery)} | {n?.StatsDeficit} | {string.Join("; ", outcome.Measurements.Select(x => $"{x.Name} {x.Value}"))} |");
        }

        text.AppendLine();
        text.AppendLine("Re-runs, recovery time and the stats deficit are reported, never failed: a handler that dies mid-run is run again by design, and worker-path counters are buffered in memory for up to two seconds.");

        foreach (var outcome in outcomes.Where(x => !x.Passed))
        {
            text.AppendLine();
            text.AppendLine(CultureInfo.InvariantCulture, $"## {outcome.Scenario} #{outcome.Repetition:D2} ({outcome.Verdict})");
            text.AppendLine();
            text.AppendLine(CultureInfo.InvariantCulture, $"Evidence: `{outcome.Folder}`; database `{outcome.Database}` kept until the run's container stops.");
            if (outcome.Error is not null)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- Harness: {outcome.Error}");
            }

            foreach (var id in outcome.Stuck)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- Liveness: job `{id}` still active at the deadline");
            }

            foreach (var violation in outcome.Ledger?.Violations ?? [])
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- {violation.Invariant}: {(violation.JobId is { } id ? $"job `{id}`: " : string.Empty)}{violation.Detail}");
            }
        }

        return text.ToString();
    }

    private static string Extra(TrialOutcome outcome) =>
        string.Concat(outcome.Measurements.Select(x => $"  {x.Name} {x.Value}"));

    private static string Seconds(TimeSpan? value) =>
        value is { } time ? time.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s" : "-";
}
