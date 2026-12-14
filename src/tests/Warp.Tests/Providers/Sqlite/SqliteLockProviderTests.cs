using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The SQLite provider's session-scoped lock: a file lock in a directory beside the database, which excludes across
/// provider instances (two lock sources stand for two processes) and is named by a hash, never by the key (rule 1.2).
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteLockProviderTests : IDisposable
{
    private const string TenantKey = "warp:concurrency:tenant/acme@example.com";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"locks_{Guid.NewGuid():N}");
    private readonly SqliteLockSource _holderSource;
    private readonly SqliteLockSource _otherSource;
    private readonly SqliteLockProvider _holder;
    private readonly SqliteLockProvider _other;

    public SqliteLockProviderTests()
    {
        _holderSource = new SqliteLockSource(_directory);
        _otherSource = new SqliteLockSource(_directory);
        _holder = new SqliteLockProvider(_holderSource, NullLogger<SqliteLockProvider>.Instance);
        _other = new SqliteLockProvider(_otherSource, NullLogger<SqliteLockProvider>.Instance);
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _holderSource.Dispose();
        _otherSource.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [TimedFact]
    public async Task TryAcquireAsync_Free_ReturnsAHandleWhoseReleaseCannotThrow()
    {
        await using var handle = await _holder.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);

        handle.ShouldBeOfType<SafeReleaseLockHandle>();
    }

    [TimedFact]
    public async Task TryAcquireAsync_HeldByAnotherInstanceZeroTimeout_ReturnsNull()
    {
        await using var held = await _holder.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);
        held.ShouldNotBeNull();

        var handle = await _other.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);

        handle.ShouldBeNull();
    }

    [TimedFact]
    public async Task TryAcquireAsync_HeldByAnotherInstanceWithATimeout_ReturnsNullOnceItElapses()
    {
        await using var held = await _holder.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);
        held.ShouldNotBeNull();
        var waited = Stopwatch.StartNew();

        var handle = await _other.TryAcquireAsync(TenantKey, TimeSpan.FromMilliseconds(300), Ct);

        handle.ShouldBeNull();
        waited.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
    }

    [TimedFact]
    public async Task TryAcquireAsync_ReleasedByAnotherInstance_Acquires()
    {
        var held = await _holder.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);
        await held!.DisposeAsync();

        await using var handle = await _other.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);

        handle.ShouldNotBeNull();
    }

    [TimedFact]
    public async Task TryAcquireAsync_KeyWithATenantIdentifier_LockFileIsNamedByItsHash()
    {
        await using var handle = await _holder.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);

        var file = Path.GetFileName(Directory.GetFiles(_directory).ShouldHaveSingleItem());
        file.ShouldStartWith(SqliteLockSource.FileName(TenantKey)[..24]);
        file.ShouldNotContain("acme");
    }

    [TimedFact]
    public async Task TryAcquireAsync_NoLockDirectoryAndHeldInTheProcess_ReturnsNull()
    {
        // A database with no file is private to its process; its locks are taken in the process.
        using var source = new SqliteLockSource(null);
        var provider = new SqliteLockProvider(source, NullLogger<SqliteLockProvider>.Instance);
        await using var held = await provider.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);
        held.ShouldNotBeNull();

        var handle = await provider.TryAcquireAsync(TenantKey, TimeSpan.Zero, Ct);

        handle.ShouldBeNull();
    }
}
