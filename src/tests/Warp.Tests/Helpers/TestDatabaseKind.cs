using Microsoft.EntityFrameworkCore;

namespace Warp.Tests.Helpers;

/// <summary>Which database a generated test class runs on, for the tests that build their own host or connection.</summary>
public enum TestDatabaseKind
{
    PostgreSql = 1,
    SqlServer = 2,
    Sqlite = 3,
}

public static class TestDatabase
{
    public static TestDatabaseKind KindOf(DbContext context)
    {
        if (context.Database.IsSqlite())
        {
            return TestDatabaseKind.Sqlite;
        }

        return context.Database.IsNpgsql() ? TestDatabaseKind.PostgreSql : TestDatabaseKind.SqlServer;
    }
}
