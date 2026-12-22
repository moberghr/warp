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
    bool? Landed,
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

    /// <summary>PASS, FAIL, XFAIL (failed, as known), XPASS (passed, though known to fail) or MISSED (the fault did not land).</summary>
    public string Verdict => (Passed, KnownFailure, Landed) switch
    {
        (false, true, _) => "XFAIL",
        (false, false, _) => "FAIL",
        (true, _, false) => "MISSED",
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
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static async Task<int> RunAsync(IReadOnlyList<IScenario> scenarios, int repetitions, string output, string image)
    {
        var runFolder = Path.Combine(output, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(runFolder);
        Console.WriteLine($"fault suite: {string.Join(", ", scenarios.Select(x => x.Name))} x {repetitions} on {image}");
        Console.WriteLine($"output: {Path.GetFullPath(runFolder)}");

        var outcomes = new List<TrialOutcome>();
        await using (var database = await SuiteDatabase.StartAsync(image))
        {
            for (var repetition = 1; repetition <= repetitions; repetition++)
            {
                foreach (var scenario in scenarios)
                {
                    var outcome = await RunTrialAsync(database, scenario, repetition, runFolder);
                    outcomes.Add(outcome);
                    Console.WriteLine(ReportWriter.OneLine(outcome));
                    await File.WriteAllTextAsync(Path.Combine(runFolder, "report.md"), ReportWriter.Render(outcomes, image));
                }
            }
        }

        var unexpected = outcomes.Count(x => x.Unexpected);
        var expected = outcomes.Count(x => x.KnownFailure);
        Console.WriteLine(unexpected == 0
            ? $"PASS: {outcomes.Count} trials ({expected} known failures)"
            : $"FAIL: {unexpected} of {outcomes.Count} trials failed unexpectedly ({expected} known failures)");

        return unexpected == 0 ? 0 : 1;
    }

    private static async Task<TrialOutcome> RunTrialAsync(SuiteDatabase database, IScenario scenario, int repetition, string runFolder)
    {
        var name = $"{scenario.Name}-{repetition:D2}";
        var databaseName = $"fault_{scenario.Name.Replace('-', '_')}_{repetition:D2}";
        var folder = Path.Combine(runFolder, name);
        var connectionString = await database.CreateAsync(databaseName);

        TrialOutcome outcome;
        await using (var trial = await Trial.CreateAsync(folder, connectionString))
        {
            trial.Database = database;
            await trial.MarkDeadlocksAsync();
            outcome = await ExecuteAsync(trial, scenario, repetition, folder, databaseName);
        }

        if (outcome.Passed)
        {
            await database.DropAsync(databaseName);
        }

        return outcome;
    }

    private static async Task<TrialOutcome> ExecuteAsync(Trial trial, IScenario scenario, int repetition, string folder, string databaseName)
    {
        ScenarioRun? run = null;
        string? error = null;
        try
        {
            run = await scenario.RunAsync(trial);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            error = ex.Message;
        }

        // Every survivor stops cleanly before the ledger is read, so its counters are flushed and nothing folds
        // counter rows while they are summed.
        await trial.StopAllAsync();

        LedgerResult? ledger = null;
        if (run is not null)
        {
            var (snapshot, result) = await trial.CheckAsync(run);
            ledger = result;
            await WriteEvidenceAsync(folder, result, snapshot, run);
        }

        var outcome = new TrialOutcome(
            scenario.Name,
            repetition,
            folder,
            databaseName,
            ledger,
            run?.Stuck ?? [],
            error,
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
