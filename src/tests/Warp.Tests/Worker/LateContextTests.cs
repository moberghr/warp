using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Warp.Core;
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

/// <summary>
/// The two writers for handlers that outlive their host (#446), each on a context the pool has only just created:
/// a running server usually hands them one that has been used, which is why <see cref="CompletionAfterHostStopTestsBase"/>
/// sees this only now and then.
/// </summary>
[GenerateDatabaseTests]
public abstract class LateContextTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected LateContextTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task WriteAsWorkersEndAsync_UnusedContextAndDisposedProvider_WritesTheCounters()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var host = BuildHost();
        var buffer = new WarpCounterBuffer();
        var logs = new CapturingLoggerProvider();
        using var worker = new HeldWorker();
        await worker.StartAsync(ct);

        // Act
        var writing = LateCounterWriter.WriteAsWorkersEndAsync([worker], host.Services.GetRequiredService<IServiceScopeFactory>(), buffer, logs.CreateLogger("late"));
        await host.DisposeAsync();
        buffer.Add("late", 1);
        worker.End.SetResult();
        await writing;

        // Assert
        logs.Logs.Select(x => x.Message).ShouldBeEmpty();
        await using var context = _fixture.CreateContext();
        (await context.Set<Counter>().Where(x => x.Key == "late").SumAsync(x => x.Value, ct)).ShouldBe(1);
    }

    [TimedFact]
    public async Task OpenForLateCompletions_UnusedContextAndDisposedProvider_WritesTheCompletion()
    {
        // Arrange
        var ct = Xunit.TestContext.Current.CancellationToken;
        var job = await InsertProcessingJobAsync(ct);
        await using var host = BuildHost();
        var queries = host.Services.GetRequiredService<IWarpSqlQueries<TestContext>>();
        var batch = new CompletionBatch(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger.Instance,
            host.Services.GetRequiredService<IDatabaseExceptionClassifier>(),
            batchSize: 10,
            flushInterval: TimeSpan.FromMinutes(5),
            new WarpCounterBuffer(),
            queries.CompleteJobsAsync);

        // Act
        var late = batch.OpenForLateCompletions(out var scope);
        using var held = scope;
        await host.DisposeAsync();
        late.Add(Completed(job));
        await late.FlushAsync(ct);

        // Assert
        await using var context = _fixture.CreateContext();
        var state = await context.Set<Job>()
            .Where(x => x.Id == job.Id)
            .Select(x => x.CurrentState)
            .SingleAsync(ct);
        state.ShouldBe(State.Completed);
    }

    // As AddWarpServer registers it, without the server's hosted services. Nothing has leased a context yet.
    private AddWarpOnlyTestHost BuildHost() =>
        AddWarpOnlyTestHost.Build(
            _fixture,
            configureServices: services => services.AddScoped<IWarpServerContext>(x => new WarpServerContextView(x.GetRequiredService<WarpContext<TestContext>>())));

    private static PendingCompletion Completed(Job job)
    {
        var owner = JobRunOwner.Of(job, Guid.NewGuid());
        job.CurrentState = State.Completed;
        job.CurrentWorkerId = null;
        job.LastKeepAlive = null;

        return new PendingCompletion(job, owner, [], []);
    }

    private async Task<Job> InsertProcessingJobAsync(CancellationToken ct)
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
        };
        await using var context = _fixture.CreateContext();
        context.Set<Job>().Add(job);
        await context.SaveChangesAsync(ct);

        return job;
    }

    private sealed class HeldWorker : BackgroundService
    {
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => End.Task;
    }
}
