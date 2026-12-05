namespace Warp.MemoryFootprint;

/// <summary>Allocates garbage at a fixed rate: 1 KB arrays, ten batches a second.</summary>
public static class IdleAllocator
{
    public static object? Sink { get; private set; }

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
