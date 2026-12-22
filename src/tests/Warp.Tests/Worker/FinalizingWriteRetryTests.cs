using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data;
using Warp.Tests.Helpers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// What makes a finalizing write worth trying again, in both worker modes: the failure wherever it sits in the chain.
[Trait("Category", "NoDb")]
public sealed class FinalizingWriteRetryTests
{
    public static TheoryData<string, Exception> Transient => new()
    {
        { "bare", new InjectedTransientDbException() },
        { "wrapped by SaveChanges", new DbUpdateException("save", new InjectedTransientDbException()) },
        { "Npgsql's chain", new InvalidOperationException("op", new DbUpdateException("save", new InjectedTransientDbException())) },
        { "a timeout below the save", new DbUpdateException("save", new TimeoutException()) },
        { "a socket below two wrappers", new InvalidOperationException("op", new DbUpdateException("save", new SocketException())) },
    };

    [TimedTheory]
    [MemberData(nameof(Transient))]
    public void IsTransient_TransientFailureAnywhereInTheChain_IsTrue(string shape, Exception ex)
    {
        FinalizingWriteRetry.IsTransient(UnclassifiedDatabaseErrors.Instance, ex).ShouldBeTrue(shape);
    }

    [TimedFact]
    public void IsTransient_ConnectionFailureTheProviderRecognises_IsTrue()
    {
        var ex = new InvalidOperationException("op", new DbUpdateException("save"));

        FinalizingWriteRetry.IsTransient(new ConnectionFailures(), ex).ShouldBeTrue();
    }

    [TimedFact]
    public void IsTransient_ARefusedWriteWithNothingTransientBelow_IsFalse()
    {
        var ex = new InvalidOperationException("op", new DbUpdateException("save", new InvalidCastException()));

        FinalizingWriteRetry.IsTransient(UnclassifiedDatabaseErrors.Instance, ex).ShouldBeFalse();
    }

    [TimedFact]
    public void Backoff_ManyRetries_DoublesFromFiftyMillisecondsUpToTwoSeconds()
    {
        var delays = Enumerable.Range(0, 8).Select(FinalizingWriteRetry.Backoff).Select(x => x.TotalMilliseconds);

        delays.ShouldBe([50, 100, 200, 400, 800, 1600, 2000, 2000]);
    }

    [TimedFact]
    public void RetryUntil_AKeepAlive_IsHalfTheInvisibilityTimeoutAfterIt()
    {
        var keepAlive = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

        FinalizingWriteRetry.RetryUntil(keepAlive, TimeSpan.FromMinutes(5)).ShouldBe(keepAlive.AddMinutes(2.5));
    }

    [TimedFact]
    public void ShouldRetry_NoKeepAlive_RetriesThreeTimesOnly()
    {
        var now = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var until = FinalizingWriteRetry.RetryUntil(null, TimeSpan.FromMinutes(5));

        Enumerable.Range(0, 5).Select(x => FinalizingWriteRetry.ShouldRetry(x, now, until, null)).ShouldBe([true, true, true, false, false]);
    }

    [TimedFact]
    public void ShouldRetry_PastThreeRetries_RetriesWhileTheLeaseHolds()
    {
        var until = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

        FinalizingWriteRetry.ShouldRetry(10, until.AddTicks(-1), until, null).ShouldBeTrue();
        FinalizingWriteRetry.ShouldRetry(10, until, until, null).ShouldBeFalse();
    }

    [TimedFact]
    public void ShouldRetry_HostStopping_RetriesNoLongerThanTheStopBudgetPastThreeRetries()
    {
        var stopped = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var until = stopped.AddHours(1);
        var budgetEnds = stopped + FinalizingWriteRetry.StopBudget;

        FinalizingWriteRetry.ShouldRetry(10, budgetEnds.AddTicks(-1), until, stopped).ShouldBeTrue();
        FinalizingWriteRetry.ShouldRetry(10, budgetEnds, until, stopped).ShouldBeFalse();
        FinalizingWriteRetry.ShouldRetry(2, budgetEnds.AddHours(2), until, stopped).ShouldBeTrue("the first three retries are always made");
    }

    private sealed class ConnectionFailures : IDatabaseExceptionClassifier
    {
        public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

        public bool IsTransientDeadlock(Exception ex) => false;

        public bool IsConnectionFailure(Exception ex) => true;
    }
}
