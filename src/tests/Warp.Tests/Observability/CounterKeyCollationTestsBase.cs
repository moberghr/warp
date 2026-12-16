using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Observability;

/// <summary>
/// Counter keys carry values whose case is kept (a browser's error names, custom event names and log levels; routes,
/// job types, queue names). SQL Server's default collation compares keys ignoring case and trailing spaces, so two
/// counters such as <c>TypeError</c> and <c>typeerror</c> name ONE <c>Statistic</c> row there. The aggregator folded
/// them with an ordinal dictionary, inserted both and failed on the primary key; the failing batch was retried every
/// tick and every counter behind it stopped folding. PostgreSQL and SQLite compare byte for byte and keep two rows.
/// </summary>
[GenerateDatabaseTests]
public abstract class CounterKeyCollationTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected CounterKeyCollationTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task AggregateCounters_KeysDifferingOnlyInCase_FoldWithoutFailing()
    {
        await SeedCountersAsync(("clientevent:Error:TypeError", 2), ("clientevent:Error:typeerror", 3));

        var folded = await TickAsync();

        folded.ShouldBe(2);
        await AssertCaseVariantsFoldedAsync("clientevent:Error:TypeError", "clientevent:Error:typeerror", 2, 3);
    }

    [TimedFact]
    public async Task AggregateCounters_KeyDifferingOnlyInCaseFromAStoredRow_AddsToTheStoredRow()
    {
        await SeedStatisticAsync("endpoint:GET /Orders:ok", 10);
        await SeedCountersAsync(("endpoint:GET /orders:ok", 4));

        await TickAsync();

        var stats = await ReadStatisticsAsync();
        if (IsSqlServer())
        {
            stats.ShouldHaveSingleItem();
            stats[0].Key.ShouldBe("endpoint:GET /Orders:ok", "the stored spelling is kept");
            stats[0].Value.ShouldBe(14);

            return;
        }

        stats.Count.ShouldBe(2);
        stats.Single(x => string.Equals(x.Key, "endpoint:GET /Orders:ok", StringComparison.Ordinal)).Value.ShouldBe(10);
        stats.Single(x => string.Equals(x.Key, "endpoint:GET /orders:ok", StringComparison.Ordinal)).Value.ShouldBe(4);
    }

    [TimedFact]
    public async Task AggregateCounters_KeysDifferingOnlyByTrailingSpaces_FoldWithoutFailing()
    {
        await SeedCountersAsync(("clientevent:Event:signup", 1), ("clientevent:Event:signup  ", 5));

        await TickAsync();

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        var stats = await ReadStatisticsAsync();
        if (IsSqlServer())
        {
            stats.ShouldHaveSingleItem();
            stats[0].Key.ShouldBe("clientevent:Event:signup", "the first spelling seen is stored");
            stats[0].Value.ShouldBe(6);

            return;
        }

        stats.Count.ShouldBe(2);
    }

    // The collision used to fail the first batch on every tick, and counters behind it in the table (here a
    // jobstat family that has nothing to do with the bad key) never folded again.
    [TimedFact]
    public async Task AggregateCounters_CaseVariantsInTheFirstBatch_DoNotHoldBackOtherFamilies()
    {
        await SeedCountersAsync(
            ("clientevent:Log:Warning", 1),
            ("clientevent:Log:WARNING", 1),
            ("jobstat:succeeded", 7));

        await TickAsync();

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        var stats = await ReadStatisticsAsync();
        stats.Single(x => string.Equals(x.Key, "jobstat:succeeded", StringComparison.Ordinal)).Value.ShouldBe(7);
    }

    // A key the database equates with another one that the in-memory comparer does not (SQL Server's
    // width-insensitive collation: a full-width letter equals its ASCII letter) still fails the batch's one
    // save. The aggregator then saves the stored rows' sums together and folds the new keys one by one, each
    // matched by the database's own comparison, so the batch is folded and deleted instead of retried forever.
    [TimedFact]
    public async Task AggregateCounters_KeysOnlyTheDatabaseEquates_StillFoldAndLeaveNothingBehind()
    {
        await SeedStatisticAsync("jobstat:failed", 10);
        await SeedCountersAsync(
            ("clientevent:Error:TypeError", 2),
            ("clientevent:Error:ＴypeError", 3),
            ("jobstat:failed", 1));
        using var logs = new CapturingLoggerProvider();

        await TickAsync(logs);

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        var stats = await ReadStatisticsAsync();
        stats.Single(x => string.Equals(x.Key, "jobstat:failed", StringComparison.Ordinal)).Value.ShouldBe(11);
        stats
            .Where(x => x.Key.StartsWith("clientevent:", StringComparison.Ordinal))
            .Sum(x => x.Value)
            .ShouldBe(5);

        // Only SQL Server equates the two spellings, so only there does the batch's save fail and fall back.
        var fellBack = logs.Logs.Any(x => x.Level == LogLevel.Warning && x.Message.Contains("key by key", StringComparison.Ordinal));
        fellBack.ShouldBe(IsSqlServer());
    }

    [TimedFact]
    public async Task RollupStatistics_FineBucketsWhoseKeysDifferOnlyInCase_RollIntoOneHourlyRow()
    {
        var hour = DateTime.UtcNow.AddDays(-3);
        hour = new DateTime(hour.Year, hour.Month, hour.Day, hour.Hour, 0, 0, DateTimeKind.Utc);
        await SeedStatisticAsync("jobstat:Orders.Sync:succeeded" + MetricTiers.Suffix(MetricTier.Fine, hour, 5), 2);
        await SeedStatisticAsync("jobstat:orders.sync:succeeded" + MetricTiers.Suffix(MetricTier.Fine, hour.AddMinutes(5), 5), 3);

        var context = _fixture.CreateContext();
        await using (var transaction = await context.Database.BeginTransactionAsync(Ct))
        {
            await new StatisticRollup<TestContext>(
                    new TestServerContext(context),
                    Options.Create(new WarpServerConfiguration { FineResolutionMinutes = 5 }),
                    TimeProvider.System,
                    NullLogger<StatisticRollup<TestContext>>.Instance,
                    TestTasks.ClassifierFor(context))
                .ExecuteAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        var stats = await ReadStatisticsAsync();
        if (IsSqlServer())
        {
            stats.ShouldHaveSingleItem();
            stats[0].Value.ShouldBe(5);

            return;
        }

        stats.Count.ShouldBe(2);
        stats.Sum(x => x.Value).ShouldBe(5);
    }

    // A queue name comes back from the backlog query's GROUP BY in whatever spelling the database picks; on SQL Server
    // that need not be the spelling its stored backlog key has.
    [TimedFact]
    public async Task SampleBacklog_StoredKeySpelledInAnotherCase_UpdatesWithoutFailing()
    {
        await SeedStatisticAsync("qbacklog:Default:depth", 9);
        await SeedJobAsync("default");

        await new BacklogSampler<TestContext>(
                new TestServerContext(_fixture.CreateContext()),
                TimeProvider.System,
                Options.Create(new WarpServerConfiguration()))
            .ExecuteAsync(Ct);

        var depths = (await ReadStatisticsAsync())
            .Where(x => x.Key.EndsWith(":depth", StringComparison.Ordinal))
            .ToList();
        if (IsSqlServer())
        {
            depths.ShouldHaveSingleItem();
            depths[0].Key.ShouldBe("qbacklog:Default:depth");
            depths[0].Value.ShouldBe(1);

            return;
        }

        depths.Single(x => string.Equals(x.Key, "qbacklog:Default:depth", StringComparison.Ordinal)).Value.ShouldBe(0);
        depths.Single(x => string.Equals(x.Key, "qbacklog:default:depth", StringComparison.Ordinal)).Value.ShouldBe(1);
    }

    // The adapter name has a unique index. Two spellings in one flush used to fail it on SQL Server, and the per-record
    // fallback then dropped every call of the second spelling for good.
    [TimedFact]
    public async Task PersistAdapterCalls_NamesDifferingOnlyInCase_KeepEveryCall()
    {
        await AdapterCallFlusher<TestContext>.PersistBatchAsync(
            _fixture.CreateContext(),
            [AdapterCall("Payments"), AdapterCall("payments")],
            new AdapterRegistry(),
            new WarpConfiguration(),
            TimeProvider.System,
            Ct);

        var context = _fixture.CreateContext();
        (await context.Set<AdapterCallLog>().CountAsync(Ct)).ShouldBe(2);
        var definitions = await context.Set<AdapterDefinition>()
            .Select(x => x.Name)
            .ToListAsync(Ct);
        var counterKeys = await context.Set<Counter>()
            .Select(x => x.Key)
            .ToListAsync(Ct);
        if (IsSqlServer())
        {
            definitions.ShouldBe(["Payments"]);

            // Readers look an adapter's counters up by its definition's name, so both calls count under it.
            counterKeys.ShouldAllBe(x => x.Contains(":Payments:", StringComparison.Ordinal) || x.EndsWith(":Payments", StringComparison.Ordinal));
            (await context.Set<AdapterCallLog>().Select(x => x.AdapterName).Distinct().ToListAsync(Ct)).ShouldBe(["Payments"]);

            return;
        }

        definitions.Count.ShouldBe(2);
        counterKeys.ShouldContain(x => x.Contains(":payments:", StringComparison.Ordinal));
    }

    private static AdapterCallRecord AdapterCall(string adapter)
        => new()
        {
            AdapterName = adapter,
            Operation = "Charge",
            Timestamp = DateTime.UtcNow,
            DurationMs = 1,
            Attempts = 1,
            Outcome = AdapterCallOutcome.Success,
            MachineName = "test-host",
        };

    // Without savepoints (SQL Server with MultipleActiveResultSets turns them off) a failed batch save can leave its
    // earlier statements applied, so folding the batch again could count them twice. The pass must fail instead and
    // roll back whole, leaving every counter for the next tick.
    [TimedFact]
    public async Task AggregateCounters_CollisionWithoutSavepoints_FailsThePassAndKeepsTheCounters()
    {
        await SeedCountersAsync(("clientevent:Error:TypeError", 2), ("clientevent:Error:\uFF34ypeError", 3));

        if (!IsSqlServer())
        {
            // Nothing collides where keys compare exactly, so there is nothing to refold.
            await TickAsync(savepoints: false);
            (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);

            return;
        }

        // The original collision, not a later failure of a refold that ran anyway (which counted the batch twice and
        // then failed on the counters its first save had already deleted).
        var error = await Should.ThrowAsync<DbUpdateException>(() => TickAsync(savepoints: false));
        TestTasks.ClassifierFor(_fixture.CreateContext()).IsUniqueConstraintViolation(error).ShouldBeTrue();

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(2);
        (await ReadStatisticsAsync()).ShouldBeEmpty();
    }

    // The fallback inserts the batch's new keys in halves, so one collision among many new keys is isolated in about
    // 2·log2(n) saves; one save per key would take more than 200 here. Every value must still land exactly once.
    [TimedFact]
    public async Task AggregateCounters_OneCollisionAmongManyNewKeys_IsolatesItInFewSaves()
    {
        const int Keys = 200;
        var counters = Enumerable.Range(0, Keys)
            .Select(x => ($"jobstat:Type{x}:succeeded", x + 1))
            .Append(("clientevent:Error:TypeError", 2))
            .Append(("clientevent:Error:\uFF34ypeError", 3))
            .ToArray();
        await SeedCountersAsync(counters);
        var saves = new SaveCounter();

        await TickAsync(interceptor: saves);

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        var stats = await ReadStatisticsAsync();
        stats.Count(x => x.Key.StartsWith("jobstat:", StringComparison.Ordinal)).ShouldBe(Keys);
        stats.Where(x => x.Key.StartsWith("jobstat:", StringComparison.Ordinal)).Sum(x => x.Value).ShouldBe(Enumerable.Range(1, Keys).Sum());
        stats.Where(x => x.Key.StartsWith("clientevent:", StringComparison.Ordinal)).Sum(x => x.Value).ShouldBe(5);

        // SQL Server: the failed batch save, the stored rows' save, two saves per halving step down to the colliding
        // key (log2(202) < 8) and the counters' delete. Elsewhere nothing collides: the batch saves once.
        if (!IsSqlServer())
        {
            saves.Count.ShouldBe(1);

            return;
        }

        saves.Count.ShouldBeLessThanOrEqualTo(25);
    }

    // Only a key collision may start the fallback. Any other failure (a timeout, a lost connection) must fail the pass:
    // its transaction rolls back, every counter stays for the next pass and nothing is reported as dropped. Folding
    // apart after such a failure would commit the counters' deletion on a save that might have been refused for good.
    [TimedFact]
    public async Task AggregateCounters_SaveFailsForAnotherReason_FailsThePassAndKeepsTheCounters()
    {
        await SeedCountersAsync(("jobstat:MyJob:succeeded", 2), ("clientevent:Error:TypeError", 3));
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var context = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(new FailFirstSave()).Options);
        var aggregator = new CounterAggregator<TestContext>(
            new TestServerContext(context),
            Options.Create(new WarpServerConfiguration()),
            NullLogger<CounterAggregator<TestContext>>.Instance,
            TestTasks.ClassifierFor(context));

        await using (var transaction = await context.Database.BeginTransactionAsync(Ct))
        {
            await Should.ThrowAsync<DbUpdateException>(() => aggregator.AggregateCountersAsync(Ct));
        }

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(2);
        (await ReadStatisticsAsync()).ShouldBeEmpty();
        await aggregator.OnCommittedAsync(Ct);
        DroppedRecordCounters.Drain(DropPipeline.Statistics).ShouldBe(0);
    }

    private async Task<int> TickAsync(CapturingLoggerProvider? logs = null, bool savepoints = true, IInterceptor? interceptor = null)
    {
        // The task runner wraps a tick in one transaction (LocksWithTransaction); the test does the same so a
        // failing save behaves as it does in production.
        var context = _fixture.CreateContext();
        if (interceptor is not null)
        {
            var options = (DbContextOptions<TestContext>)context.GetService<IDbContextOptions>();
            context = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(interceptor).Options);
        }

        context.Database.AutoSavepointsEnabled = savepoints;
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        ILogger<CounterAggregator<TestContext>> logger = logs is null
            ? NullLogger<CounterAggregator<TestContext>>.Instance
            : new Logger<CounterAggregator<TestContext>>(new CapturingLoggerFactory(logs));
        var folded = await new CounterAggregator<TestContext>(
                new TestServerContext(context),
                Options.Create(new WarpServerConfiguration()),
                logger,
                TestTasks.ClassifierFor(context))
            .AggregateCountersAsync(Ct);
        await transaction.CommitAsync(Ct);

        return folded;
    }

    private async Task AssertCaseVariantsFoldedAsync(string first, string second, long firstValue, long secondValue)
    {
        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        var stats = await ReadStatisticsAsync();
        if (IsSqlServer())
        {
            stats.ShouldHaveSingleItem();
            stats[0].Key.ShouldBe(first, "the first spelling seen is stored");
            stats[0].Value.ShouldBe(firstValue + secondValue);

            return;
        }

        stats.Count.ShouldBe(2);
        stats.Single(x => string.Equals(x.Key, first, StringComparison.Ordinal)).Value.ShouldBe(firstValue);
        stats.Single(x => string.Equals(x.Key, second, StringComparison.Ordinal)).Value.ShouldBe(secondValue);
    }

    private bool IsSqlServer() => _fixture.CreateContext().Database.IsSqlServer();

    private async Task SeedCountersAsync(params (string Key, int Value)[] counters)
    {
        var context = _fixture.CreateContext();
        foreach (var (key, value) in counters)
        {
            // One save per row keeps the ids in the order given, which is the order the aggregator reads them in.
            context.Set<Counter>().Add(new Counter { Key = key, Value = value });
            await context.SaveChangesAsync(Ct);
        }
    }

    private async Task SeedJobAsync(string queue)
    {
        var context = _fixture.CreateContext();
        var at = DateTime.UtcNow.AddSeconds(-5);
        context.Set<Job>().Add(new Job
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            CurrentState = State.Enqueued,
            Type = "Test.Type",
            Message = JsonSerializer.Serialize(new { }),
            CreateTime = at,
            ScheduleTime = at,
            Queue = queue,
        });
        await context.SaveChangesAsync(Ct);
    }

    private async Task SeedStatisticAsync(string key, long value)
    {
        var context = _fixture.CreateContext();
        context.Set<Statistic>().Add(new Statistic { Key = key, Value = value });
        await context.SaveChangesAsync(Ct);
    }

    private async Task<List<Statistic>> ReadStatisticsAsync()
    {
        return await _fixture.CreateContext().Set<Statistic>()
            .AsNoTracking()
            .ToListAsync(Ct);
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;

            return ValueTask.FromResult(result);
        }
    }

    // Stands in for a failure that is not a key collision, such as a command timeout.
    private sealed class FailFirstSave : SaveChangesInterceptor
    {
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_failed)
            {
                return ValueTask.FromResult(result);
            }

            _failed = true;

            throw new DbUpdateException("Simulated command timeout.", new TimeoutException());
        }
    }
}
