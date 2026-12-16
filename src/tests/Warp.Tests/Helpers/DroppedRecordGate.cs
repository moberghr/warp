namespace Warp.Tests.Helpers;

/// <summary>
/// One holder at a time for <c>DroppedRecordCounters</c>, which is process-wide: a test that publishes drops to it and a
/// test that drains it and asserts on the exact numbers must not overlap. Generated collections are per database
/// provider and the variants run in parallel, so a shared collection name does not keep them apart.
/// </summary>
public static class DroppedRecordGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);

        return new Holder();
    }

    private sealed class Holder : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Gate.Release();
            }
        }
    }
}
