using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Notifiers;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Slo;

/// <summary>
/// Database coverage for <see cref="SloEvaluator{TContext}"/> (§8.31) — computes attainment/budget/state from the
/// durable metric aggregates and upserts <see cref="SloEvaluation"/>, firing a <c>SloBreached</c> /
/// <c>BacklogBreached</c> operational event on a healthy→breaching edge (post-commit), suppressed while
/// acknowledged. Jobstat counters are seeded at a recent fine (5-min) bucket so they fall in both the objective
/// window and the fast-burn short window.
/// </summary>
[GenerateDatabaseTests]
public abstract class SloEvaluatorTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected SloEvaluatorTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task Evaluate_HealthySuccessRate_UpsertsHealthy_NoAlert()
    {
        var id = await SeedObjectiveAsync(SloKind.SuccessRate, "MyJob", 0.95);
        await SeedJobstatAsync("MyJob", succeeded: 100, failed: 0);
        var spy = new SpyNotifier();

        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Healthy);
        eval.BudgetRemaining.ShouldBeGreaterThan(0.9);
        spy.Received.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Evaluate_BreachingSuccessRate_FiresSloBreached()
    {
        var id = await SeedObjectiveAsync(SloKind.SuccessRate, "MyJob", 0.99);
        await SeedJobstatAsync("MyJob", succeeded: 90, failed: 10); // 90% vs 99% target → budget blown

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Breaching);
        eval.BudgetRemaining.ShouldBeLessThan(0);
        spy.Received.ShouldContain(e => e.Type == WarpEventType.SloBreached);
    }

    [TimedFact]
    public async Task Evaluate_BacklogOverTarget_FiresBacklogBreached()
    {
        var id = await SeedObjectiveAsync(SloKind.BacklogDepth, "default", 100);
        await SeedStatisticAsync("qbacklog:default:depth", 250); // > 100

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Breaching);
        spy.Received.ShouldContain(e => e.Type == WarpEventType.BacklogBreached);
    }

    // On SQL Server the backlog sampler keeps the stored key's spelling of a queue name (the database compares keys
    // ignoring case), so an objective on "default" must still find "qbacklog:Default:depth" there. PostgreSQL and
    // SQLite compare exactly: there the two are different queues.
    [TimedFact]
    public async Task Evaluate_BacklogKeyStoredInAnotherCase_MatchesAsTheDatabaseCompares()
    {
        var id = await SeedObjectiveAsync(SloKind.BacklogDepth, "default", 100);
        await SeedStatisticAsync("qbacklog:Default:depth", 250);

        await RunAsync(new SpyNotifier());

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        var sqlServer = _fixture.CreateContext().Database.IsSqlServer();
        (eval.State == SloState.Breaching).ShouldBe(sqlServer);
    }

    // Type-scoped objectives read their rows by a prefix the database matches, then match the type again in memory.
    [TimedTheory]
    [InlineData(SloKind.SuccessRate)]
    [InlineData(SloKind.ExecutionLatency)]
    [InlineData(SloKind.DeadlineAttainment)]
    public async Task Evaluate_JobTypeStoredInAnotherCase_MatchesAsTheDatabaseCompares(SloKind kind)
    {
        var id = await SeedObjectiveAsync(kind, "myjob", kind == SloKind.ExecutionLatency ? 30_000 : 0.99);
        await SeedJobstatAsync("MyJob", succeeded: 50, failed: 50);
        await SeedExecPctAsync("MyJob", upperMs: 60_000, count: 100);
        await SeedDeadlineAsync("MyJob", count: 100, miss: 50);

        await RunAsync(new SpyNotifier());

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(_fixture.CreateContext().Database.IsSqlServer() ? SloState.Breaching : SloState.NoData);
    }

    [TimedFact]
    public async Task Evaluate_AcknowledgedBreach_DoesNotFire()
    {
        var id = await SeedObjectiveAsync(SloKind.SuccessRate, "MyJob", 0.99);
        await SeedJobstatAsync("MyJob", succeeded: 90, failed: 10);

        // Pre-seed an acknowledged (breaching) evaluation so this tick stays Acknowledged, not a fresh edge.
        var ctx = _fixture.CreateContext();
        ctx.Set<SloEvaluation>().Add(new SloEvaluation { SloDefinitionId = id, State = SloState.Breaching, BudgetRemaining = -1, AcknowledgedUntil = DateTime.UtcNow.AddHours(1), LastEvaluatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync(Ct);

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Acknowledged);
        spy.Received.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Evaluate_ExecutionLatencyOverTarget_AtWidenedBucket_Breaches()
    {
        // Objective p95 < 30s, with samples in the 60s bucket. Only measurable because the job-domain histogram
        // now extends past 10s (§8.31 #1) — before widening, p95 saturated at 10s and this could never breach.
        var id = await SeedObjectiveAsync(SloKind.ExecutionLatency, "SlowJob", 30_000);
        await SeedExecPctAsync("SlowJob", upperMs: 60_000, count: 100);

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.Attainment.ShouldBe(60_000d); // observed p95 = the 60s bucket bound, not capped at 10s
        eval.State.ShouldBe(SloState.Breaching);
        spy.Received.ShouldContain(e => e.Type == WarpEventType.SloBreached);
    }

    [TimedFact]
    public async Task Evaluate_ExecutionLatencyUnderTarget_Healthy()
    {
        var id = await SeedObjectiveAsync(SloKind.ExecutionLatency, "FastJob", 30_000);
        await SeedExecPctAsync("FastJob", upperMs: 5_000, count: 100);

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Healthy);
        spy.Received.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Evaluate_QueueWaitLatencyOverTarget_Breaches()
    {
        var id = await SeedObjectiveAsync(SloKind.QueueWaitLatency, "default", 30_000);
        await SeedQueueWaitPctAsync("default", upperMs: 60_000, count: 100);

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Breaching);
        spy.Received.ShouldContain(e => e.Type == WarpEventType.SloBreached);
    }

    [TimedFact]
    public async Task Evaluate_DeadlineAttainmentBelowTarget_Breaches()
    {
        var id = await SeedObjectiveAsync(SloKind.DeadlineAttainment, "ChargeJob", 0.99);
        await SeedDeadlineAsync("ChargeJob", count: 100, miss: 10); // 90% attainment vs 99% target

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.Attainment.ShouldBe(0.9, 0.0001);
        eval.State.ShouldBe(SloState.Breaching);
        spy.Received.ShouldContain(e => e.Type == WarpEventType.SloBreached);
    }

    [TimedFact]
    public async Task Evaluate_DeadlineAttainmentAllMet_Healthy()
    {
        var id = await SeedObjectiveAsync(SloKind.DeadlineAttainment, "ChargeJob", 0.99);
        await SeedDeadlineAsync("ChargeJob", count: 100, miss: 0);

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.Healthy);
        spy.Received.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Evaluate_NoMatchingData_IsNoData_NoAlert()
    {
        // A typo'd dimension: the objective watches a job type that never emitted metrics. Must read as NoData,
        // not a false-green Healthy (§8.31 SF-3), and must never alert.
        var id = await SeedObjectiveAsync(SloKind.SuccessRate, "GhostJob", 0.99);

        var spy = new SpyNotifier();
        await RunAsync(spy);

        var eval = await EvalAsync(id);
        eval.ShouldNotBeNull();
        eval.State.ShouldBe(SloState.NoData);
        spy.Received.ShouldBeEmpty();
    }

    private async Task<int> SeedObjectiveAsync(SloKind kind, string dimension, double target)
    {
        var ctx = _fixture.CreateContext();
        var def = new SloDefinition { Name = $"{kind} {dimension}", Kind = kind, Dimension = dimension, TargetValue = target, WindowSeconds = 3600, Enabled = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        ctx.Set<SloDefinition>().Add(def);
        await ctx.SaveChangesAsync(Ct);

        return def.Id;
    }

    private async Task SeedJobstatAsync(string dimension, long succeeded, long failed)
    {
        var suffix = MetricTiers.Suffix(MetricTier.Fine, DateTime.UtcNow, 5);
        var ctx = _fixture.CreateContext();
        ctx.Set<Counter>().Add(new Counter { Key = JobStatsKeys.History(JobStatsKeys.TypeMarker, dimension, JobStatsKeys.SucceededToken, suffix), Value = (int)succeeded });
        ctx.Set<Counter>().Add(new Counter { Key = JobStatsKeys.History(JobStatsKeys.TypeMarker, dimension, JobStatsKeys.FailedToken, suffix), Value = (int)failed });
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task SeedExecPctAsync(string jobType, int upperMs, long count)
    {
        var suffix = MetricTiers.Suffix(MetricTier.Fine, DateTime.UtcNow, 5);
        var ctx = _fixture.CreateContext();
        ctx.Set<Counter>().Add(new Counter { Key = JobStatsKeys.PctHistory(JobStatsKeys.TypeMarker, jobType, upperMs, suffix), Value = (int)count });
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task SeedQueueWaitPctAsync(string queue, int upperMs, long count)
    {
        var suffix = MetricTiers.Suffix(MetricTier.Fine, DateTime.UtcNow, 5);
        var ctx = _fixture.CreateContext();
        ctx.Set<Counter>().Add(new Counter { Key = QueueWaitKeys.PctHistory(queue, upperMs, suffix), Value = (int)count });
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task SeedDeadlineAsync(string type, long count, long miss)
    {
        var suffix = MetricTiers.Suffix(MetricTier.Fine, DateTime.UtcNow, 5);
        var ctx = _fixture.CreateContext();
        ctx.Set<Counter>().Add(new Counter { Key = DeadlineKeys.History(type, DeadlineKeys.CountToken, suffix), Value = (int)count });
        if (miss > 0)
        {
            ctx.Set<Counter>().Add(new Counter { Key = DeadlineKeys.History(type, DeadlineKeys.MissToken, suffix), Value = (int)miss });
        }

        await ctx.SaveChangesAsync(Ct);
    }

    private async Task SeedStatisticAsync(string key, long value)
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<Statistic>().Add(new Statistic { Key = key, Value = value });
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task<SloEvaluation?> EvalAsync(int id)
        => await _fixture.CreateContext().Set<SloEvaluation>().AsNoTracking().FirstOrDefaultAsync(x => x.SloDefinitionId == id, Ct);

    private async Task RunAsync(SpyNotifier spy)
    {
        var evaluator = new SloEvaluator<TestContext>(
            new TestServerContext(_fixture.CreateContext()),
            Options.Create(new WarpServerConfiguration()),
            TimeProvider.System,
            TestNotifiers.SpyDispatcher(spy),
            NullLogger<SloEvaluator<TestContext>>.Instance);

        await evaluator.ExecuteAsync(Ct);
        await evaluator.OnCommittedAsync(Ct);
    }
}
