using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Warp.Core;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

// What a host opens at its stop for a handler that outlives it (#446) has to work once the service provider is gone,
// also when the context pool had no used context to hand out: EF builds a context's services and
// loggers on first use, from the provider. These hosts are never started, so the stop's lease is always the pool's first; in a running one it depends
// on what the server tasks hold at that moment, which is how CompletionAfterHostStopTests met it now and then.
[GenerateDatabaseTests]
public abstract class LateWriteContextTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected LateWriteContextTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task WriteAsWorkersEndAsync_ContextNeverUsedBeforeTheProviderIsDisposed_WritesTheCounters()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var logs = new CapturingLoggerProvider();
        var buffer = new WarpCounterBuffer();
        using var worker = new PinnedWorker();
        await worker.StartAsync(ct);

        // Act
        Task written;
        await using (var provider = BuildProvider())
        {
            written = LateCounterWriter.WriteAsWorkersEndAsync([worker], provider.GetRequiredService<IServiceScopeFactory>(), buffer, logs.CreateLogger("late"));
        }

        buffer.AddRange(new Dictionary<string, long>(StringComparer.Ordinal) { ["stats:succeeded"] = 1 });
        worker.End();
        await written.WaitAsync(ct);

        // Assert
        logs.Logs.Where(x => x.Level >= LogLevel.Warning).Select(x => $"{x.Message}{Environment.NewLine}{x.Exception}").ShouldBeEmpty();
        await using var context = _fixture.CreateContext();
        (await context.Set<Counter>().Where(x => x.Key == "stats:succeeded").SumAsync(x => x.Value, ct)).ShouldBe(1);
    }

    // Failed while its job was being deleted: an error row saved by EF in a transaction, and a second statement.
    [TimedTheory]
    [InlineData(false, State.Completed)]
    [InlineData(true, State.Deleted)]
    public async Task OpenForLateCompletions_ContextNeverUsedBeforeTheProviderIsDisposed_WritesTheCompletion(bool failedAndCancelled, State expected)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var job = await InsertProcessingJobAsync(failedAndCancelled ? CancellationMode.Graceful : CancellationMode.None, ct);

        // Act
        CompletionBatch late;
        IDisposable lease;
        await using (var provider = BuildProvider())
        {
            var queries = provider.GetRequiredService<IWarpSqlQueries<TestContext>>();
            var batch = new CompletionBatch(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                NullLogger.Instance,
                provider.GetRequiredService<IDatabaseExceptionClassifier>(),
                batchSize: 50,
                flushInterval: TimeSpan.FromMinutes(5),
                new WarpCounterBuffer(),
                queries.CompleteJobsAsync);
            late = batch.OpenForLateCompletions(out lease);
        }

        var owner = JobRunOwner.Of(job, Guid.NewGuid());
        var ifCancelled = new PendingCancellation(job.ScheduleTime, job.HandlerType, RetriedTimes: 0, DurationMs: 1, owner.WorkerId, TimeSpan.FromHours(1));
        var occurrence = new ErrorOccurrence { Source = ErrorSource.Job, Kind = ErrorKind.Exception, ExceptionType = "Boom", Culprit = "test", Timestamp = DateTime.UtcNow };
        job.CurrentState = failedAndCancelled ? State.Failed : State.Completed;
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;
        late.Add(new PendingCompletion(
            job,
            owner,
            [],
            [],
            Occurrence: failedAndCancelled ? occurrence : null,
            IfCancelled: failedAndCancelled ? ifCancelled : null));
        await late.FlushAsync(ct);
        lease.Dispose();

        // Assert
        await using var context = _fixture.CreateContext();
        (await context.Set<Job>().Where(x => x.Id == job.Id).Select(x => x.CurrentState).SingleAsync(ct)).ShouldBe(expected);
        (await context.Set<ErrorOccurrence>().CountAsync(ct)).ShouldBe(failedAndCancelled ? 1 : 0);
    }

    // The circuit breaker reads its row before the handler and writes after it: for a handler that outlived its host,
    // on a context opened while the provider was alive and used after it was disposed. An insert (no row yet) needs
    // what a read never made.
    [TimedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CircuitBreakerStore_OpenedBeforeTheProviderIsDisposed_CountsAFailureAfter(bool rowExists)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        if (rowExists)
        {
            await using var seed = _fixture.CreateContext();
            seed.Set<CircuitBreakerState>().Add(new CircuitBreakerState { GroupKey = "late", FailureCount = 1, LastFailureAt = DateTime.UtcNow });
            await seed.SaveChangesAsync(ct);
        }

        AsyncServiceScope scope;
        ICircuitBreakerStore store;
        await using (var provider = BuildProvider(x => x.AddCircuitBreaker()))
        {
            scope = provider.CreateAsyncScope();
            store = scope.ServiceProvider.GetRequiredService<ICircuitBreakerStore>();
            await store.GetAsync("late", ct);
        }

        // Act
        await store.RecordFailureAsync("late", threshold: 5, TimeSpan.FromMinutes(1), DateTime.UtcNow, ct);
        await scope.DisposeAsync();

        // Assert
        await using var context = _fixture.CreateContext();
        (await context.Set<CircuitBreakerState>().Where(x => x.GroupKey == "late").Select(x => x.FailureCount).SingleAsync(ct)).ShouldBe(rowExists ? 2 : 1);
    }

    private ServiceProvider BuildProvider(Action<WarpServerBuilder<TestContext>>? configure = null)
    {
        using var probe = _fixture.CreateContext();
        var connectionString = probe.Database.GetConnectionString()!;
        var isPostgres = probe.Database.IsNpgsql();
        var isSqlite = probe.Database.IsSqlite();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(options =>
        {
            if (isPostgres)
            {
                options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
            }
            else if (isSqlite)
            {
                options.UseSqlite(connectionString);
            }
            else
            {
                options.UseSqlServer(connectionString);
            }
        });
        services.AddWarpServer<TestContext>(config =>
        {
            if (isPostgres)
            {
                config.UsePostgreSql();
            }
            else if (isSqlite)
            {
                config.UseSqlite();
            }
            else
            {
                config.UseSqlServer();
            }

            configure?.Invoke(config);
        });

        return services.BuildServiceProvider();
    }

    private async Task<Job> InsertProcessingJobAsync(CancellationMode cancellation, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var job = new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Processing,
            Type = "test",
            Message = "{}",
            CreateTime = now,
            ScheduleTime = now,
            Queue = "default",
            CurrentWorkerId = Guid.NewGuid(),
            LastKeepAlive = now,
            RunId = Guid.NewGuid(),
            CancellationMode = cancellation,
        };
        await using var context = _fixture.CreateContext();
        context.Set<Job>().Add(job);
        await context.SaveChangesAsync(ct);

        return job;
    }

    // A worker whose handler ignores its token: it ends when the test says so.
    private sealed class PinnedWorker : BackgroundService
    {
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void End() => _end.TrySetResult();

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => _end.Task;
    }
}
