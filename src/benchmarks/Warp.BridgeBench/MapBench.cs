using System.Diagnostics;
using System.Globalization;
using Warp.Core.Bridging;

namespace Warp.BridgeBench;

/// <summary>The mapper alone, in process: what <c>Receive&lt;T&gt;()</c>'s mapping costs per message, with no database.</summary>
public static class MapBench
{
    public static string Run(int count)
    {
        var mapper = BridgeMappers.OneType<BenchEvent>();
        var messages = Enumerable.Range(0, count)
            .Select(x =>
                new BridgeInboundMessage(Guid.NewGuid().ToString(), Messages.Body(x), Messages.Attributes(Guid.NewGuid().ToString())))
            .ToList();

        // Warm-up: JIT and the serializer's metadata.
        foreach (var message in messages.Take(1000))
        {
            mapper.Map(message);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        var mapped = messages.Count(x => mapper.Map(x).IsMapped);
        clock.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"mapped {mapped:N0} in {clock.Elapsed.TotalMilliseconds:0} ms: {clock.Elapsed.TotalMilliseconds * 1000 / count:0.00} µs/message, {allocated / (double)count:0} B allocated/message");
    }
}
