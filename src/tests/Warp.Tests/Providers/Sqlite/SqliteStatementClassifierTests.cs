using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

// Which statements take the write gate. Reads never do: on the application's context a read that queued behind
// writers would wait for nothing. A WITH statement is a write only when one of its statement keywords writes.
[Trait("Category", "NoDb")]
public sealed class SqliteStatementClassifierTests
{
    [TimedTheory]
    [InlineData("SELECT 1")]
    [InlineData("-- tag\nSELECT 1")]
    [InlineData("/* a comment */ SELECT 1")]
    [InlineData("/* a */ -- b\n /* c */SELECT 1")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x")]
    [InlineData("with recursive r(n) as (select 1 union all select n + 1 from r where n < 3) select n from r")]
    [InlineData("/* tag */ WITH x AS (SELECT 'UPDATE' AS \"delete\", [insert] FROM t) SELECT * FROM x")]
    [InlineData("WITH x AS (SELECT replace(a, 'b', 'c') AS r FROM t) SELECT * FROM x")]
    [InlineData("WITH x AS (SELECT 1 -- DELETE\n) SELECT /* UPDATE */ * FROM x")]
    [InlineData("PRAGMA journal_mode")]
    [InlineData("/* never closed")]
    public void IsWrite_ARead_IsFalse(string statement)
    {
        SqliteWriteGateInterceptor.IsWrite(statement).ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("DELETE FROM t")]
    [InlineData("REPLACE INTO t VALUES (1)")]
    [InlineData("/* a comment */ UPDATE t SET a = 1")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO t SELECT * FROM x")]
    [InlineData("with x as (select 1) update t set a = 1")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM t")]
    [InlineData("WITH x AS (SELECT 1) REPLACE /* c */ INTO t SELECT * FROM x")]
    [InlineData("CREATE TABLE t (a INTEGER)")]
    public void IsWrite_AWrite_IsTrue(string statement)
    {
        SqliteWriteGateInterceptor.IsWrite(statement).ShouldBeTrue();
    }
}
