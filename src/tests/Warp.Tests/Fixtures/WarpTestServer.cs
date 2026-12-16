using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.CircuitBreaker;
using Warp.Core.Concurrency;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.NoRestart;
using Warp.Core.Notifications;
using Warp.Core.RateLimit;
using Warp.Core.Retry;
using Warp.Core.Services;
using Warp.Core.Timeout;
using Warp.Core.Webhooks;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;

namespace Warp.Tests.Fixtures;

/// <summary>
/// Boots the full Warp worker (workers + background tasks) against a real database.
/// Tests can publish jobs and wait for results — like the real app.
/// </summary>
public class WarpTestServer : IAsyncDisposable
{
    // The host's own default ShutdownTimeout.
    internal static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(30);

    private readonly IHost _host;
    private readonly IDatabaseFixture _fixture;
    private Task _workEnded = Task.CompletedTask;
    private IReadOnlyList<WorkLoop> _workLoops = [];
    private Guid _stoppedServerId;

    private WarpTestServer(IHost host, IDatabaseFixture fixture)
    {
        _host = host;
        _fixture = fixture;
    }

    public IPublisher CreatePublisher()
    {
        var scope = _host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IPublisher>();
    }

    public IBatchPublisher CreateBatchPublisher()
    {
        var scope = _host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IBatchPublisher>();
    }

    public TestContext CreateContext() => _fixture.CreateContext();

    public IJobCommandService CreateCommandService()
    {
        var scope = _host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IJobCommandService>();
    }

    public IServerCommandService CreateServerCommandService()
    {
        var scope = _host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IServerCommandService>();
    }

    public Guid ServerId
    {
        get
        {
            var config = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WarpServerConfiguration>>().Value;
            return config.ServerId;
        }
    }

    public PauseStateHolder PauseState => _host.Services.GetRequiredService<PauseStateHolder>();

    /// <summary>The server's database clock (rule 2.20), for a test that corrects it by hand.</summary>
    public DatabaseClock DatabaseClock => _host.Services.GetRequiredService<DatabaseClock>();

    /// <summary>The worker's process-wide counter accumulator, before any flush has written rows.</summary>
    internal WarpCounterBuffer CounterBuffer => _host.Services.GetRequiredService<WarpCounterBuffer>();

