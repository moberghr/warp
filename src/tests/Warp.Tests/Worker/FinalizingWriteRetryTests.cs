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

    private sealed class ConnectionFailures : IDatabaseExceptionClassifier
    {
        public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

        public bool IsTransientDeadlock(Exception ex) => false;

        public bool IsConnectionFailure(Exception ex) => true;
    }
}
