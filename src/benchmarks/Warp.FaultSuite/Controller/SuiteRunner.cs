using System.Globalization;
using System.Text.Json;
using Warp.FaultSuite.Ledger;
using Warp.FaultSuite.Scenarios;

namespace Warp.FaultSuite.Controller;

/// <summary>The outcome of one trial, as the report shows it.</summary>
public sealed record TrialOutcome(
    string Scenario,
    int Repetition,
    string Folder,
    string Database,
    LedgerResult? Ledger,
    IReadOnlyList<Guid> Stuck,
    string? Error,
    TimeSpan? Recovery,
    IReadOnlyList<string> Journal,
    Landing? Landed,
    IReadOnlySet<string> ExpectedViolations,
    IReadOnlyList<(string Name, string Value)> Measurements)
{
    public bool Passed => Error is null && Stuck.Count == 0 && Ledger is { Passed: true };

    /// <summary>The scenario is marked as known to fail.</summary>
    public bool Marked => ExpectedViolations.Count > 0;

    /// <summary>
    /// Failed as known: the trial ran to its end, nothing was stuck, and the ledger broke only the invariants the
    /// mark names. A harness error, a stuck job or any other invariant is not the known failure.
    /// </summary>
    public bool KnownFailure =>
        Marked
        && Error is null
        && Stuck.Count == 0
        && Ledger is { Passed: false } ledger
        && ledger.Violations.All(x => ExpectedViolations.Contains(x.Invariant));

    /// <summary>
    /// PASS, FAIL, XFAIL (failed, as known), XPASS (passed, though known to fail), MISSED (the fault did not land) or
    /// N/A (the fault does not exist on this database).
    /// </summary>
    public string Verdict => (Passed, KnownFailure, Landed?.Kind) switch
    {
        (false, true, _) => "XFAIL",
        (false, false, _) => "FAIL",
        (true, _, LandingKind.Missed) => "MISSED",
        (true, _, LandingKind.NotApplicable) => "N/A",
        (true, _, _) when Marked => "XPASS",
        _ => "PASS",
    };

    /// <summary>A failure nobody expected: the only verdict that sets the exit code.</summary>
    public bool Unexpected => !Passed && !KnownFailure;
}

/// <summary>
/// Runs the chosen scenarios, each the given number of times, on one PostgreSQL container with a fresh database
/// per trial, and writes the report. Every process a trial starts is stopped or killed before the next trial.
/// </summary>
public static class SuiteRunner
{
    /// <summary>The exit code of a run that did not finish (stopped by a signal, or a failure outside any trial).</summary>
    public const int Unfinished = 3;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static async Task<int> RunAsync(IReadOnlyList<IScenario> scenarios, int repetitions, string output, string image, RunStop stop)
    {
        var runFolder = Path.Combine(output, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Console.WriteLine($"fault suite: {string.Join(", ", scenarios.Select(x => x.Name))} x {repetitions} on {image}");
        Console.WriteLine($"output: {Path.GetFullPath(runFolder)}");

        var planned = scenarios.Count * repetitions;
        var outcomes = new List<TrialOutcome>();
        var report = Path.Combine(runFolder, "report.md");
        string? stopped = null;
        try
        {
            // Every report written while the run goes on says so in its first line; only the last one, written once
            // every planned trial has an outcome and no stop was asked for, may say PASS.
            Directory.CreateDirectory(runFolder);
            await File.WriteAllTextAsync(report, ReportWriter.Render(outcomes, image, new RunProgress(planned, null)));
            await using var database = await SuiteDatabase.StartAsync(image);
            for (var repetition = 1; repetition <= repetitions; repetition++)
            {
                foreach (var scenario in scenarios)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var outcome = await RunTrialAsync(database, scenario, repetition, runFolder, stop.Token);
                    outcomes.Add(outcome);
                    Console.WriteLine(ReportWriter.OneLine(outcome));
                    await File.WriteAllTextAsync(report, ReportWriter.Render(outcomes, image, new RunProgress(planned, null)));
                }
            }
        }
        catch (OperationCanceledException) when (stop.Token.IsCancellationRequested)
        {
            stopped = $"stopped by {stop.Reason}";
        }
        catch (Exception ex)
        {
            // Outside any trial (the container, the run folder, the report): the run cannot go on, and the report must say so.
            stopped = $"the run itself failed: {ex.GetType().FullName}: {ex.Message}";
        }

        // A stop asked for while a trial was stopping its workers, reading its ledger or being disposed (none of which
        // watches the token) still ends the run unfinished: the verdict below is only for a run nobody stopped.
        if (stopped is null && stop.Token.IsCancellationRequested)
        {
            stopped = $"stopped by {stop.Reason}";
        }

        if (stopped is not null)
        {
            try
            {
                await File.WriteAllTextAsync(report, ReportWriter.Render(outcomes, image, new RunProgress(planned, stopped)));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"could not write the unfinished report {report}: {ex.GetType().FullName}: {ex.Message}");
            }

            Console.WriteLine($"UNFINISHED: {outcomes.Count} of {planned} trials ran; {stopped}");

            return Unfinished;
        }

