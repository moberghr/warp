using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Warp.Core.Data;

namespace Warp.Tests.Core;

// Npgsql's EF provider 11 reports a serialization failure or deadlock during SaveChanges as a
// DbUpdateConcurrencyException carrying the PostgresException. The worker's finalization, its fetch loop and
// SagaStore read a DbUpdateConcurrencyException as "the row is no longer ours"; only EF's own conflict (no inner
// exception) may take that path, so a failed statement keeps the failure handling it had under EF 10.
[Trait("Category", "NoDb")]
public class ConcurrencyConflictsTests
{
    [Fact]
    public void IsRowConflict_EfAffectedRowConflict_ReturnsTrue()
    {
        var ex = new DbUpdateConcurrencyException("expected 1 row, affected 0");

        ConcurrencyConflicts.IsRowConflict(ex).ShouldBeTrue();
    }

    [Theory]
    [InlineData("40P01")]
    [InlineData("40001")]
    public void IsRowConflict_ProviderFailureReportedAsConcurrency_ReturnsFalse(string sqlState)
    {
        var ex = new DbUpdateConcurrencyException("fail", new PostgresException("fail", "ERROR", sqlState, sqlState));

        ConcurrencyConflicts.IsRowConflict(ex).ShouldBeFalse();
    }
}
