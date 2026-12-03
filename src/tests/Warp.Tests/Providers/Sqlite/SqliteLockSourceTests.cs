using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

[Trait("Category", "NoDb")]
public sealed class SqliteLockSourceTests
{
    [TimedFact]
    public void FileName_KeyWithATenantIdentifierAndPathCharacters_IsItsSha256InLowerHex()
    {
        const string Key = "warp:rate-limit:tenant/acme@example.com\\..\\x";

        var name = SqliteLockSource.FileName(Key);

        name.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key))));
    }

    [TimedFact]
    public void ResolveLockDirectory_FileDatabase_IsBesideTheFile()
    {
        var file = Path.GetFullPath("app.db");

        var directory = SqliteServiceConfiguration.ResolveLockDirectory("Data Source=app.db", new WarpSqliteOptions());

        directory.ShouldBe(file + ".warp-locks");
    }

    [TimedFact]
    public void ResolveLockDirectory_Configured_IsTheConfiguredDirectoryAsAFullPath()
    {
        var directory = SqliteServiceConfiguration.ResolveLockDirectory("Data Source=app.db", new WarpSqliteOptions { LockDirectory = "locks" });

        directory.ShouldBe(Path.GetFullPath("locks"));
    }

    [TimedFact]
    public void ResolveLockDirectory_InMemoryDatabase_IsNullSoLocksAreTakenInTheProcess()
    {
        var directory = SqliteServiceConfiguration.ResolveLockDirectory("Data Source=:memory:", new WarpSqliteOptions());

        directory.ShouldBeNull();
    }

    [TimedFact]
    public void UseSqlite_LockAndSemaphoreProviders_ShareOneLockSource()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite("Data Source=app.db"));
        services.AddWarp<TestContext>(x =>
        {
            x.Schema = null;
            x.UseSqlite();
        });
        using var provider = services.BuildServiceProvider();

        var lockSource = SourceOf(provider.GetRequiredService<IWarpLockProvider>());

        lockSource.ShouldBeSameAs(SourceOf(provider.GetRequiredService<IWarpSemaphoreProvider>()));
    }

    private static object? SourceOf(object provider) =>
        provider.GetType().GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(provider);
}
