using Microsoft.Extensions.Logging;

namespace Warp.Worker.Services;

/// <summary>
/// One full, blocking, compacting collection that asks the runtime to decommit as much memory as it can
/// (<see cref="GCCollectionMode.Aggressive"/>), with one Information line giving the heap before and after: one
/// line per idle period, never a periodic one.
/// </summary>
internal sealed class HeapCollector : IHeapCollector
{
    private readonly ILogger<HeapCollector> _logger;

    public HeapCollector(ILogger<HeapCollector> logger) => _logger = logger;

    public HeapCollection Collect()
    {
        // Before: what the runtime counts as allocated now, and the committed bytes as it last reported them
        // (GetGCMemoryInfo describes the last collection).
        var heapBefore = GC.GetTotalMemory(forceFullCollection: false);
        var committedBefore = GC.GetGCMemoryInfo().TotalCommittedBytes;

        // Aggressive takes only a blocking, compacting collection of the oldest generation.
#pragma warning disable S1215 // The point of the setting: an idle process allocates too little to trigger one.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
#pragma warning restore S1215

        var after = GC.GetGCMemoryInfo();
        var collection = new HeapCollection(heapBefore, after.HeapSizeBytes, committedBefore, after.TotalCommittedBytes);
        _logger.LogInformation(
            "Idle collection: heap {HeapBeforeBytes} -> {HeapAfterBytes} bytes, committed {CommittedBeforeBytes} -> {CommittedAfterBytes} bytes",
            collection.HeapBeforeBytes,
            collection.HeapAfterBytes,
            collection.CommittedBeforeBytes,
            collection.CommittedAfterBytes);

        return collection;
    }
}
