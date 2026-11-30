using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Admin;

[GenerateDatabaseTests]
public abstract class WorkerDetailTestsBase : IAsyncLifetime
{
    private static readonly DateTime At = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;

    protected WorkerDetailTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task GetWorkerById_WorkerAmongOthers_MapsItsOwnGroupServerAndJob()
    {
        // Arrange — a second server, group, worker and job, so every lookup has a wrong row to pick.
        var ours = await SeedWorkerAsync("node-a", "critical", 250, pausedAt: At.AddMinutes(-2), jobType: "Acme.Ours");
        await SeedWorkerAsync("node-b", "default", 1000, pausedAt: null, jobType: "Acme.Theirs");

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var worker = await svc.GetWorkerById(ours.WorkerId);

        // Assert
        worker.ShouldNotBeNull();
        worker.WorkerId.ShouldBe(ours.WorkerId);
        worker.StartedTime.ShouldBe(At.AddMinutes(-5));
        worker.LastHeartbeatTime.ShouldBe(At.AddMinutes(-1));
        worker.CurrentJobId.ShouldBe(ours.JobId);
        worker.CurrentJobType.ShouldBe("Acme.Ours");
        worker.Queues.ShouldBe("critical");
        worker.PollingIntervalMs.ShouldBe(250);
        worker.ServerPausedAt.ShouldBe(At.AddMinutes(-3));
        worker.WorkerGroupId.ShouldBe(ours.GroupId);
        worker.WorkerGroupPausedAt.ShouldBe(At.AddMinutes(-2));
        worker.ServerId.ShouldBe(ours.ServerId);
        worker.ServerName.ShouldBe("node-a");
    }

    [TimedFact]
    public async Task GetWorkerById_UnknownWorker_ReturnsNull()
    {
        // Arrange
        await SeedWorkerAsync("node-a", "default", 1000, pausedAt: null, jobType: "Acme.Theirs");

        // Act
        var svc = new DashboardStatsService<TestContext>(_fixture.CreateContext(), TimeProvider.System);
        var worker = await svc.GetWorkerById(Guid.NewGuid());

        // Assert
        worker.ShouldBeNull();
    }

    private async Task<Seeded> SeedWorkerAsync(string serverName, string queues, double pollingIntervalMs, DateTime? pausedAt, string jobType)
    {
        var server = new Server
        {
            Id = Guid.NewGuid(),
            ServerName = serverName,
            StartedTime = At,
            LastHeartbeatTime = At,
            PausedAt = pausedAt?.AddMinutes(-1),
        };
        var group = new WorkerGroup { Id = Guid.NewGuid(), ServerId = server.Id, Queues = queues, PollingIntervalMs = pollingIntervalMs, PausedAt = pausedAt };
        var worker = new Warp.Core.Data.Entities.Worker
        {
            Id = Guid.NewGuid(),
            ServerId = server.Id,
            WorkerGroupId = group.Id,
            StartedTime = At.AddMinutes(-5),
            LastHeartbeatTime = At.AddMinutes(-1),
        };
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            Type = jobType,
            CurrentState = State.Processing,
            CurrentWorkerId = worker.Id,
            CreateTime = At,
            ScheduleTime = At,
            Queue = queues,
        };

        await using var ctx = _fixture.CreateContext();
        ctx.Set<Server>().Add(server);
        ctx.Set<WorkerGroup>().Add(group);
        ctx.Set<Warp.Core.Data.Entities.Worker>().Add(worker);
        ctx.Set<Job>().Add(job);
        await ctx.SaveChangesAsync(Ct);

        return new Seeded(server.Id, group.Id, worker.Id, job.Id);
    }

    private sealed record Seeded(Guid ServerId, Guid GroupId, Guid WorkerId, Guid JobId);
}
