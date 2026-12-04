using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

// The result codes are the ones Microsoft.Data.Sqlite reports for each case, observed against the bundled library:
// a primary-key violation 19/1555, a UNIQUE index 19/2067, a CHECK constraint 19/275, a locked database 5/5, a file
// in a directory that does not exist 14/14 (https://sqlite.org/rescode.html).
[Trait("Category", "NoDb")]
public sealed class SqliteExceptionClassifierTests
{
    private readonly SqliteExceptionClassifier _classifier = new();

    [TimedTheory]
    [InlineData(1555)]
    [InlineData(2067)]
    public void IsUniqueConstraintViolation_PrimaryKeyOrUniqueIndex_IsTrue(int extendedCode)
    {
        var exception = Update(new SqliteException("constraint failed", 19, extendedCode));

        _classifier.IsUniqueConstraintViolation(exception).ShouldBeTrue();
    }

    [TimedTheory]
    [InlineData(275)]
    [InlineData(787)]
    [InlineData(1299)]
    public void IsUniqueConstraintViolation_CheckForeignKeyOrNotNull_IsFalse(int extendedCode)
    {
        var exception = Update(new SqliteException("constraint failed", 19, extendedCode));

        _classifier.IsUniqueConstraintViolation(exception).ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData(5, 5)]
    [InlineData(6, 6)]
    [InlineData(5, 517)]
    [InlineData(517, 517)]
    public void IsTransientDeadlock_BusyOrLockedAnywhereInTheChain_IsTrue(int code, int extendedCode)
    {
        var exception = new InvalidOperationException("outer", Update(new SqliteException("database is locked", code, extendedCode)));

        _classifier.IsTransientDeadlock(exception).ShouldBeTrue();
    }

    [TimedFact]
    public void IsTransientDeadlock_ConstraintViolation_IsFalse()
    {
        var exception = Update(new SqliteException("constraint failed", 19, 2067));

        _classifier.IsTransientDeadlock(exception).ShouldBeFalse();
    }

    [TimedFact]
    public void IsConnectionFailure_CannotOpen_IsTrue()
    {
        var exception = new InvalidOperationException("startup", new SqliteException("unable to open database file", 14, 14));

        _classifier.IsConnectionFailure(exception).ShouldBeTrue();
    }

    [TimedFact]
    public void IsConnectionFailure_Busy_IsFalse()
    {
        var exception = new SqliteException("database is locked", 5, 5);

        _classifier.IsConnectionFailure(exception).ShouldBeFalse();
    }

    [TimedFact]
    public void IsUniqueConstraintViolation_InnerExceptionNotFromSqlite_IsFalse()
    {
        var exception = new DbUpdateException("save failed", new InvalidOperationException("constraint failed"));

        _classifier.IsUniqueConstraintViolation(exception).ShouldBeFalse();
    }

    [TimedFact]
    public void IsTransientDeadlock_NoSqliteExceptionInTheChain_IsFalse()
    {
        var exception = new InvalidOperationException("outer", new TimeoutException("inner"));

        _classifier.IsTransientDeadlock(exception).ShouldBeFalse();
    }

    [TimedFact]
    public void IsConnectionFailure_CannotOpenTwoLevelsDown_IsTrue()
    {
        var exception = new AggregateException(new InvalidOperationException("startup", new SqliteException("unable to open database file", 14, 14)));

        _classifier.IsConnectionFailure(exception).ShouldBeTrue();
    }

    [TimedFact]
    public void IsConnectionFailure_NoSqliteExceptionInTheChain_IsFalse()
    {
        var exception = new InvalidOperationException("outer", new IOException("inner"));

        _classifier.IsConnectionFailure(exception).ShouldBeFalse();
    }

    private static DbUpdateException Update(SqliteException inner) => new("save failed", inner);
}