        var unexpected = outcomes.Count(x => x.Unexpected);
        var expected = outcomes.Count(x => x.KnownFailure);
        Console.WriteLine(unexpected == 0
            ? $"PASS: {outcomes.Count} trials ({expected} known failures)"
            : $"FAIL: {unexpected} of {outcomes.Count} trials failed unexpectedly ({expected} known failures)");

        return unexpected == 0 ? 0 : 1;
    }

    // A cancellation of the run itself is let through, so the run stops; anything else a trial throws is that trial's
    // FAIL, and the run goes on with the next one.
    private static bool Stopping(Exception ex, CancellationToken stopping) =>
        ex is OperationCanceledException && stopping.IsCancellationRequested;

    private static string Describe(string step, Exception ex) => $"{step}: {ex.GetType().FullName}: {ex.Message}";

    private static async Task<TrialOutcome> RunTrialAsync(SuiteDatabase database, IScenario scenario, int repetition, string runFolder, CancellationToken stopping)
    {
        var name = $"{scenario.Name}-{repetition:D2}";
        var databaseName = $"fault_{scenario.Name.Replace('-', '_')}_{repetition:D2}";
        var folder = Path.Combine(runFolder, name);

        TrialOutcome? outcome = null;
        try
        {
            var connectionString = await database.CreateAsync(databaseName);
            await using (var trial = await Trial.CreateAsync(folder, connectionString, stopping))
            {
                trial.Database = database;
                await trial.MarkDeadlocksAsync();
                outcome = await ExecuteAsync(trial, scenario, repetition, folder, databaseName, stopping);
            }

            if (outcome.Passed)
            {
                await database.DropAsync(databaseName);
            }

            return outcome;
        }
        catch (Exception ex) when (!Stopping(ex, stopping))
        {
            // Setting the trial up or tearing it down failed: the trial did not run to its end, whatever it found.
            var error = Describe(outcome is null ? "trial setup" : "trial teardown", ex);

            if (outcome is null)
            {
                return new TrialOutcome(scenario.Name, repetition, folder, databaseName, null, [], error, null, [], null, scenario.ExpectedViolations, []);
            }

            return outcome with { Error = outcome.Error is null ? error : $"{outcome.Error}; {error}" };
        }
    }

    private static async Task<TrialOutcome> ExecuteAsync(Trial trial, IScenario scenario, int repetition, string folder, string databaseName, CancellationToken stopping)
    {
        ScenarioRun? run = null;
        var errors = new List<string>();
        try
        {
            run = await scenario.RunAsync(trial);
        }
        catch (Exception ex) when (!Stopping(ex, stopping))
        {
            errors.Add(Describe("scenario", ex));
        }

        // Every survivor stops cleanly before the ledger is read, so its counters are flushed and nothing folds
        // counter rows while they are summed.
        try
        {
            await trial.StopAllAsync();
        }
        catch (Exception ex) when (!Stopping(ex, stopping))
        {
            errors.Add(Describe("stopping the workers", ex));
        }

        LedgerResult? ledger = null;
        if (run is not null)
        {
            try
            {
                var (snapshot, result) = await trial.CheckAsync(run);
                ledger = result;
                await WriteEvidenceAsync(folder, result, snapshot, run);
            }
            catch (Exception ex) when (!Stopping(ex, stopping))
            {
                // Without a ledger the trial cannot pass (TrialOutcome.Passed needs one).
                ledger = null;
                errors.Add(Describe("checking the ledger", ex));
            }
        }

        var outcome = new TrialOutcome(
            scenario.Name,
            repetition,
            folder,
            databaseName,
            ledger,
            run?.Stuck ?? [],
            errors.Count == 0 ? null : string.Join("; ", errors),
            run?.Recovery,
            trial.Journal,
            run?.Landed,
            scenario.ExpectedViolations,
            trial.Measurements);
        await File.WriteAllLinesAsync(Path.Combine(folder, "journal.txt"), trial.Journal);

        return outcome;
    }

    private static async Task WriteEvidenceAsync(string folder, LedgerResult result, LedgerSnapshot snapshot, ScenarioRun run)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "ledger.json"), JsonSerializer.Serialize(result, Json));
        if (result.Passed && run.Stuck.Count == 0)
        {
            return;
        }

        // The rows behind every finding, so a failure can be read without the database.
        var ids = result.Violations
            .Where(x => x.JobId is not null)
            .Select(x => x.JobId!.Value)
            .Concat(run.Stuck)
            .ToHashSet();
        var rows = new
        {
            Jobs = snapshot.Jobs.Where(x => ids.Contains(x.Id)),
            Logs = snapshot.Logs.Where(x => ids.Contains(x.JobId)).OrderBy(x => x.JobId).ThenBy(x => x.Timestamp),
            snapshot.Stats,
        };
        await File.WriteAllTextAsync(Path.Combine(folder, "findings.json"), JsonSerializer.Serialize(rows, Json));
    }
}
