using System.Globalization;

namespace Warp.FaultSuite.Processes;

/// <summary>Everything a worker process needs, passed as arguments so nothing is read late from a file.</summary>
public sealed record WorkerOptions(
    string Name,
    string ConnectionString,
    int Workers,
    string EffectsPath,
    string GatePath)
{
    public IEnumerable<string> ToArguments()
    {
        yield return "worker";
        yield return $"--name={Name}";
        yield return $"--connection={ConnectionString}";
        yield return $"--workers={Workers.ToString(CultureInfo.InvariantCulture)}";
        yield return $"--effects={EffectsPath}";
        yield return $"--gate={GatePath}";
    }

    public static WorkerOptions Parse(IReadOnlyList<string> args)
    {
        string Value(string name) =>
            args.FirstOrDefault(x => x.StartsWith($"--{name}=", StringComparison.Ordinal))?[(name.Length + 3)..]
            ?? throw new InvalidOperationException($"worker: --{name}= is required");

        return new WorkerOptions(
            Value("name"),
            Value("connection"),
            int.Parse(Value("workers"), CultureInfo.InvariantCulture),
            Value("effects"),
            Value("gate"));
    }
}
