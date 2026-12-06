namespace Warp.MemoryFootprint;

/// <summary>Allocates garbage at a fixed rate: 1 KB arrays, ten batches a second.</summary>
public static class IdleAllocator
{
    public static object? Sink { get; private set; }

    public static List<object>? Retained { get; private set; }

    public static void Retain(int megabytes)
    {
        // About 100-byte objects, like model metadata: many small objects, each referenced from the list.
        Retained = [];
        for (var i = 0; i < megabytes * 1024 * 1024 / 100; i++)
        {
            Retained.Add(new byte[76]);
        }
    }

    public static void Burst(int megabytes)
    {
        for (var i = 0; i < megabytes * 1024; i++)
        {
            Sink = new byte[1024];
        }
    }

    public static async Task RunAsync(int kbPerSecond, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            for (var i = 0; i < kbPerSecond / 10; i++)
            {
                Sink = new byte[1024];
            }
        }
    }
}
