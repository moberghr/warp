using Microsoft.Data.Sqlite;
using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The write gate on its own: one holder per database file per process, waited for asynchronously, never forever.
/// Each test uses a file name of its own, so its gate is its own.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class SqliteWriteGateTests
{
    private readonly SqliteWriteGate _gate = SqliteWriteGate.ForFile(Path.Combine(Path.GetTempPath(), "warp-tests", $"gate_{Guid.NewGuid():N}.db"));
    private readonly object _holder = new();
    private readonly object _waiter = new();

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task AcquireAsync_HeldByAnotherConnection_ReturnsAPendingWaitThatTheReleaseCompletes()
    {
        await _gate.AcquireAsync(_holder, TimeSpan.FromSeconds(5), Ct);

        // The call returns while the gate is still held: the wait holds no thread. Only the release completes it.
        var waiting = _gate.AcquireAsync(_waiter, TimeSpan.FromSeconds(5), Ct).AsTask();

        waiting.IsCompleted.ShouldBeFalse();
        _gate.Release(_holder);
        (await waiting).ShouldBeTrue();
        _gate.IsHeldBy(_waiter).ShouldBeTrue();
    }

    [TimedFact]
    public async Task AcquireAsync_HeldPastTheTimeout_ThrowsSqliteBusy()
    {
        await _gate.AcquireAsync(_holder, TimeSpan.FromSeconds(5), Ct);

        var exception = await Should.ThrowAsync<SqliteException>(async () => await _gate.AcquireAsync(_waiter, TimeSpan.FromMilliseconds(50), Ct));

        exception.SqliteErrorCode.ShouldBe(5);
        exception.Message.ShouldContain("the current holder has held it for");
        new SqliteExceptionClassifier().IsTransientDeadlock(exception).ShouldBeTrue();
        _gate.IsHeldBy(_holder).ShouldBeTrue("a waiter that timed out leaves the gate to its holder");
    }

    [TimedFact]
    public async Task AcquireAsync_CancelledWhileWaiting_ThrowsAndLeavesTheGateToItsHolder()
    {
        await _gate.AcquireAsync(_holder, TimeSpan.FromSeconds(5), Ct);
        using var cancelled = new CancellationTokenSource();
        var waiting = _gate.AcquireAsync(_waiter, TimeSpan.FromSeconds(5), cancelled.Token).AsTask();

        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        _gate.IsHeldBy(_holder).ShouldBeTrue();
        _gate.Release(_holder);
        (await _gate.AcquireAsync(_waiter, TimeSpan.Zero, Ct)).ShouldBeTrue("the cancelled wait took no permit");
    }

    [TimedFact]
    public async Task AcquireAsync_TheHolderAgain_ReturnsFalseWithoutWaiting()
    {
        await _gate.AcquireAsync(_holder, TimeSpan.FromSeconds(5), Ct);

        var again = _gate.AcquireAsync(_holder, TimeSpan.Zero, Ct);

        again.IsCompletedSuccessfully.ShouldBeTrue();
        (await again).ShouldBeFalse();
    }

    [TimedFact]
    public async Task Release_ByAConnectionThatDoesNotHoldIt_LeavesTheGateHeld()
    {
        await _gate.AcquireAsync(_holder, TimeSpan.FromSeconds(5), Ct);

        _gate.Release(_waiter);

        _gate.IsHeldBy(_holder).ShouldBeTrue();
        await Should.ThrowAsync<SqliteException>(async () => await _gate.AcquireAsync(new object(), TimeSpan.Zero, Ct));
    }

    [TimedFact]
    public void TryHoldKey_KeyHeldInTheProcess_ReturnsFalse()
    {
        _gate.TryHoldKey("warp:metric-board").ShouldBeTrue();

        _gate.TryHoldKey("warp:metric-board").ShouldBeFalse();
    }

    [TimedFact]
    public void For_TwoConnectionStringsNamingOneFile_ShareOneGate()
    {
        // Two hosts in one process, one with a relative path and one with the full path, write to one file.
        var file = Path.GetFullPath($"gate_{Guid.NewGuid():N}.db");

        var gate = SqliteWriteGate.For($"Data Source={Path.GetFileName(file)}");

        gate.ShouldBeSameAs(SqliteWriteGate.For($"Data Source={file};Cache=Private"));
    }

    [TimedFact]
    public void For_AnInMemoryDatabase_HasNoGate()
    {
        SqliteWriteGate.For("Data Source=:memory:").ShouldBeNull();
    }
}
