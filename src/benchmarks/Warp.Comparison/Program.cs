using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using Warp.Comparison;

// Warp against Hangfire: one arm per run, a summary of many. README.md describes the method.
//
//   dotnet run -c Release -- run --engine=warp-dispatcher|warp-single-worker|hangfire --conn="Host=..;Database=..;Username=..;Password=.."
//                                [--jobs=20000] [--servers=1] [--workers=10] [--job=noop|work|jitter|mixed] [--items=1000] [--out=result.json]
//                                [--memory-sample-ms=100 (0 turns the memory sampler off)] [--jsonl=<file to append the result to as one line>]
//   dotnet run -c Release -- summarize --results=<folder of result json files> [--out=summary.md] [--jsonl=results.jsonl]
var options = args
    .Skip(1)
    .Where(x => x.StartsWith("--", StringComparison.Ordinal))
    .Select(x => x[2..].Split('=', 2))
    .ToDictionary(x => x[0], x => x.Length > 1 ? x[1] : "true", StringComparer.Ordinal);
string Option(string name, string fallback) => options.GetValueOrDefault(name, fallback);
int Number(string name, int fallback) => int.Parse(Option(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var line = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

if (args.Length > 0 && string.Equals(args[0], "summarize", StringComparison.Ordinal))
{
    var results = Directory.GetFiles(Option("results", "."), "*.json", SearchOption.AllDirectories)
        .Select(x => JsonSerializer.Deserialize<RunResult>(File.ReadAllText(x), json)!)
        .ToList();
    var markdown = Summary.Render(results);
    await File.WriteAllTextAsync(Option("out", "summary.md"), markdown);
    if (options.TryGetValue("jsonl", out var lines))
    {
        await File.WriteAllLinesAsync(lines, results.Select(x => JsonSerializer.Serialize(x, line)));
    }

    Console.WriteLine(markdown);

    return 0;
}

var engine = Option("engine", "warp-dispatcher");
var connectionString = options.GetValueOrDefault("conn") ?? throw new ArgumentException("--conn is required", nameof(args));
var jobs = Number("jobs", 20_000);
var servers = Number("servers", 1);
var workers = Number("workers", 10);
var job = Option("job", "noop");
// The mixed workload has jobs that read and update a row too.
var work = job is "work" or "mixed";
var items = Number("items", 1000);
var memorySampleMs = Number("memory-sample-ms", 100);
var ct = CancellationToken.None;

var database = new NpgsqlConnectionStringBuilder(connectionString).Database ?? throw new ArgumentException("--conn must name a database", nameof(args));
var harness = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = Harness.Tag }.ConnectionString;
var monitor = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", ApplicationName = Harness.Tag }.ConnectionString;
Workload.ConnectionString = connectionString;

IArm Create() => engine switch
{
    "warp-dispatcher" => new WarpArm(connectionString, harness, servers, workers, dispatcher: true),
    "warp-dispatcher-prefetch" => new WarpArm(connectionString, harness, servers, workers, dispatcher: true, prefetch: workers),
    "warp-single-worker" => new WarpArm(connectionString, harness, servers, workers, dispatcher: false),
    "hangfire" => new HangfireArm(connectionString, harness, servers, workers),
    _ => throw new NotSupportedException($"Unknown engine '{engine}'"),
};

async Task<long> WaitForAsync(IArm target, long completed)
{
    var deadline = DateTime.UtcNow.AddMinutes(30);
    long count;
    while ((count = await target.CountCompletedAsync(ct)) < completed)
    {
        if (DateTime.UtcNow > deadline)
        {
            throw new TimeoutException($"{engine} did not complete {completed} jobs in 30 minutes");
        }

        await Task.Delay(100, ct);
    }

    return count;
}

// Outside the window: the schema and the work table.
await using (var setup = Create())
{
    await setup.PrepareAsync(ct);
}

if (work)
{
    await using var connection = new NpgsqlConnection(harness);
    await connection.OpenAsync(ct);
    await using var create = new NpgsqlCommand(
        $"CREATE TABLE IF NOT EXISTS {Workload.ItemTable} (id int PRIMARY KEY, value bigint NOT NULL DEFAULT 0); "
        + $"INSERT INTO {Workload.ItemTable} (id) SELECT generate_series(1, {items}) ON CONFLICT DO NOTHING",
        connection);
    await create.ExecuteNonQueryAsync(ct);
}

// Warm-up, outside the window, on servers of its own: 200 jobs through the whole path, so the measured run does
// not pay for compiling code, building the EF model or the library's first-use setup. Both libraries get it.
long warmedUp;
await using (var warmUp = Create())
{
    await warmUp.PrepareAsync(ct);
    await warmUp.PreloadAsync(200, job, items, ct);
    await warmUp.StartAsync(ct);
    warmedUp = await WaitForAsync(warmUp, 200);
    await warmUp.StopAsync(ct);
}

await using var arm = Create();
await arm.PrepareAsync(ct);

// The backlog, written with no server running.
var preload = Stopwatch.StartNew();
await arm.PreloadAsync(jobs, job, items, ct);
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{engine}: preloaded {jobs:N0} jobs in {preload.Elapsed.TotalSeconds:0.0} s"));

// Every connection the preload opened is closed, so its backends publish their counters before the first reading.
NpgsqlConnection.ClearAllPools();
await Task.Delay(TimeSpan.FromSeconds(2), ct);
await DatabaseCounters.ResetAsync(monitor, ct);
var before = await DatabaseCounters.ReadAsync(monitor, database, ct);
Harness.ResetQueries();
Workload.ResetBusy();
using var claimSizes = new ClaimSizes();

// The window: from starting the servers to the last job completed and the servers stopped.
await using var sampler = new ConnectionSampler(monitor, database);
var process = Process.GetCurrentProcess();

// The memory sampler runs on a thread of its own and leaves its own allocations out (MemorySampler).
using var memory = new MemorySampler(memorySampleMs);
var gcBefore = (Gen0: GC.CollectionCount(0), Gen1: GC.CollectionCount(1), Gen2: GC.CollectionCount(2));
var cpuBefore = process.TotalProcessorTime;
var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
var windowStart = DateTime.UtcNow;
var drain = Stopwatch.StartNew();
await arm.StartAsync(ct);
await WaitForAsync(arm, warmedUp + jobs);
drain.Stop();
await arm.StopAsync(ct);
var samples = memory.Stop();
process.Refresh();
var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore - samples.OwnAllocatedBytes;
var collections = (GC.CollectionCount(0) - gcBefore.Gen0, GC.CollectionCount(1) - gcBefore.Gen1, GC.CollectionCount(2) - gcBefore.Gen2);

// What the process still holds once the servers have stopped (not yet disposed), after a full blocking collection.
GcMode.CollectFully();
var heapAfterGc = GC.GetTotalMemory(forceFullCollection: false);
var (processAfterGc, processMemoryKind) = ProcessMemory.Read();
var (peakConnections, idleConnections) = await sampler.StopAsync();
var claims = claimSizes.Stop();
var busySeconds = Workload.BusyMs / 1000.0;

// The library's connections are closed so their backends publish what they counted.
NpgsqlConnection.ClearAllPools();
await Task.Delay(TimeSpan.FromSeconds(2), ct);
var after = await DatabaseCounters.ReadAsync(monitor, database, ct);

// The measured jobs' completions only: the warm-up's finished before the window started.
var times = (await arm.CompletionTimesAsync(ct))
    .Where(x => x >= windowStart.AddSeconds(-1))
    .Order()
    .ToList();
var firstToLast = (times[^1] - times[0]).TotalSeconds;
var p10 = times[(int)(times.Count * 0.1)];
var p90 = times[(int)(times.Count * 0.9)];

string postgresVersion;
await using (var connection = new NpgsqlConnection(monitor))
{
    await connection.OpenAsync(ct);
    await using var version = new NpgsqlCommand("SHOW server_version", connection);
    postgresVersion = (string)(await version.ExecuteScalarAsync(ct))!;
}

var result = new RunResult(
    engine,
    job,
    jobs,
    servers,
    workers,
    drain.Elapsed.TotalSeconds,
    firstToLast,
    firstToLast > 0 ? jobs / firstToLast : 0,
    (p90 - p10).TotalSeconds > 0 ? jobs * 0.8 / (p90 - p10).TotalSeconds : 0,
    (after.Statements - before.Statements) / (double)jobs,
    (after.WalBytes - before.WalBytes) / (double)jobs,
    (after.DbMs - before.DbMs) / jobs,
    Math.Max(0, after.Commits - before.Commits - Harness.Queries) / (double)jobs,
    cpuMs / jobs,
    allocated / 1024.0 / jobs,
    peakConnections,
    idleConnections,
    postgresVersion,
    Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local",
    typeof(Hangfire.BackgroundJob).Assembly.GetName().Version?.ToString() ?? "?",
    engine.StartsWith("warp", StringComparison.Ordinal) ? (after.ClaimStatements - before.ClaimStatements) / (double)jobs : null,
    ClaimShare(x => x > 0, average: true),
    ClaimShare(x => x == 1),
    ClaimShare(x => x is 2 or 3),
    ClaimShare(x => x >= 4),
    claims.Count > 0 ? claims.Count(x => x == 0) / (double)jobs : null,
    string.Equals(job, "jitter", StringComparison.Ordinal) ? busySeconds / (servers * workers) : null,
    string.Equals(job, "jitter", StringComparison.Ordinal) ? (servers * workers) - (busySeconds / drain.Elapsed.TotalSeconds) : null)
{
    AllocatedBytes = allocated,
    MemorySampleMs = samples.IntervalMs > 0 ? samples.IntervalMs : null,
    MemorySamples = samples.Samples > 0 ? samples.Samples : null,
    SamplerAllocatedBytes = samples.Samples > 0 ? samples.OwnAllocatedBytes : null,
    PeakHeapMb = Megabytes(samples.PeakHeapBytes),
    HeapAfterGcMb = Megabytes(heapAfterGc),
    PeakProcessMemoryMb = Megabytes(samples.PeakProcessBytes),
    ProcessMemoryAfterGcMb = Megabytes(processAfterGc),
    ProcessMemoryKind = processMemoryKind,
    Gen0Collections = collections.Item1,
    Gen1Collections = collections.Item2,
    Gen2Collections = collections.Item3,
    Gc = GcMode.Describe(),
    Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
    Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
};

await File.WriteAllTextAsync(Option("out", "result.json"), JsonSerializer.Serialize(result, json));
if (options.TryGetValue("jsonl", out var jsonl))
{
    await File.AppendAllTextAsync(jsonl, JsonSerializer.Serialize(result, line) + Environment.NewLine);
}

Console.WriteLine(JsonSerializer.Serialize(result, json));

return 0;

// Over the non-empty claims: the share whose size matches, or (average) their mean size. Null without claims.
double? ClaimShare(Func<int, bool> match, bool average = false)
{
    var taken = claims.Where(x => x > 0).ToList();
    if (taken.Count == 0)
    {
        return null;
    }

    return average ? taken.Average() : taken.Count(match) / (double)taken.Count;
}

static double? Megabytes(long? bytes) => bytes / 1024.0 / 1024.0;
