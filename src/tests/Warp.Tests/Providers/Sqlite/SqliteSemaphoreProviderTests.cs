using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// A semaphore of N on SQLite is N slot lock files; two lock sources stand for two processes, so the limit holds across
/// them and not only through the in-process slot cache.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteSemaphoreProviderTests : IDisposable
{
    private const string Name = "warp:concurrency-semaphore:reports";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"semaphore_{Guid.NewGuid():N}");
    private readonly SqliteLockSource _firstSource;
    private readonly SqliteLockSource _secondSource;
    private readonly SqliteSemaphoreProvider _first;
    private readonly SqliteSemaphoreProvider _second;

    public SqliteSemaphoreProviderTests()
    {
        _firstSource = new SqliteLockSource(_directory);
        _secondSource = new SqliteLockSource(_directory);
        _first = new SqliteSemaphoreProvider(_firstSource, NullLogger<SqliteSemaphoreProvider>.Instance);
        _second = new SqliteSemaphoreProvider(_secondSource, NullLogger<SqliteSemaphoreProvider>.Instance);
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _firstSource.Dispose();
        _secondSource.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [TimedFact]
    public async Task TryAcquireAsync_BothSlotsHeldAcrossTwoInstances_ReturnsNull()
    {
        await using var a = await _first.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);
        await using var b = await _second.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);
        a.ShouldNotBeNull();
        b.ShouldNotBeNull();

        var third = await _second.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);

        third.ShouldBeNull();
    }

    [TimedFact]
    public async Task TryAcquireAsync_ASlotReleasedByTheOtherInstance_TakesIt()
    {
        await using var kept = await _first.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);
        var released = await _first.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);
        await released!.DisposeAsync();

        await using var handle = await _second.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);

        handle.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task TryAcquireAsync_OneSlotHeldByTheOtherInstance_ReturnsNullAtOnce()
    {
        await using var held = await _first.TryAcquireAsync(Name, 1, TimeSpan.Zero, Ct);
        held.ShouldNotBeNull();

        var handle = await _second.TryAcquireAsync(Name, 1, TimeSpan.Zero, Ct);

        handle.ShouldBeNull();
    }

    [TimedFact]
    public async Task TryAcquireAsync_MaxCountBelowOne_Throws()
    {
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => _first.TryAcquireAsync(Name, 0, TimeSpan.Zero, Ct));
    }

    [TimedFact]
    public async Task DisposeAsync_ASlotReleasedTwice_DoesNotThrow()
    {
        var handle = await _first.TryAcquireAsync(Name, 2, TimeSpan.Zero, Ct);
        await handle!.DisposeAsync();

        await Should.NotThrowAsync(async () => await handle.DisposeAsync());
    }
}
