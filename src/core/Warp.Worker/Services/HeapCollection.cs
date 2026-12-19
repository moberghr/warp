using System.Globalization;
using System.Runtime.InteropServices;

namespace Warp.Worker.Services;

/// <summary>
/// What one idle collection did to the managed heap, in bytes: sizes only. Before: the bytes the runtime counted as
/// allocated, and the committed bytes as it last reported them. After: as the collection left them.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HeapCollection(
    long HeapBeforeBytes,
    long HeapAfterBytes,
    long CommittedBeforeBytes,
    long CommittedAfterBytes)
{
    private const double BytesPerMegabyte = 1024 * 1024;

    /// <summary>The run's message, as the server task's record and the log line show it.</summary>
    public string Describe() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Collected after an idle period: heap {Megabytes(HeapBeforeBytes)} MB -> {Megabytes(HeapAfterBytes)} MB, committed {Megabytes(CommittedBeforeBytes)} MB -> {Megabytes(CommittedAfterBytes)} MB");

    private static long Megabytes(long bytes) => (long)Math.Round(bytes / BytesPerMegabyte, MidpointRounding.AwayFromZero);
}
