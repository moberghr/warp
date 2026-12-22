using System.Globalization;
using Warp.FaultSuite.Controller;
using Warp.FaultSuite.Processes;
using Warp.FaultSuite.Scenarios;

// Two roles in one binary:
//   worker --name=… --connection=… --workers=N --effects=… --gate=…   (started by the controller)
//   run [--scenarios=control,kill-busy,kill-all] [--repeat=N] [--output=dir] [--image=postgres:18 | mcr.microsoft.com/mssql/server:2022-latest]
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length > 0 && string.Equals(args[0], "worker", StringComparison.Ordinal))
{
    await WorkerHost.RunAsync(WorkerOptions.Parse(args));

    return 0;
}

if (args.Length == 0 || !string.Equals(args[0], "run", StringComparison.Ordinal))
{
    return Usage();
}

string? Option(string name) =>
    args.FirstOrDefault(x => x.StartsWith($"--{name}=", StringComparison.Ordinal))?[(name.Length + 3)..];

var names = Option("scenarios")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var unknown = (names ?? [])
    .Where(x => !ScenarioCatalog.All.Any(y => string.Equals(y.Name, x, StringComparison.Ordinal)))
    .ToList();
if (unknown.Count > 0)
{
    Console.WriteLine($"unknown scenario: {string.Join(", ", unknown)}");

    return Usage();
}

var scenarios = names is null
    ? ScenarioCatalog.All
    : [.. names.Select(x => ScenarioCatalog.All.First(y => string.Equals(y.Name, x, StringComparison.Ordinal)))];

var repetitions = int.Parse(Option("repeat") ?? "1", CultureInfo.InvariantCulture);
var output = Option("output") ?? Path.Combine("artifacts", "fault-suite");
var image = Option("image") ?? "postgres:18";

return await SuiteRunner.RunAsync(scenarios, repetitions, output, image);

static int Usage()
{
    Console.WriteLine("usage: Warp.FaultSuite run [--scenarios=a,b] [--repeat=N] [--output=dir] [--image=postgres:18 | mcr.microsoft.com/mssql/server:2022-latest]");
    Console.WriteLine();
    foreach (var known in ScenarioCatalog.All)
    {
        Console.WriteLine($"  {known.Name,-26} {known.Question}");
    }

    return 2;
}
