using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Warp.Core;
using Warp.FaultSuite.Jobs;
using Warp.Provider.PostgreSql;
using Warp.Worker;

namespace Warp.FaultSuite.Controller;

// The trial's parts for database push: a publisher that announces what it saves, and the listener's own backend.
public sealed partial class Trial
{
    /// <summary>The application name of the push publisher's connections, so its own listener is told apart.</summary>
    public const string PushPublisherName = "fault-push-publisher";

    private IHost? _pushHost;

    /// <summary>
    /// Publishes one probe job through a publisher with database push on (started on first use, in this process), so its
    /// save is announced to listening workers. Returns the id and when the save returned (host clock).
    /// </summary>
    public async Task<(Guid Id, DateTime SavedAt)> PublishPushedAsync(string kind)
    {
        _pushHost ??= await StartPushHostAsync();
        await using var scope = _pushHost.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        var id = await publisher.Enqueue(new ShortJob());
        await publisher.SaveChangesAsync();
        var savedAt = DateTime.UtcNow;
        Accept([id], kind);

        return (id, savedAt);
    }

    /// <summary>
    /// The backends listening for push on this trial's database, other than the push publisher's own: with one worker
    /// using push, that worker's listener.
    /// </summary>
    public Task<List<int>> ListenerBackendsAsync() =>
        QueryAsync(context => context.Database
            .SqlQueryRaw<int>(
                """
                SELECT pid AS "Value" FROM pg_stat_activity
                WHERE datname = current_database() AND query LIKE 'LISTEN %' AND application_name <> {0}
                """,
                PushPublisherName)
            .ToListAsync());

    /// <summary>Ends a backend as the server would on a dropped connection (<c>pg_terminate_backend</c>); true when it was signalled.</summary>
    public Task<bool> TerminateBackendAsync(int pid) =>
        QueryAsync(context => context.Database
            .SqlQueryRaw<bool>("SELECT pg_terminate_backend({0}) AS \"Value\"", pid)
            .SingleAsync());

    private async ValueTask DisposePushHostAsync()
    {
        if (_pushHost is null)
        {
            return;
        }

        await _pushHost.StopAsync();
        _pushHost.Dispose();
    }

    private async Task<IHost> StartPushHostAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = PushPublisherName }.ConnectionString;
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddDbContext<FaultContext>(db => db
                    .UseNpgsql(connectionString)
                    .UseSnakeCaseNamingConvention());
                services.AddWarp<FaultContext>(config => config.UsePostgreSql().UseDatabasePush());
            })
            .Build();
        await host.StartAsync();
        Note("push publisher started");

        return host;
    }
}
