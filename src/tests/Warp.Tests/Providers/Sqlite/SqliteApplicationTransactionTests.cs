using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Provider.Sqlite;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Providers.Sqlite;

// SQLite has one writer, and the application's own context takes Warp's write gate like Warp's contexts do: its open
// write transaction holds every Warp write in the process (spec, Limits). Held shorter than the command timeout it only
// delays them; Warp never takes a running job back for it. A Warp service that writes, called from inside that
// transaction, waits on the gate for the transaction that is waiting for it, and fails as a busy database (the gate's
// SQLITE_BUSY) when the command timeout runs out.
[Trait("Category", "Sqlite")]
public sealed class SqliteApplicationTransactionTests : IntegrationTestBase, IClassFixture<SqliteClassFixture>
{
    private readonly SqliteClassFixture _fixture;

    public SqliteApplicationTransactionTests(SqliteClassFixture fixture)
        : base(fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // Single-worker mode (UseDispatcher = false): it finalizes through EF on the worker's server context, which still
    // tracks the claimed job, so an interceptor can see that finalizing transaction start. The dispatcher's completion
    // is a raw provider statement no interceptor sees.
    [TimedFact]
    public async Task CommitAsync_ApplicationTransactionHeldWhileAJobFinishes_TheJobCompletesOnceAndIsNotRequeued()
    {
        var barrier = new BarrierSignal();
        var finalizing = new FinalizationObserver();
        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            x => x.UseDispatcher = false,
            x =>
            {
                x.AddSingleton(barrier);
                ObserveServerContexts(x, finalizing);
            });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new BarrierRequest());
        await publisher.SaveChangesAsync(Ct);
        (await barrier.Running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the job did not start");
        finalizing.Watch(jobId);
        await using var application = _fixture.CreateContext();
        await using var transaction = await application.Database.BeginTransactionAsync(Ct);
        barrier.CanFinish.Release();
        await finalizing.Begun.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        (await StateOf(jobId)).ShouldBe(State.Processing, "the finalizing transaction has started and waits behind the application's");

        // Act
        await transaction.CommitAsync(Ct);

        // Assert
        await server.WaitForJobState(jobId, State.Completed);
        var logs = await server.GetJobLogs(jobId);
        logs.ShouldNotContain(x => string.Equals(x.EventType, "Requeued", StringComparison.Ordinal));
        logs.Count(x => string.Equals(x.EventType, "Processing", StringComparison.Ordinal)).ShouldBe(1);
    }

    [TimedFact]
    public async Task DeleteJob_FromInsideTheApplicationsOwnOpenTransaction_FailsAsABusyDatabaseAtTheCommandTimeout()
    {
        await using var provider = AddWarpOnly(commandTimeoutSeconds: 1);
        await using var applicationScope = provider.CreateAsyncScope();
        var application = applicationScope.ServiceProvider.GetRequiredService<TestContext>();
        await using var transaction = await application.Database.BeginTransactionAsync(Ct);
        await using var scope = provider.CreateAsyncScope();
        var commands = scope.ServiceProvider.GetRequiredService<IJobCommandService>();

        var exception = await Should.ThrowAsync<SqliteException>(() => commands.DeleteJob(Guid.NewGuid()));

        exception.SqliteErrorCode.ShouldBe(5);
        exception.Message.ShouldContain("write gate");
        new SqliteExceptionClassifier().IsTransientDeadlock(exception).ShouldBeTrue();
    }

    // The observer goes on Warp's server contexts ahead of the provider's own interceptors, so it sees a transaction
    // start before the write gate is taken for it.
    private static void ObserveServerContexts(IServiceCollection services, FinalizationObserver observer)
    {
        var registered = services.Last(x => x.ServiceType == typeof(IWarpServerContextConfigurator));
        services.Remove(registered);
        services.AddSingleton<IWarpServerContextConfigurator>(new ObservedConfigurator((IWarpServerContextConfigurator)registered.ImplementationInstance!, observer));
    }

    private async Task<State> StateOf(Guid jobId)
    {
        await using var read = _fixture.CreateContext();

        return await read.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .Select(x => x.CurrentState)
            .SingleAsync(Ct);
    }

    private ServiceProvider AddWarpOnly(int commandTimeoutSeconds)
    {
        var connectionString = new SqliteConnectionStringBuilder(_fixture.ConnectionString) { DefaultTimeout = commandTimeoutSeconds }.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite(connectionString));
        services.AddWarp<TestContext>(x => x.UseSqlite());

        return services.BuildServiceProvider();
    }

    private sealed class ObservedConfigurator(IWarpServerContextConfigurator inner, FinalizationObserver observer) : IWarpServerContextConfigurator
    {
        public bool Supports(DbContextOptions applicationOptions) => inner.Supports(applicationOptions);

        public void Configure(DbContextOptionsBuilder optionsBuilder, IServiceProvider applicationServices)
        {
            optionsBuilder.AddInterceptors(observer);
            inner.Configure(optionsBuilder, applicationServices);
        }
    }

    // Completes Begun when a transaction starts on a context that tracks the watched job: the worker's finalization.
    private sealed class FinalizationObserver : DbTransactionInterceptor
    {
        private Guid _jobId;
        private volatile bool _watching;

        public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Watch(Guid jobId)
        {
            _jobId = jobId;
            _watching = true;
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Observe(eventData.Context);

            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
        {
            Observe(eventData.Context);

            return result;
        }

        private void Observe(DbContext? context)
        {
            if (_watching
                && context is not null
                && context.ChangeTracker.Entries<Job>().Any(x => x.Entity.Id == _jobId))
            {
                Begun.TrySetResult();
            }
        }
    }
}
