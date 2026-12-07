using System.Globalization;
using System.Text.Json;
using Warp.BridgeBench;

// Throughput of the SQS/SNS bridge against plain Warp. One configuration per run, a summary of many. README.md says
// what each mode measures.
//
//   run --mode=receive|send|drain|enqueue --db=pg|mssql --broker=floci|mem --n=N
//       [--listeners=1] [--max=10] [--exec=false] [--workers=20] [--target=queue|topic] [--run=1] [--wait=20] [--capture=false] [--out=result.json]
//   map --n=N                         the mapper alone, in process
//   summarize --results=<folder> [--out=summary.md]
var options = args
    .Skip(1)
    .Where(x => x.StartsWith("--", StringComparison.Ordinal))
    .Select(x => x[2..].Split('=', 2))
    .ToDictionary(x => x[0], x => x.Length > 1 ? x[1] : "true", StringComparer.Ordinal);
string Option(string name, string fallback) => options.GetValueOrDefault(name, fallback);
int Number(string name, int fallback) => int.Parse(Option(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var command = args.Length > 0 ? args[0] : "run";

if (string.Equals(command, "summarize", StringComparison.Ordinal))
{
    var results = Directory.GetFiles(Option("results", "."), "*.json", SearchOption.AllDirectories)
        .Select(x => JsonSerializer.Deserialize<RunResult>(File.ReadAllText(x), json)!)
        .ToList();
    var markdown = Summary.Render(results);
    await File.WriteAllTextAsync(Option("out", "summary.md"), markdown);
    Console.WriteLine(markdown);

    return 0;
}

if (string.Equals(command, "map", StringComparison.Ordinal))
{
    Console.WriteLine(MapBench.Run(Number("n", 200_000)));

    return 0;
}

var settings = new RunSettings(
    Option("mode", "receive"),
    Option("db", "pg"),
    Option("broker", "mem"),
    Number("n", 20_000),
    Number("listeners", 1),
    Number("max", 10),
    bool.Parse(Option("exec", "false")),
    Number("workers", 20),
    Option("target", "queue"),
    Number("run", 1),
    Number("wait", 20),
    bool.Parse(Option("capture", "false")),
    Option("pg", Environment.GetEnvironmentVariable("BRIDGEBENCH_PG") ?? string.Empty),
    Option("mssql", Environment.GetEnvironmentVariable("BRIDGEBENCH_MSSQL") ?? string.Empty),
    Option("floci", Environment.GetEnvironmentVariable("BRIDGEBENCH_FLOCI") ?? "http://localhost:4566"));

var result = await Bench.RunAsync(settings);
var text = JsonSerializer.Serialize(result, json);
await File.WriteAllTextAsync(Option("out", "result.json"), text);
Console.WriteLine(text);

return 0;
