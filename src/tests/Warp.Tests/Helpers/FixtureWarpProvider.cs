using Microsoft.EntityFrameworkCore;
using Warp.Core;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;

namespace Warp.Tests.Helpers;

internal static class FixtureWarpProvider
{
    // The Warp provider for the database a test's context runs on (rule 2.14): a host that uses Warp's services, a
    // dashboard-only one included, registers it.
    public static IWarpBuilder<TContext> UseProviderOf<TContext>(this IWarpBuilder<TContext> builder, DbContext probe)
        where TContext : DbContext
    {
        if (probe.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            return builder.UsePostgreSql();
        }

        return probe.Database.IsSqlite() ? builder.UseSqlite() : builder.UseSqlServer();
    }
}
