using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Admin;

[GenerateDatabaseTests]
public abstract class ServerMonitoringTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ServerMonitoringTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetServers_ReturnsServerWithWorkers()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var serverId = Guid.NewGuid();

        ctx.Set<Server>().Add(new Server
        {
            Id = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
            ServiceCount = 2,
        });
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(new Warp.Core.Data.Entities.Worker
        {
            Id = Guid.NewGuid(),
            ServerId = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
        });
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(new Warp.Core.Data.Entities.Worker
        {
            Id = Guid.NewGuid(),
            ServerId = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var servers = await svc.GetServers();

        // Assert
        servers.Count.ShouldBe(1);
        servers[0].Id.ShouldBe(serverId);
        servers[0].Workers.Count.ShouldBe(2);
    }

    [TimedFact]
    public async Task GetServers_ServersWithAndWithoutAnApplication_CarryTheirApplicationName()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var namedId = Guid.NewGuid();
        var unnamedId = Guid.NewGuid();

        ctx.Set<Server>().Add(new Server
        {
            Id = namedId,
            Application = "orders-api",
            StartedTime = DateTime.UtcNow.AddMinutes(-2),
            LastHeartbeatTime = DateTime.UtcNow,
        });
        ctx.Set<Server>().Add(new Server
        {
            Id = unnamedId,
            StartedTime = DateTime.UtcNow.AddMinutes(-1),
            LastHeartbeatTime = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var servers = await svc.GetServers();

        // Assert
        servers.Single(x => x.Id == namedId).Application.ShouldBe("orders-api");
        servers.Single(x => x.Id == unnamedId).Application.ShouldBeNull();
    }

    [TimedFact]
    public async Task GetServerById_ReturnsServerDetail()
    {
        // Arrange
        var ctx = _fixture.CreateContext();
        var serverId = Guid.NewGuid();
        var workerId = Guid.NewGuid();

        ctx.Set<Server>().Add(new Server
        {
            Id = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
            ServiceCount = 1,
        });
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(new Warp.Core.Data.Entities.Worker
        {
            Id = workerId,
            ServerId = serverId,
            StartedTime = DateTime.UtcNow,
            LastHeartbeatTime = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var server = await svc.GetServerById(serverId);

        // Assert
        server.ShouldNotBeNull();
        server.Id.ShouldBe(serverId);
        server.ServiceCount.ShouldBe(1);
        server.Application.ShouldBeNull();
        server.Workers.Count.ShouldBe(1);
        server.Workers[0].WorkerId.ShouldBe(workerId);
    }

    [TimedFact]
    public async Task GetServerById_NonExistent_ReturnsNull()
    {
        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var server = await svc.GetServerById(Guid.NewGuid());

        // Assert
        server.ShouldBeNull();
    }
}
