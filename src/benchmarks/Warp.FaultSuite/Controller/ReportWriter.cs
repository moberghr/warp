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

    public static string Render(IReadOnlyList<TrialOutcome> outcomes, string image, RunProgress progress)
    {
        var text = new StringBuilder();
        var unexpected = outcomes.Count(x => x.Unexpected);
        var known = outcomes.Count(x => x.KnownFailure);
        var missed = outcomes.Count(x => string.Equals(x.Verdict, "MISSED", StringComparison.Ordinal));
        var notApplicable = outcomes.Count(x => string.Equals(x.Verdict, "N/A", StringComparison.Ordinal));
        text.AppendLine("# Fault suite report");
        text.AppendLine();
        text.AppendLine(Verdict(outcomes.Count, unexpected, progress));
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Known failures (XFAIL): {known}. Trials whose fault missed its moment (MISSED, inconclusive): {missed}. Trials whose fault does not exist on this database (N/A, nothing ran): {notApplicable}.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Database: `{image}`, a fresh database per trial. Timings: the suite's shortened settings (`SuiteTimings`).");
        text.AppendLine();
        text.AppendLine("| Trial | Verdict | Fault landed | Jobs | Completed | Re-runs | Jobs re-run | Recovery requeues | Hand-backs | Explained overlaps | Recovery time | Stats deficit | Other |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var outcome in outcomes)
        {
            var n = outcome.Ledger?.Numbers;
            text.AppendLine(CultureInfo.InvariantCulture, $"| {outcome.Scenario} #{outcome.Repetition:D2} | {outcome.Verdict} | {outcome.Landed?.ToString() ?? "-"} | {n?.Jobs} | {n?.Completed} | {n?.Reruns} | {n?.JobsRerun} | {n?.RecoveryRequeues} | {n?.HandBacks} | {n?.ExplainedOverlaps} | {Seconds(outcome.Recovery)} | {n?.StatsDeficit} | {string.Join("; ", outcome.Measurements.Select(x => $"{x.Name} {x.Value}"))} |");
        }

        text.AppendLine();
        text.AppendLine("Re-runs, recovery time and the stats deficit are reported, never failed: a handler that dies mid-run is run again by design, and worker-path counters are buffered in memory for up to two seconds.");

        // Why a fault was not checked, or not run: one line per scenario, however many repetitions it had.
        var reasons = outcomes
            .Where(x => x.Landed?.Reason is not null)
            .GroupBy(x => x.Scenario, StringComparer.Ordinal)
            .Select(x => x.First())
            .ToList();
        if (reasons.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Faults not checked during the trial:");
            text.AppendLine();
            foreach (var outcome in reasons)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- {outcome.Scenario} ({outcome.Landed}): {outcome.Landed!.Reason}");
            }
        }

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

    // PASS only for a run every planned trial of which has an outcome; a report written while the run goes on, or by
    // a run that stopped, says so and gives no verdict.
    private static string Verdict(int ran, int unexpected, RunProgress progress)
    {
        var failures = unexpected == 0 ? string.Empty : $" {unexpected} of the {ran} trials that ran failed unexpectedly.";
        if (progress.Stopped is not null)
        {
            return $"**UNFINISHED** — {ran} of {progress.Planned} trials ran; {progress.Stopped}. No verdict.{failures}";
        }

        if (ran < progress.Planned)
        {
            return $"**RUNNING** — {ran} of {progress.Planned} trials done; no verdict until the run finishes.{failures}";
        }

        return unexpected == 0
            ? $"**PASS** — {ran} trials, no unexpected failure."
            : $"**FAIL** — {unexpected} of {ran} trials failed unexpectedly.";
    }

    private static string Extra(TrialOutcome outcome) =>
        string.Concat(outcome.Measurements.Select(x => $"  {x.Name} {x.Value}"));

    private static string Seconds(TimeSpan? value) =>
        value is { } time ? time.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s" : "-";
}

/// <summary>How far the run is: the trials it planned, and why it stopped early (null while it runs or once it finished).</summary>
public sealed record RunProgress(int Planned, string? Stopped);
