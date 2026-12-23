using System.Globalization;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Processes;
using Warp.FaultSuite.Scenarios;

// Two roles in one binary:
//   worker --name=… --connection=… --workers=N --effects=… --gate=…   (started by the controller)
//   run [--suite=short|weekly | --scenarios=control,kill-busy,kill-all] [--repeat=N] [--output=dir] [--image=postgres:18 | mcr.microsoft.com/mssql/server:2022-latest]
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length > 0 && string.Equals(args[0], "worker", StringComparison.Ordinal))
{
    await WorkerHost.RunAsync(WorkerOptions.Parse(args));

    return 0;
}

if (args.Length == 0 || !string.Equals(args[0], "run", StringComparison.Ordinal))
{
    return Usage(null);
}

// Every option is --name=value, each known and given once: a typo must not quietly run another selection.
string[] known = ["suite", "scenarios", "repeat", "output", "image"];
var options = new Dictionary<string, string>(StringComparer.Ordinal);
foreach (var arg in args.Skip(1))
{
    var separator = arg.IndexOf('=', StringComparison.Ordinal);
    var name = arg.StartsWith("--", StringComparison.Ordinal) && separator > 2 ? arg[2..separator] : null;
    if (name is null || !known.Contains(name, StringComparer.Ordinal))
    {
        return Usage($"unknown option: {arg}");
    }

    if (!options.TryAdd(name, arg[(separator + 1)..]))
    {
        return Usage($"option given twice: --{name}");
    }
}

if (options.ContainsKey("suite") && options.ContainsKey("scenarios"))
{
    return Usage("give --suite or --scenarios, not both");
}

IReadOnlyList<IScenario> scenarios;
if (options.TryGetValue("scenarios", out var list))
{
    var names = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (names.Length == 0)
    {
        return Usage("--scenarios names no scenario");
    }

    var unknown = names
        .Where(x => ScenarioCatalog.Find(x) is null)
        .ToList();
    if (unknown.Count > 0)
    {
        return Usage($"unknown scenario: {string.Join(", ", unknown)}");
    }

    scenarios = [.. names.Select(x => ScenarioCatalog.Find(x)!)];
}
else
{
    var suite = options.GetValueOrDefault("suite") ?? ScenarioCatalog.WeeklySuite;
    if (!ScenarioCatalog.Suites.TryGetValue(suite, out var members))
    {
        return Usage($"unknown suite: {suite}");
    }

    scenarios = members;
}

var repeat = options.GetValueOrDefault("repeat") ?? "1";
if (!int.TryParse(repeat, NumberStyles.None, CultureInfo.InvariantCulture, out var repetitions) || repetitions < 1)
{
    return Usage($"--repeat must be a whole number of at least 1, not '{repeat}'");
}

var output = options.GetValueOrDefault("output") ?? Path.Combine("artifacts", "fault-suite");
var image = options.GetValueOrDefault("image") ?? "postgres:18";
if (output.Length == 0 || image.Length == 0)
{
    return Usage("--output and --image need a value");
}

using var stop = new RunStop();
try
{
    return await SuiteRunner.RunAsync(scenarios, repetitions, output, image, stop);
}
finally
{
    stop.Ended();
}

static int Usage(string? error)
{
    if (error is not null)
    {
        Console.WriteLine(error);
    }

    Console.WriteLine("usage: Warp.FaultSuite run [--suite=short|weekly | --scenarios=a,b] [--repeat=N] [--output=dir] [--image=postgres:18 | mcr.microsoft.com/mssql/server:2022-latest]");
    Console.WriteLine();
    foreach (var (suite, members) in ScenarioCatalog.Suites)
    {
        Console.WriteLine($"  suite {suite,-20} {members.Count} scenarios{(string.Equals(suite, ScenarioCatalog.WeeklySuite, StringComparison.Ordinal) ? " (the default)" : string.Empty)}");
    }

    Console.WriteLine();
    foreach (var scenario in ScenarioCatalog.All)
    {
        Console.WriteLine($"  {scenario.Name,-26} {scenario.Question}");
    }

    return 2;
}
