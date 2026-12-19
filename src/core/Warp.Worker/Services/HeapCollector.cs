using Microsoft.Extensions.Logging;

namespace Warp.Worker.Services;

/// <summary>
/// One full, blocking, compacting collection that asks the runtime to decommit as much memory as it can
/// (<see cref="GCCollectionMode.Aggressive"/>), with one Debug line giving the heap before and after.
/// </summary>
internal sealed class HeapCollector : IHeapCollector
{
    private readonly ILogger<HeapCollector> _logger;

    public HeapCollector(ILogger<HeapCollector> logger) => _logger = logger;

    public void Collect()
    {
        // Before: what the runtime counts as allocated now, and the committed bytes its last collection left.
        var heapBefore = GC.GetTotalMemory(forceFullCollection: false);
        var committedBefore = GC.GetGCMemoryInfo().TotalCommittedBytes;

        // Aggressive takes only a blocking, compacting collection of the oldest generation.
#pragma warning disable S1215 // The point of the setting: an idle process allocates too little to trigger one.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
#pragma warning restore S1215

        var after = GC.GetGCMemoryInfo();
        _logger.LogDebug(
            "Idle collection: heap {HeapBefore} -> {HeapAfter} bytes, committed {CommittedBefore} -> {CommittedAfter} bytes",
            heapBefore,
            after.HeapSizeBytes,
            committedBefore,
            after.TotalCommittedBytes);
    }
}