    /// <summary>
    /// Writes the worker's buffered counter increments out as <c>Counter</c> rows immediately rather
    /// than waiting for <c>CounterBufferFlusher</c>'s interval. A test that runs jobs and then asserts
    /// on Counter or Statistic rows must call this first. Draining removes each key with TryRemove,
    /// which is atomic against a concurrent increment, so racing the background flusher cannot
    /// double-count.
    /// </summary>
    public async Task FlushCountersAsync(CancellationToken ct = default)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await TestTasks.FlushCountersAsync(
            _host.Services.GetRequiredService<WarpCounterBuffer>(),
            scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context,
            ct);
    }

    /// <summary>
    /// Synchronously runs a single registered <see cref="Warp.Worker.Services.IServerTask"/> of
    /// type <typeparamref name="TTask"/> once, resolving it in its own scope and calling
    /// <c>ExecuteAsync</c> directly. This sidesteps the <see cref="ServerTaskHost{TContext}"/>
    /// auto-loop and its distributed-lock guard, so it is only safe when that task's auto-loop is
    /// disabled (or otherwise not running concurrently). Use it to drive a task tick
    /// deterministically instead of waiting on a wall-clock interval.
    /// </summary>
    public async Task<string?> RunServerTaskOnceAsync<TTask>(CancellationToken ct = default)
        where TTask : Warp.Worker.Services.IServerTask
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var task = scope.ServiceProvider
            .GetServices<Warp.Worker.Services.IServerTask>()
            .OfType<TTask>()
            .Single();
        return await task.ExecuteAsync(ct);
    }

    /// <summary>
    /// Runs a server task once THROUGH the production <see cref="Warp.Worker.Services.ServerTaskHost{TContext}"/>
    /// loop — the lock + transaction wrapper — rather than calling <c>ExecuteAsync</c> directly. Use this when
    /// the behaviour under test depends on the wrapper (e.g. post-commit operational-event dispatch, which the
    /// loop performs only after the task's transaction commits).
    /// </summary>
    public Task<string?> RunServerTaskThroughLoopAsync<TTask>(CancellationToken ct = default)
        where TTask : Warp.Worker.Services.IServerTask
    {
        var host = _host.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<Warp.Worker.Services.ServerTaskHost<TestContext>>()
            .Single();

        return host.RunOnceAsync<TTask>(ct);
    }

    /// <summary>
    /// Runs a server task once in the transaction the production runner gives it, post-commit hook included,
    /// while its loop is off (a null interval, which <see cref="RunServerTaskThroughLoopAsync{TTask}"/> refuses),
    /// so no pass of the host's own can run beside it.
    /// </summary>
    public async Task<string?> RunServerTaskInItsTransactionAsync<TTask>(CancellationToken ct = default)
        where TTask : Warp.Worker.Services.IServerTask
    {
        Warp.Worker.Services.ServerTaskInfo info;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            info = Warp.Worker.Services.ServerTaskInfo.From(scope.ServiceProvider
                .GetServices<Warp.Worker.Services.IServerTask>()
                .OfType<TTask>()
                .Single());
        }

        var runner = new Warp.Worker.Services.ServerTaskRunner<TestContext>(
            _host.Services.GetRequiredService<IServiceScopeFactory>(),
            _host.Services.GetRequiredService<IWarpLockProvider>());
        var (_, message) = await runner.RunAsync(info, underLegacyLock: false, ct);

        return message;
    }

    /// <summary>
    /// Runs the Heartbeat task once — refreshing <see cref="PauseStateHolder"/> from the DB. Use
    /// after a Pause/Resume DB write when the test config has disabled the auto Heartbeat
    /// (HealthCheckInterval = null), so pause propagation is deterministic. Heartbeat takes no
    /// distributed lock, so running it without the host's lock guard is safe.
    /// </summary>
    public Task<string?> RunHeartbeatOnceAsync(CancellationToken ct = default)
        => RunServerTaskOnceAsync<Warp.Worker.Services.Heartbeat<TestContext>>(ct);

    /// <summary>
    /// Runs the Orchestrator task once — finalizes parents whose children have all reached
    /// terminal state, activates continuations, fails children of deleted parents. Use after a
    /// state change that should trigger orchestration when the auto Orchestrator is disabled
    /// (<c>OrchestrationInterval = null</c>). Bypasses the distributed-lock guard — only safe when
    /// no auto-orchestrator is running concurrently.
    /// </summary>
    public Task<string?> RunOrchestratorOnceAsync(CancellationToken ct = default)
        => RunServerTaskOnceAsync<Warp.Worker.Services.Orchestrator<TestContext>>(ct);

    /// <summary>
    /// Runs the MessageRouter task once — discovers handlers for any <c>Kind=Message</c> rows in
    /// <see cref="State.Enqueued"/> and creates child handler jobs. Use when the auto MessageRouter
    /// is disabled. Bypasses the host lock guard — only safe with the auto loop off.
    /// </summary>
    public Task<string?> RunMessageRouterOnceAsync(CancellationToken ct = default)
        => RunServerTaskOnceAsync<Warp.Worker.Services.MessageRouter<TestContext>>(ct);

    /// <summary>
    /// Polls until the PauseStateHolder reflects the expected paused/resumed state for a group.
    /// Use instead of Task.Delay after calling pause/resume APIs.
    /// </summary>
    public async Task WaitForPauseState(Guid groupId, bool expectedPaused, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            if (PauseState.IsPaused(groupId) == expectedPaused)
            {
                // The holder flipped, but a loop that read "not paused" just before is still in its claim and can
                // return a row the test writes next (rule 6.8). Wait until every loop of the group has answered
                // "paused" since.
                if (expectedPaused && PauseState is WorkerLoopPauseTracker loops)
                {
                    using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Xunit.TestContext.Current.CancellationToken);
                    bounded.CancelAfter(deadline - DateTime.UtcNow);
                    await loops.WaitUntilEveryLoopSawPauseAsync(bounded.Token, groupId);
                }

                return;
            }

            await Task.Delay(50, Xunit.TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"PauseStateHolder did not reach expected state (paused={expectedPaused}) for group {groupId} within {timeout ?? TimeSpan.FromSeconds(5)}");
    }

    public static Task<WarpTestServer> StartAsync(IDatabaseFixture fixture)
    {
        return StartAsync(fixture, configure: null);
    }

    public static Task<WarpTestServer> StartAsync(IDatabaseFixture fixture, Action<WarpServerBuilder<TestContext>>? configure)
    {
        return StartAsync(fixture, configure, configureServices: null);
    }

    public static async Task<WarpTestServer> StartAsync(
        IDatabaseFixture fixture,
        Action<WarpServerBuilder<TestContext>>? configure,
        Action<IServiceCollection>? configureServices)
    {
        TestLifecycleTrace.Record("WarpTestServer.StartAsync starting");

        TestLifecycleTrace.Record("Fixture.CreateContext (probe) starting");
        var tempCtx = fixture.CreateContext();
        var baseConnectionString = tempCtx.Database.GetConnectionString()!;
        var isPostgres = tempCtx.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var isSqlite = tempCtx.Database.IsSqlite();
        await tempCtx.DisposeAsync();
        TestLifecycleTrace.Record("Fixture.CreateContext (probe) returned");

        // For SQL Server only: give each test-server instance its own ADO.NET connection pool by
        // appending a unique Application Name (which Microsoft.Data.SqlClient includes in the pool
        // key). This mirrors production pod-restart (new process = new pool) so that one disposed
        // server's cancelled-mid-flight SqlConnections — left in 'attention-sent' state — don't
        // poison the pool that a replacement server then borrows from. Npgsql doesn't have the
        // same session-on-cancel pathology, and per-server pools blow past PostgreSQL's
        // max_connections under parallel test load, so we skip it there.
        // SQLite: the fixture's own string, unchanged. Microsoft.Data.Sqlite keys its pool on the string, and the fixture
        // clears that pool before it deletes the file.
        var connectionString = isPostgres || isSqlite
            ? baseConnectionString
            : $"{baseConnectionString};Application Name=warp-test-{Guid.NewGuid():N}";

        TestLifecycleTrace.Record("Host.Build starting");
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                // Silence worker-infrastructure and hosting-lifetime chatter in CI. We can't use
                // SetMinimumLevel(Warning) globally because RealTimeLogIntegrationTests and
                // JobLogTests exercise the handler log capture path, which depends on
                // Information-level logs flowing through JobLoggerProvider to JobLog.
                logging.AddFilter("Microsoft", LogLevel.Warning);
                logging.AddFilter("Warp.Worker", LogLevel.Warning);
                logging.AddFilter("Warp.Tests.TestData.Handlers.LoggingPipelineBehavior", LogLevel.Warning);
            })
            .ConfigureServices(services =>
            {
                services.AddDbContext<TestContext>(options =>
                {
                    // Bound every SQL command at 5 seconds in tests. Default ADO.NET command
                    // timeout is 30s — long enough that one hung connection (e.g. attention-sent
                    // state from a cancelled-mid-flight prior request) causes a cascading 10s
                    // [TimedFact] failure with no diagnostic, because the test gives up before
                    // the underlying command does. Capping at 5s makes the bad command fail with
                    // a timeout exception that shows up in logs and lets ServerTaskLoop's catch
                    // handler retry on a fresh connection. Long-running provider-native commands
                    // (Service Broker WAITFOR / LISTEN) set CommandTimeout explicitly on the
                    // SqlCommand / NpgsqlCommand and are unaffected by this default.
                    if (isPostgres)
                    {
                        // The fixture's connection string carries MaxPoolSize so this
                        // per-server EF data source has a bounded pool, keeping the
                        // aggregate connection count under the testcontainer's
                        // max_connections under parallel test-class load.
                        options.UseNpgsql(connectionString, npg => npg.CommandTimeout(5)).UseSnakeCaseNamingConvention();
                    }
                    else if (isSqlite)
                    {
                        // On SQLite the command timeout is also how long a statement waits for the database's
                        // write lock before it fails with SQLITE_BUSY.
                        options.UseSqlite(connectionString, sqlite => sqlite.CommandTimeout(5));
                    }
                    else
                    {
                        options.UseSqlServer(connectionString, sql => sql.CommandTimeout(5));
                    }
                });

                services.AddTransient(typeof(IPublishPipelineBehavior<>), typeof(TestData.Handlers.TestMetadataPublishBehavior<>));
                services.AddSingleton<TestData.Handlers.CounterService>();
                services.AddSingleton<TestData.Handlers.MultiHandlerCounter>();
                services.AddSingleton<TestData.Handlers.MetadataCapture>();

                services.AddWarpServer<TestContext>(config =>
                {
                    if (isPostgres)
                    {
                        config.UsePostgreSql();
                    }
                    else if (isSqlite)
                    {
                        // Warp's default Schema stays: SQLite ignores it (SqliteSchemaTests).
                        config.UseSqlite();
                    }
                    else
                    {
                        config.UseSqlServer();
                    }

                    config.WorkerCount = 5;
                    config.Queues = ["a-critical", "b-default", "c-low", "default", "high"];
                    config.PollingInterval = TimeSpan.FromMilliseconds(100);
                    config.CancellationCheckInterval = TimeSpan.FromSeconds(1);
                    config.OrchestrationInterval = TimeSpan.FromMilliseconds(100);
                    config.MessageRoutingInterval = TimeSpan.FromMilliseconds(100);
                    config.InvisibilityTimeout = TimeSpan.FromMinutes(1);
                    config.HealthCheckInterval = TimeSpan.FromMilliseconds(200);
                    config.LogFlushInterval = TimeSpan.FromMilliseconds(100);

                    // Disable idle-polling backoff in tests: workers must pick up a new job
                    // within PollingInterval, not up to MaxPollingInterval (30s default).
                    // Without this, the first job enqueued after an idle period waits for
                    // the exponentially-grown sleep to expire.
                    config.MaxPollingInterval = TimeSpan.FromMilliseconds(100);
                    config.PollingIntervalFactor = 1.0;

                    // Run stale-recovery fast so crash-recovery tests don't need multi-second
                    // waits. Production default is 30s; 1s is 30x faster without being so
                    // aggressive that it races worker keep-alive refreshes under two-server load.
                    config.StaleJobRecoveryInterval = TimeSpan.FromSeconds(1);

                    // Tests configure short retry delays (1s); keep the Scheduled→Enqueued
                    // sweep tight so retry loops don't stall waiting for the 5s default.
                    config.ScheduledActivationInterval = TimeSpan.FromMilliseconds(250);

                    // Turn off the auto Counter→Statistic aggregator. No test relies on it
                    // firing automatically — tests that need aggregation invoke
                    // TestTasks.CreateCounterAggregator(...).AggregateCountersAsync(...) directly.
                    // Leaving it on creates a 5s race against any test that reads Counter rows.
                    config.CounterAggregationInterval = null;

                    // Same rationale for the other periodic metrics loops (§8.26/§8.30/§8.31): no ordinary
                    // integration test needs them firing, and every extra server-task loop borrows a pooled
                    // SqlConnection against the shared SQL Server instance. Under load a command cancelled by
                    // the 5s CommandTimeout returns its connection to the pool in a busy/attention-sent state,
                    // so the next borrower hits SqlException 3980 ("another request is running in the same
                    // session" — MARS is off in the test connection string) and the worker/save fails
                    // transiently. Their feature tests drive the task directly (StatisticRollupTestsBase,
                    // BacklogSamplerTestsBase, SloEvaluatorTestsBase, MetricRollupTestsBase), so disabling the
                    // loops here costs no coverage; a test that needs one re-enables it via the configure
                    // callback (which runs next).
                    config.StatisticRollupInterval = null;
                    config.BacklogSampleInterval = null;
                    config.SloEvaluationInterval = null;
                    config.MetricRollupInterval = null;

                    // Tests expect a woken server task to run at once (rule 6.18 folds wakes in production).
                    config.ServerTaskSignalInterval = TimeSpan.Zero;

                    // The public-address guard is on by default since 8.1 and would replace the stub primary handlers
                    // the webhook tests install (and refuse example.test / loopback receivers). The tests that cover
                    // the guard turn it back on explicitly in their own configure.
                    config.AddWebhooks(w => w.PublicAddressesOnly = false);

                    configure?.Invoke(config);

                    config.AddRetry(o =>
                    {
                        o.MaxRetries = 1;
                        o.Delays = [1];
                    });
                    config.AddConcurrency();
                    config.AddRateLimit();
                    config.AddNoRestart();
                    config.AddCircuitBreaker(o =>
                    {
                        o.Threshold = 1000;
                        o.Duration = TimeSpan.FromHours(1);
                        o.ResetJitter = TimeSpan.FromSeconds(1);
                    });
                    config.AddTimeout();
                });

                // Every test server tracks its worker loops, so WaitForPauseState can wait for the pause to reach
                // them; a test that registers its own PauseStateHolder below replaces it.
                services.AddSingleton<PauseStateHolder>(new WorkerLoopPauseTracker());
                configureServices?.Invoke(services);
            })
            .Build();
        TestLifecycleTrace.Record("Host.Build returned");

        var serverId = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WarpServerConfiguration>>().Value.ServerId;

        // SQL Server only: warm the per-test connection pool with a single sequential Open
        // before IHost.StartAsync fans out the worker + server-task fleet. Without this, the
        // 5 workers + ~8 server-task loops all hit OpenAsync on a cold pool simultaneously and
        // can trip a server-side State 7 ("error while evaluating the password") under the
        // login burst — see issue #205. The lonely warm-up call primes SQL Server's auth path
        // and seeds the pool with one cached physical connection. Npgsql doesn't have the
        // same pathology, so we skip it there.
        if (!isPostgres && !isSqlite)
        {
            ServerLifecycleTrace.Record(serverId, "SqlServer pool warm-up starting");
            await using var warmup = new SqlConnection(connectionString);
            await warmup.OpenAsync(Xunit.TestContext.Current.CancellationToken);
            ServerLifecycleTrace.Record(serverId, "SqlServer pool warm-up returned");
        }

        // Registered before the start, so a start that fails or is cancelled part way (a timed-out test)
        // still stops the services it already started before the next test resets the database.
        RunningTestServers.Started(fixture, serverId);
        try
        {
            ServerLifecycleTrace.Record(serverId, "IHost.StartAsync starting");
            await host.StartAsync(Xunit.TestContext.Current.CancellationToken);
            ServerLifecycleTrace.Record(serverId, "IHost.StartAsync returned");

            // Gate test return on the push listener finishing its registration (Postgres LISTEN on
            // the wire / SQL Server Service Broker setup done). Without this the first publish
            // races the listener and can be silently dropped — see issue #201. NullNotificationTransport
            // completes ListenerReady immediately, so tests not using push pay nothing.
            var transport = host.Services.GetRequiredService<IWarpNotificationTransport>();
            await transport.ListenerReady.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
        }
        catch
        {
            _ = await StopAndDisposeAsync(host, fixture, serverId);
            throw;
        }

        TestLifecycleTrace.Record($"WarpTestServer.StartAsync returned (server={serverId})");

        return new WarpTestServer(host, fixture);
    }

    /// <summary>
    /// Starts a test server with a <see cref="FakeTimeProvider"/> injected as the
    /// <see cref="TimeProvider"/> singleton. Because fake-time advances also age out
    /// <c>LastKeepAlive</c> and <c>LastHeartbeatTime</c>, the following background tasks are
    /// fully disabled so a time jump doesn't trigger spurious side-effects:
    /// <list type="bullet">
    ///   <item><c>StaleJobRecovery</c> (disabled via <c>StaleJobRecoveryInterval = null</c>)</item>
    ///   <item><c>ServerCleanup</c> (disabled via <c>ServerCleanupInterval = null</c>) — prevents
    ///     cascade-delete of <c>BackgroundServiceInstance</c> / <c>BackgroundServiceLease</c> rows
    ///     when fake time is advanced past <c>HealthCheckTimeout</c></item>
    ///   <item><c>Heartbeat</c> (disabled via <c>HealthCheckInterval = null</c>)</item>
    /// </list>
    /// <c>InvisibilityTimeout</c> and <c>HealthCheckTimeout</c> are set to 365 days so that even
    /// if a residual server-task poll fires, no stale-detection logic triggers.
    /// <para>
    /// Call <c>time.Advance(TimeSpan)</c> in the test to drive supervisor or timeout-pipeline
    /// timing forward without any real wall-clock dependency.
    /// </para>
    /// </summary>
    public static Task<WarpTestServer> StartWithFakeTime(
        IDatabaseFixture fixture,
        FakeTimeProvider time,
        Action<WarpServerBuilder<TestContext>>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        return StartAsync(
            fixture,
            configure: cfg =>
            {
                cfg.StaleJobRecoveryInterval = null;
                cfg.InvisibilityTimeout = TimeSpan.FromDays(365);
                cfg.ServerCleanupInterval = null;
                cfg.HealthCheckInterval = null;
                cfg.HealthCheckTimeout = TimeSpan.FromDays(365);
                configure?.Invoke(cfg);
            },
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(time);
                configureServices?.Invoke(services);
            });
    }

    public async Task WaitForJobState(Guid jobId, State state, TimeSpan? timeout = null)
    {
        // Default 5s — with idle backoff disabled (see WarpTestServer.StartAsync), worker
        // pickup is bounded by PollingInterval (100ms). Any wait beyond 5s indicates a real
        // bug, not "needs more time". Tests that exercise slower pipelines (retries with
        // configured delays, stale recovery) pass an explicit larger timeout.
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(5);
        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var currentState = await CreateContext().Set<Job>()
                .Where(x => x.Id == jobId)
                .Select(x => x.CurrentState)
                .FirstOrDefaultAsync(Xunit.TestContext.Current.CancellationToken);

            if (currentState == state)
            {
                return;
            }

            await Task.Delay(100, Xunit.TestContext.Current.CancellationToken);
        }

        var finalState = await CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .FirstOrDefaultAsync(Xunit.TestContext.Current.CancellationToken);

        throw new TimeoutException($"Job {jobId} did not reach state {state} within {effectiveTimeout}. Current state: {finalState}");
    }

    /// <summary>
    /// Waits until the job has exactly <paramref name="expected"/> committed log rows of one event type, and
    /// fails with the count it found otherwise.
    /// <para>
    /// For rows that can land AFTER the job's terminal state is visible. A "Processing" row is deferred (rule
    /// 6.12): for a job that has run a whole monitor tick the running-job monitor takes it and saves it on its
    /// own, and the worker does not wait for that save before it finalizes the job. Counting those rows the
    /// moment the job reached its state read one short on CI (SQL Server 2025: 2 of 3).
    /// </para>
    /// </summary>
    public async Task WaitForJobLogCount(Guid jobId, string eventType, int expected, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        var count = -1;
        while (DateTime.UtcNow < deadline)
        {
            count = await CreateContext().Set<JobLog>()
                .CountAsync(
                    x => x.JobId == jobId && x.EventType == eventType,
                    Xunit.TestContext.Current.CancellationToken);

            if (count >= expected)
            {
                break;
            }

            await Task.Delay(100, Xunit.TestContext.Current.CancellationToken);
        }

        count.ShouldBe(expected, $"Job {jobId} should have exactly {expected} '{eventType}' log row(s)");
    }

    public async Task WaitForJobLog(Guid jobId, string eventType, TimeSpan? timeout = null)
    {
        // Poll the committed JobLog row (mirrors WaitForJobState). Robust regardless of which
        // context wrote it: the worker and server tasks write JobLog via the Warp server context,
        // which a TContext-scoped interceptor would not observe. The row is committed once written,
        // so polling is deterministic — found within one interval.
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(5);
        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var logged = await CreateContext().Set<JobLog>()
                .AnyAsync(
                    x => x.JobId == jobId && x.EventType == eventType,
                    Xunit.TestContext.Current.CancellationToken);

            if (logged)
            {
                return;
            }

            await Task.Delay(100, Xunit.TestContext.Current.CancellationToken);
        }

        var logs = await GetJobLogs(jobId);
        var eventTypes = string.Join(", ", logs.Select(l => l.EventType));

        throw new TimeoutException(
            $"Job {jobId} did not get log event '{eventType}' within {effectiveTimeout}. Events: {eventTypes}");
    }

    /// <summary>
    /// Polls until every job on <paramref name="queue"/> has left the <see cref="State.Enqueued"/>
    /// state (i.e. a worker has picked it up), without waiting for terminal completion.
    /// Use this when the test wants to observe in-flight / buffered state before shutdown.
    /// </summary>
    public async Task WaitForJobsToLeaveEnqueued(string queue, int expectedCount, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (DateTime.UtcNow < deadline)
        {
            var ctx = CreateContext();
            var totalSeen = await ctx.Set<Job>().CountAsync(j => j.Queue == queue, Xunit.TestContext.Current.CancellationToken);
            var stillEnqueued = await ctx.Set<Job>()
                .CountAsync(j => j.Queue == queue && j.CurrentState == State.Enqueued, Xunit.TestContext.Current.CancellationToken);
            if (totalSeen >= expectedCount && stillEnqueued == 0)
            {
                return;
            }

            await Task.Delay(100, Xunit.TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"Jobs on queue {queue} did not leave Enqueued within {timeout ?? TimeSpan.FromSeconds(15)}");
    }

    // The default sits just under the 10s [TimedFact] budget on purpose. It used to be 30s, so in a
    // default-budget test the runner cancelled the test first and the diagnostics dump below (every
    // job, its logs, the server tasks) was never printed. A test with a raised budget passes its own.
    private static readonly TimeSpan DefaultCompletionTimeout = TimeSpan.FromSeconds(8);

    public async Task WaitForCompletion(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultCompletionTimeout);
        while (DateTime.UtcNow < deadline)
        {
            await using var ctx = CreateContext();
            var active = ctx.Database.IsSqlServer()
                ? await CountActiveJobsSqlServerAsync(ctx, Xunit.TestContext.Current.CancellationToken)
                : await ctx.Set<Job>()
                    .CountAsync(
                        j => j.CurrentState == State.Enqueued
                            || j.CurrentState == State.Scheduled
                            || j.CurrentState == State.Processing
                            || j.CurrentState == State.Awaiting
                            || (j.Kind == JobKind.Message
                                && j.CurrentState != State.Completed
                                && j.CurrentState != State.Failed
                                && j.CurrentState != State.Deleted),
                        Xunit.TestContext.Current.CancellationToken);

            if (active == 0)
            {
                return;
            }

            await Task.Delay(200, Xunit.TestContext.Current.CancellationToken);
        }

        throw new TimeoutException(await _fixture.DumpDiagnosticsAsync(
            $"Not all jobs completed within {(timeout ?? DefaultCompletionTimeout).TotalSeconds:0.#}s.",
            Xunit.TestContext.Current.CancellationToken));
    }

    // The same count on SQL Server, as one statement under a table S lock. Under SQL Server's locking READ COMMITTED a
    // count that reads an index keyed on CurrentState (the plan scans (Kind, CurrentState, CreateTime)) can miss a
    // row that moves BACK in key order while the count runs: the Orchestrator moving a continuation child from
    // Awaiting (2) to Enqueued (1) once its parent completed, after the count has passed the Enqueued keys and before
    // it reaches the Awaiting ones. The count read zero and the test found the child still Enqueued
    // (ContinuationIntegrationTests on CI). TABLOCK waits for the writes in flight and holds new ones off for the
    // few milliseconds of the count, so no row moves while it reads. (A database-wide ALLOW_SNAPSHOT_ISOLATION would
    // also do it, but its row versions add 14 bytes to every row written and fail the page-count plan tests.) The
    // count is the deadlock victim if there is one, and that poll just counts as not done. PostgreSQL's statements
    // already read a snapshot.
    private static async Task<int> CountActiveJobsSqlServerAsync(TestContext ctx, CancellationToken ct)
    {
        var job = ctx.Model.FindEntityType(typeof(Job))!;
        var table = StoreObjectIdentifier.Table(job.GetTableName()!, job.GetSchema());
        var state = job.FindProperty(nameof(Job.CurrentState))!.GetColumnName(table)!;
        var kind = job.FindProperty(nameof(Job.Kind))!.GetColumnName(table)!;
        var tableName = job.GetSchema() is { } schema ? $"[{schema}].[{table.Name}]" : $"[{table.Name}]";

        var connection = ctx.Database.GetDbConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SET DEADLOCK_PRIORITY LOW; "
            + $"SELECT COUNT(*) FROM {tableName} WITH (TABLOCK) "
            + $"WHERE [{state}] IN ({(int)State.Enqueued}, {(int)State.Scheduled}, {(int)State.Processing}, {(int)State.Awaiting}) "
            + $"OR ([{kind}] = {(int)JobKind.Message} AND [{state}] NOT IN ({(int)State.Completed}, {(int)State.Failed}, {(int)State.Deleted}))";
        try
        {
            return (int)(await command.ExecuteScalarAsync(ct))!;
        }
        catch (SqlException e) when (e.Number == 1205)
        {
            return 1;
        }
    }

    public async Task<List<JobLog>> GetJobLogs(Guid jobId)
    {
        return await CreateContext().Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .OrderBy(x => x.Timestamp)
            .AsNoTracking()
            .ToListAsync(Xunit.TestContext.Current.CancellationToken);
    }

    public T GetService<T>()
        where T : notnull
        => _host.Services.GetRequiredService<T>();

    public async Task<Job> GetJob(Guid jobId)
    {
        return await CreateContext().Set<Job>()
            .Where(x => x.Id == jobId)
            .AsNoTracking()
            .FirstAsync(Xunit.TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Polls until the <c>BackgroundServiceInstance</c> row for <paramref name="serviceName"/>
    /// on this server has the expected <paramref name="status"/>, or throws
    /// <see cref="TimeoutException"/> if not reached within <paramref name="timeout"/>.
    /// Use instead of <c>Task.Delay</c> for deterministic state-transition assertions.
    /// </summary>
    public async Task WaitForBackgroundServiceState(
        string serviceName,
        BackgroundServiceStatus status,
        TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(8);

        // Capture ServerId before building any LINQ predicates. EF's expression-tree funcletizer
        // evaluates captured members lazily at materialization time, so a getter that reads from
        // _host.Services would throw ObjectDisposedException if the host disposed between query
        // build and execution (tests that race DisposeAsync against this method, e.g.
        // GracefulShutdownOrderingTests). Same rationale in WaitForBackgroundServiceDeleted.
        var serverId = ServerId;
        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var ctx = CreateContext();
            var current = await ctx.Set<BackgroundServiceInstance>()
                .Where(x => x.ServerId == serverId)
                .Where(x => x.ServiceName == serviceName)
                .Select(x => (BackgroundServiceStatus?)x.Status)
                .FirstOrDefaultAsync(Xunit.TestContext.Current.CancellationToken);

            if (current == status)
            {
                return;
            }

            await Task.Delay(50, Xunit.TestContext.Current.CancellationToken);
        }

        var ctx2 = CreateContext();
        var finalStatus = await ctx2.Set<BackgroundServiceInstance>()
            .Where(x => x.ServerId == serverId)
            .Where(x => x.ServiceName == serviceName)
            .Select(x => (BackgroundServiceStatus?)x.Status)
            .FirstOrDefaultAsync(Xunit.TestContext.Current.CancellationToken);

        throw new TimeoutException(
            $"BackgroundService '{serviceName}' on server {serverId} did not reach status {status} within {effectiveTimeout}. " +
            $"Current status: {finalStatus?.ToString() ?? "row not found"}");
    }

    /// <summary>
    /// Polls until the <c>BackgroundServiceInstance</c> row for <paramref name="serviceName"/>
    /// on this server no longer exists, or throws <see cref="TimeoutException"/>.
    /// Use instead of <c>Task.Delay</c> when asserting graceful-shutdown row deletion.
    /// </summary>
    public async Task WaitForBackgroundServiceDeleted(string serviceName, TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(8);

        // Capture ServerId before DisposeAsync can race the predicate's lazy funcletization —
        // see WaitForBackgroundServiceState for the full rationale.
        var serverId = ServerId;
        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var ctx = CreateContext();
            var exists = await ctx.Set<BackgroundServiceInstance>()
                .Where(x => x.ServerId == serverId)
                .Where(x => x.ServiceName == serviceName)
                .AnyAsync(Xunit.TestContext.Current.CancellationToken);

            if (!exists)
            {
                return;
            }

            await Task.Delay(50, Xunit.TestContext.Current.CancellationToken);
        }

        throw new TimeoutException(
            $"BackgroundService '{serviceName}' instance row on server {serverId} was not deleted within {effectiveTimeout}");
    }

    /// <summary>
    /// Polls the provided <paramref name="condition"/> at a tight cadence until it returns
    /// <see langword="true"/> or <paramref name="timeout"/> expires.
    /// Use for predicate checks that have no dedicated signal (e.g. DB log-row accumulation).
    /// Note: a signal-driven approach is preferred where available — this is a fallback for
    /// cases where the collector flush completes asynchronously without a test-visible signal.
    /// </summary>
    public static Task WaitUntil(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        CancellationToken ct = default) =>
        WaitUntil("Condition", condition, timeout, ct);

    /// <summary>The same wait, naming what was waited for in the timeout it throws.</summary>
    public static async Task WaitUntil(
        string description,
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(10);
        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50, ct);
        }

        throw new TimeoutException($"{description} was not satisfied within {effectiveTimeout}");
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        // Pre-stop diagnostic snapshot, written directly to stderr BEFORE IHost.StopAsync. The
        // earlier design stashed via AsyncLocal expecting IntegrationTestBase.DisposeAsync to
        // drain it later, but xunit's lifecycle phases run on different ExecutionContexts
        // (`IAsyncLifetime.InitializeAsync` / test method body / `IAsyncLifetime.DisposeAsync`
        // are not on a single async flow), so the box reference never made it across.
        // <para>
        // Unconditional by design: the alternative is detecting test failure inline, but
        // <see cref="Xunit.TestContext.Current.TestState"/> isn't yet set when a normal
        // (non-timeout) failing test's <c>await using var server</c> runs disposal. Always
        // dumping accepts the ~50 ms diagnostic query + a few KB of stderr per integration
        // test in exchange for actionable pre-stop state on every flake. Cost was discussed
        // and accepted as part of the issue #208 follow-up.
        // </para>
        // <para>
        // Header is marker-prefixed so flake hunters can grep CI logs for it directly without
        // wading through xunit's per-test output.
        // </para>
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var snapshot = await _fixture.DumpDiagnosticsAsync(
                $"[WARP-PRE-STOP-DIAG server={ServerId}] state captured before IHost.StopAsync:",
                cts.Token);
            await Console.Error.WriteLineAsync(snapshot);
        }
