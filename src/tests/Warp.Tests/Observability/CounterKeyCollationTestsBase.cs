using System.Data.Common;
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
using Warp.Core.Data;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Metrics;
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

            // Read back and compared in memory, ordinally: a DISTINCT in SQL would use the collation under test.
            var logged = await context.Set<AdapterCallLog>()
                .Select(x => x.AdapterName)
                .ToListAsync(Ct);
            logged.ShouldAllBe(x => string.Equals(x, "Payments", StringComparison.Ordinal));

            return;
        }

        definitions.Count.ShouldBe(2);
        counterKeys.ShouldContain(x => x.Contains(":payments:", StringComparison.Ordinal));
    }

    // Only one spelling is registered, and it arrives second: the database holds both as one definition, which must
    // take the registered spelling's options (here its per-adapter retention cap and summary), not the defaults.
    [TimedFact]
    public async Task PersistAdapterCalls_OnlyTheSecondSpellingRegistered_TakesItsOptions()
    {
        var registry = new AdapterRegistry();
        registry.Register("Payments", new WarpAdapterOptions { CallLogRetentionCount = 7 }, "registered");

        await AdapterCallFlusher<TestContext>.PersistBatchAsync(
            _fixture.CreateContext(),
            [AdapterCall("payments"), AdapterCall("Payments")],
            registry,
            new WarpConfiguration(),
            TimeProvider.System,
            Ct);

        var definitions = await _fixture.CreateContext().Set<AdapterDefinition>()
            .Select(x =>
                new { x.Name, x.CallLogRetentionCount, x.ConfigSummary })
            .ToListAsync(Ct);
        var registered = definitions.Single(x => string.Equals(x.Name, "Payments", StringComparison.Ordinal));
        registered.CallLogRetentionCount.ShouldBe(7);
        registered.ConfigSummary.ShouldBe("registered");
        definitions.Count.ShouldBe(IsSqlServer() ? 1 : 2);
    }

    // SQL Server's default collation also equates a full-width letter with its ASCII one, which the in-memory comparer
    // does not know: the stored definition is found by the database's own comparison.
    [TimedFact]
    public async Task PersistAdapterCalls_StoredNameFullWidth_CountsUnderTheStoredDefinition()
    {
        var seed = _fixture.CreateContext();
        seed.Set<AdapterDefinition>().Add(new AdapterDefinition { Name = "Payments", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        await seed.SaveChangesAsync(Ct);

        await AdapterCallFlusher<TestContext>.PersistBatchAsync(
            _fixture.CreateContext(),
            [AdapterCall("\uFF30ayments")],
            new AdapterRegistry(),
            new WarpConfiguration(),
            TimeProvider.System,
            Ct);

        await AssertWidthVariantsKeptAsync(calls: 1);
    }

    // Both spellings are new in one batch: its save fails, and record by record the second finds the first's definition.
    [TimedFact]
    public async Task PersistAdapterCalls_TwoNewNamesDifferingInWidth_KeepEveryCall()
    {
        await AdapterCallFlusher<TestContext>.PersistWithFallbackAsync(
            _fixture.CreateContext,
            [AdapterCall("Payments"), AdapterCall("\uFF30ayments")],
            new AdapterRegistry(),
            new WarpConfiguration(),
            TimeProvider.System,
            NullLogger.Instance,
            Ct);

        await AssertWidthVariantsKeptAsync(calls: 2);
    }

    [TimedFact]
    public async Task SampleBacklog_StoredKeyFullWidth_UpdatesWithoutFailing()
    {
        await SeedStatisticAsync("qbacklog:\uFF2Frders:depth", 9);
        await SeedJobAsync("Orders");

        await new BacklogSampler<TestContext>(
                new TestServerContext(_fixture.CreateContext()),
                TimeProvider.System,
                Options.Create(new WarpServerConfiguration()))
            .ExecuteAsync(Ct);

        var depths = (await ReadStatisticsAsync())
            .Where(x => x.Key.EndsWith(":depth", StringComparison.Ordinal))
            .ToList();
        depths.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        depths.Sum(x => x.Value).ShouldBe(1);
    }

    [TimedFact]
    public async Task UpsertInstruments_StoredNameFullWidth_MergesWithoutFailing()
    {
        var first = DateTime.UtcNow.AddHours(-1);
        await MetricSinkWriter.UpsertInstrumentsAsync(_fixture.CreateContext(), [Instrument("\uFF4Frders.placed", first)], Ct);

        await MetricSinkWriter.UpsertInstrumentsAsync(_fixture.CreateContext(), [Instrument("orders.placed", first.AddHours(1))], Ct);

        var seen = await _fixture.CreateContext().Set<MetricInstrument>()
            .Select(x => x.LastSeenAt)
            .ToListAsync(Ct);
        seen.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        seen.Max().ShouldBeGreaterThan(first.AddMinutes(30));
    }

    // A miss is asked for by name only when the read found a stored spelling no name of the batch matches: a flush of
    // new names reads the definitions as often for three names as for one, as before the lookup existed.
    [TimedFact]
    public async Task PersistAdapterCalls_NewNames_ReadDefinitionsOnceWhateverTheirNumber()
    {
        var one = new CountSelects("definition");
        await AdapterCallFlusher<TestContext>.PersistBatchAsync(Counted(one), [AdapterCall("Payments")], new AdapterRegistry(), new WarpConfiguration(), TimeProvider.System, Ct);

        var three = new CountSelects("definition");
        await AdapterCallFlusher<TestContext>.PersistBatchAsync(Counted(three), [AdapterCall("Orders"), AdapterCall("Invoices"), AdapterCall("Refunds")], new AdapterRegistry(), new WarpConfiguration(), TimeProvider.System, Ct);

        one.Count.ShouldBe(1);
        three.Count.ShouldBe(1);
    }

    [TimedFact]
    public async Task UpsertInstruments_NewNames_ReadInstrumentsOnceWhateverTheirNumber()
    {
        var seen = DateTime.UtcNow;
        var one = new CountSelects("instrument");
        await MetricSinkWriter.UpsertInstrumentsAsync(Counted(one), [Instrument("orders.placed", seen)], Ct);

        var three = new CountSelects("instrument");
        await MetricSinkWriter.UpsertInstrumentsAsync(Counted(three), [Instrument("orders.paid", seen), Instrument("orders.sent", seen), Instrument("orders.lost", seen)], Ct);

        one.Count.ShouldBe(1);
        three.Count.ShouldBe(1);
    }

    [TimedFact]
    public async Task SampleBacklog_NewQueues_ReadStatisticsOnceWhateverTheirNumber()
    {
        await SeedJobAsync("orders");
        var one = new CountSelects("statistic");
        await new BacklogSampler<TestContext>(new TestServerContext(Counted(one)), TimeProvider.System, Options.Create(new WarpServerConfiguration())).ExecuteAsync(Ct);

        await SeedJobAsync("invoices");
        await SeedJobAsync("refunds");
        await SeedJobAsync("payments");
        var three = new CountSelects("statistic");
        await new BacklogSampler<TestContext>(new TestServerContext(Counted(three)), TimeProvider.System, Options.Create(new WarpServerConfiguration())).ExecuteAsync(Ct);

        one.Count.ShouldBe(1);
        three.Count.ShouldBe(1);
    }

    private static MetricInstrument Instrument(string name, DateTime seenAt)
        => new()
        {
            Name = name,
            Meter = "Shop",
            Kind = MetricKind.Counter,
            FirstSeenAt = seenAt,
            LastSeenAt = seenAt,
        };

    private async Task AssertWidthVariantsKeptAsync(int calls)
    {
        var context = _fixture.CreateContext();
        var logged = await context.Set<AdapterCallLog>()
            .Select(x => x.AdapterName)
            .ToListAsync(Ct);
        logged.Count.ShouldBe(calls);
        (await context.Set<AdapterDefinition>().CountAsync(Ct)).ShouldBe(IsSqlServer() ? 1 : 2);
        if (IsSqlServer())
        {
            logged.ShouldAllBe(x => string.Equals(x, "Payments", StringComparison.Ordinal));
        }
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
        aggregator.UnpublishedDrops.ShouldBe(0);
    }

    // Called directly, outside a transaction, the refold's saves would each commit on their own, before the counters
    // are deleted: a later failure would leave sums folded whose counters fold again next time. Without an enclosing
    // transaction the pass must fail and change nothing.
    [TimedFact]
    public async Task AggregateCounters_CollisionOutsideATransaction_FailsAndKeepsTheCounters()
    {
        await SeedCountersAsync(("clientevent:Error:TypeError", 2), ("clientevent:Error:ＴypeError", 3));
        var context = _fixture.CreateContext();
        var aggregator = new CounterAggregator<TestContext>(
            new TestServerContext(context),
            Options.Create(new WarpServerConfiguration()),
            NullLogger<CounterAggregator<TestContext>>.Instance,
            TestTasks.ClassifierFor(context));

        if (!IsSqlServer())
        {
            // Nothing collides where keys compare exactly.
            await aggregator.AggregateCountersAsync(Ct);
            (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);

            return;
        }

        await Should.ThrowAsync<DbUpdateException>(() => aggregator.AggregateCountersAsync(Ct));

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(2);
        (await ReadStatisticsAsync()).ShouldBeEmpty();
    }

    // The rollup's own fallback: two fine buckets whose hourly targets only SQL Server's collation equates. Committed,
    // the values land once and the sources are gone; rolled back, the sources stay for the next pass.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollupStatistics_TargetsOnlyTheDatabaseEquates_LandOnceOnCommitAndStayOnRollback(bool commit)
    {
        var hour = DateTime.UtcNow.AddDays(-3);
        hour = new DateTime(hour.Year, hour.Month, hour.Day, hour.Hour, 0, 0, DateTimeKind.Utc);
        await SeedStatisticAsync("jobstat:Orders.Sync:succeeded" + MetricTiers.Suffix(MetricTier.Fine, hour, 5), 2);
        await SeedStatisticAsync("jobstat:Ｏrders.Sync:succeeded" + MetricTiers.Suffix(MetricTier.Fine, hour.AddMinutes(5), 5), 3);

        var rollup = await RollupAsync(commit, interceptor: null);

        rollup.UnpublishedDrops.ShouldBe(0);
        var stats = await ReadStatisticsAsync();
        if (!commit)
        {
            stats.Count.ShouldBe(2);
            stats.ShouldAllBe(x => x.Key.Contains(":m5:", StringComparison.Ordinal));

            return;
        }

        stats.ShouldNotContain(x => x.Key.Contains(":m5:", StringComparison.Ordinal));
        stats.Count.ShouldBe(IsSqlServer() ? 1 : 2);
        stats.Sum(x => x.Value).ShouldBe(5);
    }

    // A key the database refuses even on its own (here an interceptor refuses it as a key collision would) is dropped,
    // the rest of the batch lands once, and the drop is published only once the pass has committed: a pass that rolls
    // back keeps every counter and publishes nothing.
    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AggregateCounters_KeyRefusedEvenAlone_IsDroppedAndPublishedOnlyAfterCommit(bool commit)
    {
        await SeedCountersAsync(("jobstat:A:succeeded", 1), ("jobstat:B:succeeded", 2), ("jobstat:refused:succeeded", 4));
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        await using var context = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(new RefuseKey("refused")).Options);
        var aggregator = new CounterAggregator<TestContext>(
            new TestServerContext(context),
            Options.Create(new WarpServerConfiguration()),
            NullLogger<CounterAggregator<TestContext>>.Instance,
            new RefusedKeyClassifier(TestTasks.ClassifierFor(context)));

        await using (var transaction = await context.Database.BeginTransactionAsync(Ct))
        {
            await aggregator.AggregateCountersAsync(Ct);
            aggregator.UnpublishedDrops.ShouldBe(1);
            if (commit)
            {
                await transaction.CommitAsync(Ct);
            }
        }

        var stats = await ReadStatisticsAsync();
        if (!commit)
        {
            (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(3);
            stats.ShouldBeEmpty();

            return;
        }

        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        stats.Select(x => (x.Key, x.Value)).OrderBy(x => x.Key, StringComparer.Ordinal).ShouldBe([("jobstat:A:succeeded", 1L), ("jobstat:B:succeeded", 2L)]);
        using var gate = await DroppedRecordGate.EnterAsync(Ct);
        await aggregator.OnCommittedAsync(Ct);
        aggregator.UnpublishedDrops.ShouldBe(0);
        DroppedRecordCounters.Drain(DropPipeline.Statistics).ShouldBe(1);
    }

    // Between the fold's read of a lone key and its insert another writer commits the same key: the sum goes onto that
    // row. It is neither dropped nor lost with the deleted counters.
    [TimedFact]
    public async Task AggregateCounters_KeyStoredByAnotherWriterBeforeTheInsert_AddsToItsRow()
    {
        SqliteSkip.When(_fixture, "one writer at a time: no other connection can insert while the fold's transaction is open.");
        await SeedCountersAsync(("jobstat:raced:succeeded", 4));
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        var race = new StoreKeyFirst("jobstat:raced:succeeded", 100, _fixture.CreateContext);
        await using var context = new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(race).Options);
        var aggregator = new CounterAggregator<TestContext>(
            new TestServerContext(context),
            Options.Create(new WarpServerConfiguration()),
            NullLogger<CounterAggregator<TestContext>>.Instance,
            new RefusedKeyClassifier(TestTasks.ClassifierFor(context)));

        await using (var transaction = await context.Database.BeginTransactionAsync(Ct))
        {
            await aggregator.AggregateCountersAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        race.Stored.ShouldBeTrue();
        aggregator.UnpublishedDrops.ShouldBe(0);
        (await _fixture.CreateContext().Set<Counter>().CountAsync(Ct)).ShouldBe(0);
        (await ReadStatisticsAsync()).ShouldHaveSingleItem().Value.ShouldBe(104);
    }

    // The rollup's singleton refusal: the refused hourly target's value is dropped, the other lands, every source goes.
    [TimedFact]
    public async Task RollupStatistics_TargetRefusedEvenAlone_IsDroppedAndTheRestLands()
    {
        var hour = DateTime.UtcNow.AddDays(-3);
        hour = new DateTime(hour.Year, hour.Month, hour.Day, hour.Hour, 0, 0, DateTimeKind.Utc);
        await SeedStatisticAsync("jobstat:A:succeeded" + MetricTiers.Suffix(MetricTier.Fine, hour, 5), 2);
        await SeedStatisticAsync("jobstat:refused:succeeded" + MetricTiers.Suffix(MetricTier.Fine, hour, 5), 3);

        var rollup = await RollupAsync(commit: true, interceptor: new RefuseKey("refused"));

        rollup.UnpublishedDrops.ShouldBe(1);
        var stats = await ReadStatisticsAsync();
        stats.ShouldHaveSingleItem();
        stats[0].Key.ShouldStartWith("jobstat:A:succeeded:h1:");
        stats[0].Value.ShouldBe(2);
        using var gate = await DroppedRecordGate.EnterAsync(Ct);
        await rollup.OnCommittedAsync(Ct);
        rollup.UnpublishedDrops.ShouldBe(0);
        DroppedRecordCounters.Drain(DropPipeline.Statistics).ShouldBe(1);
    }

    private async Task<StatisticRollup<TestContext>> RollupAsync(bool commit, IInterceptor? interceptor)
    {
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();
        var builder = new DbContextOptionsBuilder<TestContext>(options);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }

        await using var context = new TestContext(builder.Options);
        var rollup = new StatisticRollup<TestContext>(
            new TestServerContext(context),
            Options.Create(new WarpServerConfiguration { FineResolutionMinutes = 5 }),
            TimeProvider.System,
            NullLogger<StatisticRollup<TestContext>>.Instance,
            new RefusedKeyClassifier(TestTasks.ClassifierFor(context)));
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await rollup.ExecuteAsync(Ct);
        if (commit)
        {
            await transaction.CommitAsync(Ct);
        }

        return rollup;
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
    private TestContext Counted(CountSelects counter)
    {
        var options = (DbContextOptions<TestContext>)_fixture.CreateContext().GetService<IDbContextOptions>();

        return new TestContext(new DbContextOptionsBuilder<TestContext>(options).AddInterceptors(counter).Options);
    }

    // Counts the SELECT commands that read the table whose name contains the marker.
    private sealed class CountSelects(string table) : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var text = command.CommandText.TrimStart();
            if (text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && text.Contains(table, StringComparison.OrdinalIgnoreCase))
            {
                Count++;
            }

            return ValueTask.FromResult(result);
        }
    }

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

    // Refuses every save that inserts a Statistic whose key contains the marker, as a key collision the comparer
    // cannot see would; the same Statistic saved without the marker passes.
    private sealed class RefuseKey(string marker) : SaveChangesInterceptor
    {
        public const string Refusal = "Simulated key collision.";

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var refused = eventData.Context!.ChangeTracker.Entries<Statistic>()
                .Any(x => x.State == EntityState.Added && x.Entity.Key.Contains(marker, StringComparison.Ordinal));
            if (refused)
            {
                throw new DbUpdateException(Refusal);
            }

            return ValueTask.FromResult(result);
        }
    }

    // Refuses the batch that first inserts the key, so the fold goes on to insert it alone, and has another connection
    // store the key just before that insert.
    private sealed class StoreKeyFirst(string key, long value, Func<TestContext> other) : SaveChangesInterceptor
    {
        private bool _refused;

        public bool Stored { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var inserts = eventData.Context!.ChangeTracker.Entries<Statistic>()
                .Any(x => x.State == EntityState.Added && string.Equals(x.Entity.Key, key, StringComparison.Ordinal));
            if (!inserts || Stored)
            {
                return result;
            }

            if (!_refused)
            {
                _refused = true;
                throw new DbUpdateException(RefuseKey.Refusal);
            }

            await using var context = other();
            context.Set<Statistic>().Add(new Statistic { Key = key, Value = value });
            await context.SaveChangesAsync(cancellationToken);
            Stored = true;

            return result;
        }
    }

    // The provider's classifier, which also reads RefuseKey's refusal as a key collision.
    private sealed class RefusedKeyClassifier(IDatabaseExceptionClassifier inner) : IDatabaseExceptionClassifier
    {
        public bool IsUniqueConstraintViolation(DbUpdateException ex) => string.Equals(ex.Message, RefuseKey.Refusal, StringComparison.Ordinal) || inner.IsUniqueConstraintViolation(ex);

        public bool IsTransientDeadlock(Exception ex) => inner.IsTransientDeadlock(ex);
    }
}
