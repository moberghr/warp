using System.Diagnostics.Tracing;

namespace Warp.MemoryFootprint;

/// <summary>
/// In-process listener on the runtime's own event source (MF_EVENTS=1): every method the runtime loads
/// (MethodLoadVerbose: jitted, dynamic, R2R) and the GC's allocation ticks (one event per ~100 KB allocated,
/// carrying the type of the object that crossed the threshold). Aggregated by namespace / type so the
/// snapshot stays small. The listener's own cost is the same in every variant.
/// </summary>
public sealed class RuntimeEvents : EventListener
{
    private const int MethodLoadVerboseId = 143;
    private const int AllocationTickId = 10;
    private const long JitKeyword = 0x10;
    private const long GcKeyword = 0x1;
    private const int GcGlobalHeapHistoryId = 205;

    // Static: the base constructor enables the sources (OnEventSourceCreated) before instance fields are set.
    private static bool gcOnly;

    private static RuntimeEvents? instance;

    private readonly Lock gate = new();
    private readonly Dictionary<string, Bucket> methodsByGroup = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bucket> methodsByType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bucket> dynamicByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bucket> tiers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bucket> allocByType = new(StringComparer.Ordinal);
    private readonly Queue<object> gcHistory = new();

    public static bool Enabled => instance is not null;

    // "gc": only the GC's per-collection history (gen0 budget, heap count), cheap enough for long runs.
    public static void Start(string mode)
    {
        gcOnly = string.Equals(mode, "gc", StringComparison.Ordinal);
        instance ??= new RuntimeEvents();
    }

    public static Dictionary<string, object?> Snapshot(bool reset, int top)
    {
        if (instance is null)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["enabled"] = false };
        }

        return instance.Take(reset, top);
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
        {
            if (gcOnly)
            {
                EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)GcKeyword);
                return;
            }

            EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)(JitKeyword | GcKeyword));
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventId == MethodLoadVerboseId)
        {
            OnMethodLoad(eventData);
        }
        else if (eventData.EventId == AllocationTickId)
        {
            OnAllocationTick(eventData);
        }
        else if (eventData.EventId == GcGlobalHeapHistoryId)
        {
            OnGlobalHeapHistory(eventData);
        }
    }

    private static object? Field(EventWrittenEventArgs e, string name)
    {
        var index = e.PayloadNames?.IndexOf(name) ?? -1;

        return index >= 0 ? e.Payload?[index] : null;
    }

    // "Microsoft.EntityFrameworkCore.Query.Internal.Foo`1[System.Int32]" -> "Microsoft.EntityFrameworkCore.Query"
    private static string Group(string type)
    {
        var bracket = type.IndexOf('[', StringComparison.Ordinal);
        if (bracket >= 0)
        {
            type = type[..bracket];
        }

        var parts = type.Split('.');

        return parts.Length <= 1 ? type : string.Join('.', parts.Take(Math.Min(3, parts.Length - 1)));
    }

    private static string StripGenericArgs(string type)
    {
        var bracket = type.IndexOf('[', StringComparison.Ordinal);

        return bracket >= 0 ? type[..bracket] : type;
    }

    private static void Add(Dictionary<string, Bucket> map, string key, long bytes)
    {
        if (!map.TryGetValue(key, out var bucket))
        {
            bucket = new Bucket();
            map[key] = bucket;
        }

        bucket.Count++;
        bucket.Bytes += bytes;
    }

    private static List<object> Top(Dictionary<string, Bucket> map, int top) =>
    [
        .. map.OrderByDescending(x => x.Value.Bytes)
            .Take(top)
            .Select(x => (object)new { name = x.Key, count = x.Value.Count, bytes = x.Value.Bytes }),
    ];

    private void OnMethodLoad(EventWrittenEventArgs e)
    {
        var flags = Convert.ToInt64(Field(e, "MethodFlags") ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        var size = Convert.ToInt64(Field(e, "MethodSize") ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        var ns = Field(e, "MethodNamespace") as string ?? string.Empty;
        var name = Field(e, "MethodName") as string ?? string.Empty;
        var dynamic = (flags & 0x1) != 0;
        var jitted = (flags & 0x8) != 0;
        var tier = (flags >> 7) & 0x7;
        var tierName = tier switch
        {
            1 => "minopts",
            2 => "optimized",
            3 => "tier0",
            4 => "tier1",
            5 => "tier1-osr",
            6 => "tier0-instrumented",
            7 => "tier1-instrumented",
            _ => "unknown",
        };

        lock (gate)
        {
            Add(tiers, (jitted ? "jit:" : "pre:") + tierName, size);
            if (dynamic)
            {
                Add(methodsByGroup, "(dynamic)", size);
                Add(dynamicByName, name.TrimEnd("0123456789".ToCharArray()) + "#", size);
                return;
            }

            if (!jitted)
            {
                return;
            }

            Add(methodsByGroup, Group(ns), size);
            Add(methodsByType, StripGenericArgs(ns), size);
        }
    }

    private void OnAllocationTick(EventWrittenEventArgs e)
    {
        var amount = Convert.ToInt64(Field(e, "AllocationAmount64") ?? Field(e, "AllocationAmount") ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        var type = Field(e, "TypeName") as string ?? "?";
        lock (gate)
        {
            Add(allocByType, type, amount);
        }
    }

    // One entry per GC (kept: the last 40, never reset): the generation collected, the gen0 budget the GC set for
    // the next cycle (FinalYoungestDesired, all heaps) and the number of heaps.
    private void OnGlobalHeapHistory(EventWrittenEventArgs e)
    {
        var entry = new
        {
            gen = Field(e, "CondemnedGeneration"),
            gen0BudgetBytes = Field(e, "FinalYoungestDesired"),
            heaps = Field(e, "NumHeaps"),
            reason = Field(e, "Reason"),
            atMs = Environment.TickCount64,
        };
        lock (gate)
        {
            gcHistory.Enqueue(entry);
            while (gcHistory.Count > 40)
            {
                gcHistory.Dequeue();
            }
        }
    }

    private Dictionary<string, object?> Take(bool reset, int top)
    {
        lock (gate)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["enabled"] = true,
                ["jittedMethods"] = methodsByGroup.Values.Sum(x => x.Count),
                ["jittedBytes"] = methodsByGroup.Values.Sum(x => x.Bytes),
                ["tiers"] = Top(tiers, 50),
                ["byGroup"] = Top(methodsByGroup, top),
                ["byType"] = Top(methodsByType, top),
                ["dynamic"] = Top(dynamicByName, top),
                ["allocBytes"] = allocByType.Values.Sum(x => x.Bytes),
                ["alloc"] = Top(allocByType, top),
                ["gcHistory"] = gcHistory.ToList(),
            };

            if (reset)
            {
                methodsByGroup.Clear();
                methodsByType.Clear();
                dynamicByName.Clear();
                tiers.Clear();
                allocByType.Clear();
            }

            return result;
        }
    }

    private sealed class Bucket
    {
        public long Count { get; set; }

        public long Bytes { get; set; }
    }
}
