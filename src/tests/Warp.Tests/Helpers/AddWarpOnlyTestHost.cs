using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Helpers;

/// <summary>
/// An <c>AddWarp</c>-only process (dashboard-only or publisher-only, no server) on the fixture's database, for rule
/// 2.14 tests. The application's context carries a command interceptor (<see cref="ApplicationCommands"/>) so a
/// test can assert that Warp's own work never reached it, and uses snake_case naming on PostgreSQL so the Warp
/// context must resolve the mirrored names to work at all. Only the service provider is built: no hosted service
/// runs unless a test starts it.
/// </summary>
internal sealed class AddWarpOnlyTestHost : IAsyncDisposable
{
    private AddWarpOnlyTestHost(ServiceProvider services, CommandRecorder applicationCommands)
    {
        Services = services;
        ApplicationCommands = applicationCommands;
    }

    public ServiceProvider Services { get; }

    public CommandRecorder ApplicationCommands { get; }

    public static AddWarpOnlyTestHost Build(
        IDatabaseFixture fixture,
        Action<WarpBuilder<TestContext>>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var commands = new CommandRecorder();
        var services = new ServiceCollection();
        services.AddLogging(x => x.SetMinimumLevel(LogLevel.Warning));
        AddTo(services, fixture, commands, configure);
        configureServices?.Invoke(services);

        return new AddWarpOnlyTestHost(services.BuildServiceProvider(), commands);
    }

    /// <summary>The same registrations in a host the test builds itself.</summary>
    public static void AddTo(IServiceCollection services, IDatabaseFixture fixture, CommandRecorder commands, Action<WarpBuilder<TestContext>>? configure = null)
    {
        using var probe = fixture.CreateContext();
        var connectionString = probe.Database.GetConnectionString()!;
        var isPostgres = probe.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var isSqlite = probe.Database.IsSqlite();

        services.AddDbContext<TestContext>(x =>
        {
            if (isPostgres)
            {
                x.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
            }
            else if (isSqlite)
            {
                x.UseSqlite(connectionString);
            }
            else
            {
                x.UseSqlServer(connectionString);
            }

            x.AddInterceptors(commands);
        });
        services.AddWarp<TestContext>(x =>
        {
            if (isPostgres)
            {
                x.UsePostgreSql();
            }
            else if (isSqlite)
            {
                x.UseSqlite();
            }
            else
            {
                x.UseSqlServer();
            }

            configure?.Invoke(x);
        });
    }

    public ValueTask DisposeAsync() => Services.DisposeAsync();

    internal sealed class CommandRecorder : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override DbCommand CommandCreated(CommandEndEventData eventData, DbCommand result)
        {
            Interlocked.Increment(ref _count);

            return result;
        }
    }
}