#pragma warning disable CA1031 // capture must never throw — failing to dump is not a reason to fail teardown
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await Console.Error.WriteLineAsync(
                $"[WARP-PRE-STOP-DIAG server={ServerId}] capture failed: {ex.GetType().Name}: {ex.Message}");
        }

        // Read now: ServerId resolves from the host's services, which are gone once it is disposed.
        _stoppedServerId = ServerId;
        (_workEnded, _workLoops) = await StopAndDisposeAsync(_host, _fixture, _stoppedServerId);
    }

    /// <summary>
    /// Waits until every worker loop of this (disposed) server has ended. A host stop that gives up after
    /// <c>ShutdownTimeout</c> returns while a handler that ignores its token is still running; when that
    /// handler returns, its worker still finalizes the job. A test that releases such a handler after
    /// disposing the server waits for this, so nothing of it writes to the database once the test has returned.
    /// Returns false if they have not ended within <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> WaitForWorkToEndAsync(TimeSpan timeout)
    {
        try
        {
            await _workEnded.WaitAsync(timeout, Xunit.TestContext.Current.CancellationToken);

            return true;
        }
        catch (TimeoutException)
        {
            // Which loop is stuck is the whole question when this fails; the assertion message cannot say it.
            var stuck = _workLoops.Where(x => !x.Loop.IsCompleted).ToList();
            await Console.Error.WriteLineAsync(
                $"[WARP-WORK-NOT-ENDED server={_stoppedServerId}] still running after {timeout}: {string.Join(", ", stuck.Select(x => x.Name))}");
            foreach (var loop in stuck)
            {
                await Console.Error.WriteLineAsync(
                    $"[WARP-WORK-NOT-ENDED server={_stoppedServerId}] {loop.Name} awaits:{Environment.NewLine}{string.Join(Environment.NewLine, AsyncChain.Describe(loop.Loop))}");
                await Console.Error.WriteLineAsync(
                    $"[WARP-WORK-NOT-ENDED server={_stoppedServerId}] pending async methods of {loop.Name} and its parts:{Environment.NewLine}{string.Join(Environment.NewLine, AsyncChain.DescribeMethodsOf(Parts(loop.Owner)))}");
                if (string.Equals(loop.Name, "ServerTaskHost", StringComparison.Ordinal))
                {
                    await Console.Error.WriteLineAsync($"[WARP-WORK-NOT-ENDED server={_stoppedServerId}] {ServerTaskRuns(loop.Owner)}");
                }
            }

            if (_fixture is SqliteClassFixture sqlite)
            {
                await Console.Error.WriteLineAsync($"[WARP-WORK-NOT-ENDED server={_stoppedServerId}] {WriteGateState(sqlite)}");
            }

            return false;
        }
    }

    // Never the test's token (#364): when a [TimedFact] times out, xUnit has already cancelled it, and a
    // stop passed a cancelled token does not wait for the services to finish. The timed-out test's
    // workers went on claiming for seconds, taking the jobs of the next test, which had already reset
    // the same database.
    //
    // The server is reported stopped only once its worker loops have ENDED, not when StopAsync returns: a stop
    // that hit ShutdownTimeout leaves a handler that ignores its token running, and when it returns its worker
    // finalizes the job. Reported stopped at once, the next test's reset ran while that write was in flight
    // and deadlocked with it (40P01 inside Respawner.ResetAsync). The next test's ResetAsync waits for it.
    private static async Task<(Task WorkEnded, IReadOnlyList<WorkLoop> Loops)> StopAndDisposeAsync(IHost host, IDatabaseFixture fixture, Guid serverId)
    {
        Task workEnded;
        IReadOnlyList<WorkLoop> loops;
        try
        {
            ServerLifecycleTrace.Record(serverId, "IHost.StopAsync starting");
            using var stopCts = new CancellationTokenSource(StopBudget);
            await host.StopAsync(stopCts.Token);
            ServerLifecycleTrace.Record(serverId, "IHost.StopAsync returned");
        }
        finally
        {
            loops = WorkerLoops(host);
            host.Dispose();

            // Never faults: a loop that threw has still ended, which is all the next test needs.
            workEnded = Task.WhenAll(loops.Select(x => x.Loop)).ContinueWith(
                x =>
                {
                    _ = x.Exception;
                    ServerLifecycleTrace.Record(serverId, "Worker loops ended");
                    RunningTestServers.Stopped(fixture, serverId);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return (workEnded, loops);
    }

    // Every background loop of the host, including the worker loops WarpSingleWorkerHost and WarpDispatcherHost
    // start themselves and keep in a private list, and each completion flusher's loop. Read by reflection: the
    // fixture must not need a production seam. A renamed field fails loudly here rather than silently waiting
    // for nothing.
    private static List<WorkLoop> WorkerLoops(IHost host)
    {
        var hosted = host.Services.GetServices<IHostedService>().ToList();
        var loops = hosted
            .OfType<BackgroundService>()
            .Select(x => new WorkLoop(LoopName(x), x.ExecuteTask ?? Task.CompletedTask, x))
            .ToList();

        foreach (var service in hosted.Where(x => x.GetType().IsGenericType))
        {
            var definition = service.GetType().GetGenericTypeDefinition();
            if (definition != typeof(WarpSingleWorkerHost<>) && definition != typeof(WarpDispatcherHost<>))
            {
                continue;
            }

            var workers = (IEnumerable<BackgroundService>)PrivateField(service, "_workers")!;
            loops.AddRange(workers.Select((x, i) => new WorkLoop($"{LoopName(x)} #{i}", x.ExecuteTask ?? Task.CompletedTask, x)));
            var lateWork = service is WarpDispatcherHost<TestContext> dispatcherHost ? dispatcherHost.LateWork : ((WarpSingleWorkerHost<TestContext>)service).LateWork;
            loops.Add(new WorkLoop($"{LoopName(service)} late work", lateWork, service));

            if (definition == typeof(WarpDispatcherHost<>))
            {
                var flushers = (System.Collections.IEnumerable)PrivateField(service, "_flushers")!;
                loops.AddRange(flushers.Cast<object>().Select((x, i) => new WorkLoop($"{LoopName(x)} #{i}", (Task?)PrivateField(x, "_loop", allowNull: true) ?? Task.CompletedTask, x)));
            }
        }

        return loops;
    }

    private static string LoopName(object owner) => owner.GetType().Name.Split('`')[0];

    private static object? PrivateField(object owner, string name, bool allowNull = false)
    {
        var field = owner.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{owner.GetType().Name} has no field {name}; WarpTestServer.WorkerLoops must follow the rename.");
        var value = field.GetValue(owner);

        return allowNull ? value : value ?? throw new InvalidOperationException($"{owner.GetType().Name}.{name} is null.");
    }

    // The cluster task runs still in progress (a run is started through Task.Run, so its chain cannot be read from
    // here) and whether the scheduler still took the pre-lease lock, which on SQLite is a file lock.
    private static string ServerTaskRuns(object host)
    {
        var scheduler = PrivateField(host, "_scheduler", allowNull: true);
        if (scheduler == null)
        {
            return "no cluster task scheduler";
        }

        var entries = ((System.Collections.IDictionary)PrivateField(scheduler, "_entries")!).Values.Cast<object>();
        var running = entries
            .Where(x => x.GetType().GetProperty("Running")!.GetValue(x) is Task { IsCompleted: false })
            .Select(x => x.GetType().GetProperty("Name")!.GetValue(x))
            .ToList();
        var legacy = PrivateField(scheduler, "_legacyServersAlive");

        return $"cluster task runs in progress: [{string.Join(", ", running)}]; legacyServersAlive={legacy}";
    }

    private static string WriteGateState(SqliteClassFixture fixture)
    {
        var gate = Warp.Provider.Sqlite.SqliteWriteGate.ForFile(fixture.DatabaseFile);
        var holder = gate.Holder;
        if (holder == null)
        {
            return "SQLite write gate: free";
        }

        var since = (long)PrivateField(gate, "_heldSince")!;

        return $"SQLite write gate: held by {holder.GetType().Name}#{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(holder)} for {System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds:0.0} s";
    }

    // The object and what its fields hold, one level down (a scheduler, the items of a list of loops): the
    // instances whose async methods a stuck loop can be waiting in.
    private static List<object> Parts(object owner)
    {
        var parts = new List<object> { owner };
        foreach (var field in owner.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
        {
            var value = field.GetValue(owner);
            if (value is null or string || value.GetType().IsValueType)
            {
                continue;
            }

            parts.Add(value);
            if (value is System.Collections.ICollection items)
            {
                parts.AddRange(items.Cast<object?>().OfType<object>());
            }
        }

        return parts;
    }

    private sealed record WorkLoop(string Name, Task Loop, object Owner);
}
