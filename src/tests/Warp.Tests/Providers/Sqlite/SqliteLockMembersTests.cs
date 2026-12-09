using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

// On SQLite the caller's write transaction is the row lock, so every LockXAsync member refuses to run without one
// (nothing here opens a connection: the check comes first). The context is built as SqliteServerContextConfiguratorTests
// builds it: EF caches one internal service provider per options shape, process-wide, and throws past twenty. Both run
// in the Sqlite process, not NoDb's, which is already at that limit without SQLite's shapes.
[Trait("Category", "Sqlite")]
public sealed class SqliteLockMembersTests
{
    public static TheoryData<string> Members =>
    [
        "LockJobByIdWaitAsync",
        "LockJobsByIdWaitAsync",
        "LockAllServersAsync",
        "LockStaleProcessingJobsAsync",
        "LockLeaseByServiceNameAsync",
        "LockDefinitionByServiceNameAsync",
        "LockRateLimitBucketByKeyAsync",
    ];

    [TimedTheory]
    [MemberData(nameof(Members))]
    public async Task LockMember_WithoutATransaction_ThrowsAskingForOne(string member)
    {
        await using var provider = AddWarpOnly();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TestContext>();
        var queries = scope.ServiceProvider.GetRequiredService<IWarpSqlQueries<TestContext>>();

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Call(queries, context, member));

        exception.Message.ShouldContain($"{member} needs a transaction on SQLite");
    }

    private static ServiceProvider AddWarpOnly()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite("Data Source=:memory:"));
        services.AddWarp<TestContext>(x => x.UseSqlite());

        return services.BuildServiceProvider();
    }

    private static Task Call(IWarpSqlQueries<TestContext> queries, TestContext context, string member) => member switch
    {
        "LockJobByIdWaitAsync" => queries.LockJobByIdWaitAsync(context, Guid.NewGuid(), default),
        "LockJobsByIdWaitAsync" => queries.LockJobsByIdWaitAsync(context, [Guid.NewGuid()], default),
        "LockAllServersAsync" => queries.LockAllServersAsync(context, default),
        "LockStaleProcessingJobsAsync" => queries.LockStaleProcessingJobsAsync(context, DateTime.UtcNow, default),
        "LockLeaseByServiceNameAsync" => queries.LockLeaseByServiceNameAsync(context, "service", default),
        "LockDefinitionByServiceNameAsync" => queries.LockDefinitionByServiceNameAsync(context, "service", default),
        "LockRateLimitBucketByKeyAsync" => queries.LockRateLimitBucketByKeyAsync(context, "key", default),
        _ => throw new ArgumentOutOfRangeException(nameof(member), member, null),
    };
}
