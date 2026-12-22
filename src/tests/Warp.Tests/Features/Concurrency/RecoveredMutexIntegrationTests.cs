using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Concurrency;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Helper;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData;
using Warp.Tests.TestData.Handlers;
using Warp.Worker.Services;

namespace Warp.Tests.Features.Concurrency;

/// <summary>
/// #585: a [Mutex] job in Skip mode whose worker stopped responding without closing its database session is requeued by
/// crash recovery while that session still holds the key. The next attempt is refused by its own earlier run; it must be
/// rescheduled, not deleted, and run once the session is gone. The lost run's session is stood in for by a lock held
/// from a separate provider, on its own connection.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class RecoveredMutexIntegrationTestsBase : IntegrationTestBase
{
    // A queue no worker of the test server drains: jobs are published there, then moved into the state under test.
    private const string ParkedQueue = "parked";

    protected RecoveredMutexIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // Both worker modes: the reschedule and the cleared stamp reach the row through each mode's own finalizing write.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleJobRecovery_KeyStillHeldByTheLostRunsSession_RescheduledThenRunsOnceReleased(bool useDispatcher)
    {
        var key = Key("lost-run");
        await using var lostRun = BuildLockProvider("lost-run");

        // Released early below, as the lost run's session ends; disposed again on any failure before that (a second
        // release does nothing, rule 2.17), so a failed test never leaves the lock held for the next.
        await using var held = await HoldAsync(lostRun, key);

        await using var server = await StartAsync(useDispatcher);
        var jobId = await PublishParkedAsync(server, key);
        await MoveAsync(jobId, State.Processing, lastKeepAlive: DateTime.UtcNow.AddMinutes(-10));

        await server.RunServerTaskOnceAsync<StaleJobRecovery<TestContext>>(Ct);
        await server.WaitForJobState(jobId, State.Scheduled);

        var rescheduled = await server.GetJob(jobId);
        rescheduled.ScheduleTime.ShouldBeGreaterThan(DateTime.UtcNow.AddSeconds(20));
        RecoveryStamp.IsStamped(MetadataSerializer.Deserialize(rescheduled.Metadata), out var waitUntil).ShouldBeTrue();
        waitUntil.ShouldNotBeNull();
        (await server.GetJobLogs(jobId)).ShouldContain(x =>
            string.Equals(x.EventType, "Scheduled", StringComparison.Ordinal)
            && x.Message.Contains("after crash recovery", StringComparison.Ordinal));

        // The lost run's session ends; the attempt is due again.
        await held.DisposeAsync();
        await MoveAsync(jobId, State.Scheduled, scheduleTime: DateTime.UtcNow.AddSeconds(-1));
        await server.WaitForJobState(jobId, State.Completed);

        var completed = await server.GetJob(jobId);
        MetadataSerializer.Deserialize(completed.Metadata).Keys.ShouldNotContain(RecoveryStamp.RecoveredAtKey);
        MetadataSerializer.Deserialize(completed.Metadata).Keys.ShouldNotContain(RecoveryStamp.WaitUntilKey);
    }

    [TimedFact]
    public async Task RecoveredJob_KeyHeldByAnotherRunningJob_RescheduledWhereAFreshJobIsDeleted()
    {
        var key = Key("genuine");
        var barrier = new BarrierSignal();
        await using var server = await StartAsync(useDispatcher: true, barrier);
        var recoveredId = await PublishParkedAsync(server, key);
        var freshId = await PublishParkedAsync(server, key);

        var publisher = server.CreatePublisher();
        var holderId = await publisher.Enqueue(new BarrierRequest(), new JobParameters().WithMutex(key));
        await publisher.SaveChangesAsync(Ct);
        await barrier.Running.WaitAsync(Ct);

        await MoveAsync(recoveredId, State.Enqueued, stamp: DateTime.UtcNow.AddMinutes(15));
        await MoveAsync(freshId, State.Enqueued);

        await server.WaitForJobState(recoveredId, State.Scheduled);
        await server.WaitForJobState(freshId, State.Deleted);
        (await server.GetJob(recoveredId)).CurrentState.ShouldBe(State.Scheduled, "the recovered job waits; only the fresh one is a duplicate");

        barrier.CanFinish.Release();
        await server.WaitForJobState(holderId, State.Completed);
    }

    [TimedFact]
    public async Task RecoveredJob_KeyStillHeldAtTheEndOfTheWait_FailsWithTheRecoveryLimitReason()
    {
        var key = Key("expired");
        await using var lostRun = BuildLockProvider("lost-run");
        await using var held = await HoldAsync(lostRun, key);

        await using var server = await StartAsync(useDispatcher: true);
        var jobId = await PublishParkedAsync(server, key);
        await MoveAsync(jobId, State.Enqueued, stamp: DateTime.UtcNow.AddMinutes(-1));

        await server.WaitForJobState(jobId, State.Failed);

        var job = await server.GetJob(jobId);
        job.ExpireAt.ShouldBeNull();
        (await server.GetJobLogs(jobId)).ShouldContain(x =>
            string.Equals(x.EventType, "Failed", StringComparison.Ordinal)
            && x.Message.Contains("an earlier run's session may still hold it", StringComparison.Ordinal));
    }

    // Both worker modes: the cleared stamp is written back by each mode's own completion.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveredJob_KeyFree_RunsAndClearsTheStamp(bool useDispatcher)
    {
        var key = Key("free");
        await using var server = await StartAsync(useDispatcher);
        var jobId = await PublishParkedAsync(server, key);
        await MoveAsync(jobId, State.Enqueued, stamp: DateTime.UtcNow.AddMinutes(15));

        await server.WaitForJobState(jobId, State.Completed);

        var metadata = MetadataSerializer.Deserialize((await server.GetJob(jobId)).Metadata);
        RecoveryStamp.IsStamped(metadata, out _).ShouldBeFalse();
        metadata.Keys.ShouldNotContain(RecoveryStamp.WaitUntilKey);
    }

    [TimedFact]
    public async Task RequeueJob_RecoveredJob_ClearsTheStampSoASkipRefusalDeletesAgain()
    {
        var key = Key("manual");
        await using var lostRun = BuildLockProvider("lost-run");
        await using var held = await HoldAsync(lostRun, key);

        await using var server = await StartAsync(useDispatcher: true);
        var jobId = await PublishParkedAsync(server, key);
        await MoveAsync(jobId, State.Failed, stamp: DateTime.UtcNow.AddMinutes(15), queue: "default");

        await server.CreateCommandService().RequeueJob(jobId);

        await server.WaitForJobState(jobId, State.Deleted);
        RecoveryStamp.IsStamped(MetadataSerializer.Deserialize((await server.GetJob(jobId)).Metadata), out _).ShouldBeFalse();
    }

    [TimedFact]
    public async Task BulkRequeueJobs_SeveralRecoveredJobs_ClearsEveryStampInOneSave()
    {
        // Recovery stamps every job it requeues, keyless ones included, so one chunk can hold many stamped rows.
        await using var server = await StartAsync(useDispatcher: true);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var jobId = await PublishParkedAsync(server, Key($"many-{i}"));
            await MoveAsync(jobId, State.Failed, stamp: DateTime.UtcNow.AddMinutes(15), queue: ParkedQueue);
            ids.Add(jobId);
        }

        var result = await server.CreateCommandService().BulkRequeueJobs([.. ids]);

        result.Succeeded.ShouldBe(3);
        await using var ctx = Fixture.CreateContext();
        var rows = await ctx.Set<Job>()
            .Where(x => ids.Contains(x.Id))
            .Select(x =>
                new
                {
                    x.CurrentState,
                    x.Metadata,
                })
            .ToListAsync(Ct);
        rows.Count.ShouldBe(3);
        rows.ShouldAllBe(x => x.CurrentState == State.Enqueued);
        foreach (var row in rows)
        {
            var metadata = MetadataSerializer.Deserialize(row.Metadata);
            RecoveryStamp.IsStamped(metadata, out _).ShouldBeFalse();
            metadata.Keys.ShouldNotContain(RecoveryStamp.WaitUntilKey);
            metadata.Keys.ShouldContain("ConcurrencyKey");
        }
    }

    [TimedFact]
    public async Task BulkRequeueJobs_RecoveredJob_ClearsTheStampSoASkipRefusalDeletesAgain()
    {
        var key = Key("bulk");
        await using var lostRun = BuildLockProvider("lost-run");
        await using var held = await HoldAsync(lostRun, key);

        await using var server = await StartAsync(useDispatcher: true);
        var jobId = await PublishParkedAsync(server, key);
        await MoveAsync(jobId, State.Failed, stamp: DateTime.UtcNow.AddMinutes(15), queue: "default");

        await server.CreateCommandService().BulkRequeueJobs([jobId]);

        await server.WaitForJobState(jobId, State.Deleted);
        RecoveryStamp.IsStamped(MetadataSerializer.Deserialize((await server.GetJob(jobId)).Metadata), out _).ShouldBeFalse();
    }

    /// <summary>Unique per test and provider, so a shared database never lets two tests contend on one key.</summary>
    private static string Key(string scenario) => $"recovered-{scenario}-{Guid.NewGuid():N}";

    private static async Task<IAsyncDisposable> HoldAsync(ServiceProvider lockProvider, string key)
    {
        var handle = await lockProvider.GetRequiredService<IWarpSemaphoreProvider>()
            .TryAcquireAsync(ConcurrencyLockName.For(key, 1), 1, TimeSpan.Zero, Ct);
        handle.ShouldNotBeNull();

        return handle;
    }

    private static async Task<Guid> PublishParkedAsync(WarpTestServer server, string key)
    {
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new UnitRequest(), new JobParameters { Queue = ParkedQueue }.WithMutex(key));
        await publisher.SaveChangesAsync(Ct);

        return jobId;
    }

    // Recovery runs only when a test asks (no loop); a minute's invisibility gives a three-minute wait (3 recoveries).
    private Task<WarpTestServer> StartAsync(bool useDispatcher, BarrierSignal? barrier = null) =>
        WarpTestServer.StartAsync(
            Fixture,
            cfg =>
            {
                cfg.UseDispatcher = useDispatcher;
                cfg.StaleJobRecoveryInterval = null;
                if (barrier != null)
                {
                    cfg.Services.AddSingleton(barrier);
                }
            });

    // Puts the parked job into the state under test on the default queue, as the writer of that state leaves it; a
    // stamp is written as crash recovery writes it.
    private async Task MoveAsync(
        Guid jobId,
        State state,
        DateTime? lastKeepAlive = null,
        DateTime? scheduleTime = null,
        DateTime? stamp = null,
        string queue = "default")
    {
        await using var ctx = Fixture.CreateContext();
        var job = await ctx.Set<Job>().SingleAsync(x => x.Id == jobId, Ct);
        job.CurrentState = state;
        job.Queue = queue;
        job.LastKeepAlive = lastKeepAlive;
        job.CurrentWorkerId = lastKeepAlive == null ? null : Guid.NewGuid();
        job.ScheduleTime = scheduleTime ?? job.ScheduleTime;
        if (stamp != null)
        {
            job.Metadata = RecoveryStamp.Stamp(job.Metadata, DateTime.UtcNow.AddMinutes(-1), stamp);
        }

        await ctx.SaveChangesAsync(Ct);
    }

    // A container of its own, so its lock is held on its own connection: the lost run's session.
    private ServiceProvider BuildLockProvider(string role)
    {
        using var probe = Fixture.CreateContext();
        var isPostgres = probe.Database.ProviderName!.Contains("Npgsql", StringComparison.Ordinal);
        var isSqlite = probe.Database.IsSqlite();
        var connectionString = isSqlite
            ? probe.Database.GetConnectionString()!
            : WithApplicationName(probe.Database.GetConnectionString()!, role, isPostgres);

        var services = new ServiceCollection();
        services.AddLogging();
        if (isPostgres)
        {
            services.AddDbContext<TestContext>(options => options.UseNpgsql(connectionString));
            services.AddWarp<TestContext>(config => config.UsePostgreSql());
        }
        else if (isSqlite)
        {
            services.AddDbContext<TestContext>(options => options.UseSqlite(connectionString));
            services.AddWarp<TestContext>(config => config.UseSqlite());
        }
        else
        {
            services.AddDbContext<TestContext>(options => options.UseSqlServer(connectionString));
            services.AddWarp<TestContext>(config => config.UseSqlServer());
        }

        return services.BuildServiceProvider();
    }

    // Its own pool, so the held lock is not multiplexed onto a session the test server uses.
    private static string WithApplicationName(string connectionString, string role, bool isPostgres)
    {
        var name = $"warp-test-{role}-{Guid.NewGuid():N}";

        return isPostgres
            ? new Npgsql.NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = name }.ConnectionString
            : new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString) { ApplicationName = name }.ConnectionString;
    }
}
