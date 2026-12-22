using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Ledger;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.FaultSuite;

// The fault suite's ledger checker, against ledgers staged by hand. One good ledger passes; each test then
// breaks exactly one thing and asserts the checker names the invariant it breaks. The good ledger holds one job
// the fault could not reach (claimed once, run once) and one it could (run on a process that died, requeued by
// recovery, run again elsewhere), with the outcome stats each implies.
[GenerateDatabaseTests]
public abstract class LedgerCheckTestsBase : IAsyncLifetime
{
    private const int DeadPid = 100;
    private const int LivePid = 200;
    private const int OtherPid = 300;

    private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;
    private readonly Guid _untouched = Guid.NewGuid();
    private readonly Guid _faulted = Guid.NewGuid();

    protected LedgerCheckTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task CheckAsync_GoodLedger_Passes()
    {
        await StageAsync(GoodStage());

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        result.Violations.ShouldBeEmpty();
        result.Numbers.Reruns.ShouldBe(1);
        result.Numbers.RecoveryRequeues.ShouldBe(1);
        result.Numbers.StatsDeficit.ShouldBe(0);
    }

    [TimedFact]
    public async Task CheckAsync_AcceptedJobWithNoRow_FailsL1()
    {
        await StageAsync(GoodStage());
        var input = GoodInput() with { Jobs = [.. GoodInput().Jobs, new ExpectedJob(Guid.NewGuid(), State.Completed, JobExposure.Untouched)] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldContain("L1");
    }

    [TimedFact]
    public async Task CheckAsync_JobRowNobodyAccepted_FailsL1()
    {
        var stage = GoodStage();
        stage.Jobs.Add(Job(Guid.NewGuid(), State.Completed));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L1"]);
    }

    [TimedFact]
    public async Task CheckAsync_JobEndedInAnotherState_FailsL2()
    {
        var stage = GoodStage();
        stage.Jobs[0].CurrentState = State.Deleted;
        stage.Logs.RemoveAll(x => x.JobId == _untouched && string.Equals(x.EventType, LedgerEventTypes.Completed, StringComparison.Ordinal));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Deleted, 3, null));

        // One success fewer to count, or the over-count rule (L14) objects too.
        stage.Statistics.RemoveAll(x => string.Equals(x.Key, LedgerStatKeys.Succeeded, StringComparison.Ordinal));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L2"]);
    }

    [TimedFact]
    public async Task CheckAsync_TwoTerminalLogRows_FailsL3()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Completed, 4, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L3"]);
    }

    [TimedFact]
    public async Task CheckAsync_RunIdLeftOnTheRow_FailsL4()
    {
        var stage = GoodStage();
        stage.Jobs[0].RunId = Guid.NewGuid();
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L4"]);
    }

    [TimedFact]
    public async Task CheckAsync_MoreAttemptsThanClaims_FailsL5()
    {
        await StageAsync(GoodStage());
        var input = GoodInput() with { Attempts = [.. GoodInput().Attempts, Attempt(_faulted, LivePid, 30, 31)] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L5"]);
    }

    [TimedFact]
    public async Task CheckAsync_AttemptUnfinishedOnAProcessThatLived_FailsL6()
    {
        await StageAsync(GoodStage());
        var attempts = GoodInput().Attempts
            .Where(x => x.JobId != _untouched)
            .Append(Attempt(_untouched, LivePid, 1, null))
            .ToList();
        var input = GoodInput() with { Attempts = attempts };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L6"]);
    }

    [TimedFact]
    public async Task CheckAsync_SecondAttemptStartedBeforeTheFirstProcessDied_FailsL7()
    {
        await StageAsync(GoodStage());
        var input = GoodInput() with { Deaths = [new ProcessDeath(DeadPid, T0.AddSeconds(25))] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L7"]);
    }

    [TimedFact]
    public async Task CheckAsync_MoreProcessingRowsThanClaims_FailsL8()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Processing, 23, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L8"]);
    }

    [TimedFact]
    public async Task CheckAsync_RequeueOnAJobTheFaultCouldNotReach_FailsL9()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Requeued, 2, null));
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Requeued, Value = 1 });
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.RequeuedRecovery, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L9"]);
    }

    [TimedFact]
    public async Task CheckAsync_RequeueCountOtherThanTheScenarioExpects_FailsL10()
    {
        await StageAsync(GoodStage());
        var jobs = GoodInput().Jobs
            .Select(x => x.Id == _faulted ? x with { ExactRequeues = 2 } : x)
            .ToList();
        var input = GoodInput() with { Jobs = jobs };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L10"]);
    }

    [TimedFact]
    public async Task CheckAsync_UntouchedJobRunTwice_FailsL10()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Enqueued, 2, Guid.NewGuid()));
        await StageAsync(stage);
        var input = GoodInput() with { Attempts = [.. GoodInput().Attempts, Attempt(_untouched, LivePid, 3, 4)] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        // A hand-back comes before the handler, so it allows no second run (L5); the exposure rules object too.
        Codes(result).ShouldBe(["L5", "L10", "L9"], ignoreOrder: true);
    }

    [TimedFact]
    public async Task CheckAsync_HandBackInATrialThatAllowsThem_Passes()
    {
        // A worker that had received the job before its host stopped writes its Processing row with the hand-back.
        // The job is then claimed again and runs once.
        var stage = GoodStage();
        var stopping = Guid.NewGuid();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Processing, 0, stopping));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Enqueued, 0, stopping));
        await StageAsync(stage);
        var input = GoodInput() with { Rules = GoodInput().Rules with { HandBacksAllowed = true } };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        result.Violations.ShouldBeEmpty();
        result.Numbers.HandBacks.ShouldBe(1);
    }

    [TimedFact]
    public async Task CheckAsync_RateLimitRescheduleInATrialThatAllowsPolicyRequeues_Passes()
    {
        await StageAsync(RescheduledStage());
        var input = GoodInput() with { Rules = GoodInput().Rules with { PolicyRequeuesAllowed = true } };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        result.Violations.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task CheckAsync_RateLimitRescheduleInATrialThatDoesNotAllowPolicyRequeues_FailsL13()
    {
        await StageAsync(RescheduledStage());

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L13"]);
    }

    [TimedFact]
    public async Task CheckAsync_RescheduledClaimThatRanTheHandlerAgain_FailsL5()
    {
        // The rescheduled claim allows another claim, not another handler run: three runs after one recovery are one too many.
        await StageAsync(RescheduledStage());
        var input = GoodInput() with
        {
            Attempts = [.. GoodInput().Attempts, Attempt(_faulted, LivePid, 22, 22)],
            Rules = GoodInput().Rules with { PolicyRequeuesAllowed = true },
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldContain("L5");
    }

    [TimedFact]
    public async Task CheckAsync_StoppingWorkersHandBackInATrialThatAllowsPolicyRequeues_Passes()
    {
        // A stopping worker's hand-back counts no requeue, so it must not be taken for a Wait-mode limit's.
        var stage = GoodStage();
        var stopping = Guid.NewGuid();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Processing, 0, stopping));
        var handBack = Log(_untouched, LedgerEventTypes.Enqueued, 0, stopping);
        handBack.Message = LedgerEventTypes.StopHandBackMessage;
        stage.Logs.Add(handBack);
        await StageAsync(stage);
        var input = GoodInput() with { Rules = GoodInput().Rules with { HandBacksAllowed = true, PolicyRequeuesAllowed = true } };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        result.Violations.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task CheckAsync_AttemptCountOtherThanTheScenarioExpects_FailsL10()
    {
        await StageAsync(GoodStage());
        var jobs = GoodInput().Jobs
            .Select(x => x.Id == _faulted ? x with { ExactAttempts = 1 } : x)
            .ToList();
        var input = GoodInput() with { Jobs = jobs };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L10"]);
    }

    [TimedFact]
    public async Task CheckAsync_OverlapExplainedByARecoveryRowWhereAllowed_PassesAndCountsIt()
    {
        await StageAsync(GoodStage());

        // The first attempt ran on past the recovery row (second 22) and the second attempt's start (23): a paused
        // process that came back, not a dead one.
        var attempts = GoodInput().Attempts
            .Where(x => x.ProcessId != DeadPid)
            .Append(Attempt(_faulted, DeadPid, 1, 30))
            .ToList();
        var input = GoodInput() with { Attempts = attempts, Deaths = [], Rules = GoodInput().Rules with { ExplainedOverlapAllowed = true } };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        result.Violations.ShouldBeEmpty();
        result.Numbers.ExplainedOverlaps.ShouldBe(1);
    }

    [TimedFact]
    public async Task CheckAsync_StaleAttemptOverlappingTwoLaterOnes_CountsBothOverlaps()
    {
        // The first attempt ran on from second 1 to 30, past two recoveries (22, 24) and the two later attempts each
        // made possible (23 to 24, 25 to 26); the later two do not overlap each other.
        var stage = GoodStage();
        stage.Logs.RemoveAll(x => x.JobId == _faulted && string.Equals(x.EventType, LedgerEventTypes.Completed, StringComparison.Ordinal));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Requeued, 24, null));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Processing, 25, Guid.NewGuid()));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Completed, 26, Guid.NewGuid()));
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Requeued, Value = 1 });
        stage.Statistics.Single(x => string.Equals(x.Key, LedgerStatKeys.RequeuedRecovery, StringComparison.Ordinal)).Value = 2;
        await StageAsync(stage);

        var input = GoodInput() with
        {
            Jobs = [.. GoodInput().Jobs.Select(x => x.Id == _faulted ? x with { ExactRequeues = 2 } : x)],
            Attempts =
            [
                Attempt(_untouched, LivePid, 1, 2),
                Attempt(_faulted, DeadPid, 1, 30),
                Attempt(_faulted, LivePid, 23, 24),
                Attempt(_faulted, OtherPid, 25, 26),
            ],
            Deaths = [],
            Rules = GoodInput().Rules with { ExplainedOverlapAllowed = true },
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        result.Violations.ShouldBeEmpty();
        result.Numbers.ExplainedOverlaps.ShouldBe(2);
    }

    [TimedFact]
    public async Task CheckAsync_OverlapWhoseRecoveryRowCameAfterTheLaterStart_FailsL7()
    {
        await StageAsync(GoodStage());

        // The second attempt started at second 21, before the recovery row at 22: that row cannot have made its
        // claim possible, so it explains nothing.
        var attempts = GoodInput().Attempts
            .Where(x => x.JobId != _faulted)
            .Append(Attempt(_faulted, DeadPid, 1, 30))
            .Append(Attempt(_faulted, LivePid, 21, 24))
            .ToList();
        var input = GoodInput() with { Attempts = attempts, Deaths = [], Rules = GoodInput().Rules with { ExplainedOverlapAllowed = true } };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L7"]);
    }

    [TimedFact]
    public async Task CheckAsync_RecoveryStatDisagreesWithTheRecoveryRows_FailsL13()
    {
        var stage = GoodStage();
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Requeued, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L13"]);
    }

    [TimedFact]
    public async Task CheckAsync_MoreSuccessesCountedThanCompletedJobs_FailsL14()
    {
        var stage = GoodStage();
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Succeeded, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        Codes(result).ShouldBe(["L14"]);
    }

    [TimedFact]
    public async Task CheckAsync_ControlTrialWithARecovery_FailsL15()
    {
        await StageAsync(GoodStage());
        var input = GoodInput() with { Rules = new TrialRules(Control: true, RecoveryExpected: false, ExplainedOverlapAllowed: false) };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldContain("L15");
    }

    [TimedFact]
    public async Task CheckAsync_ControlTrialCountingTooFew_FailsL15()
    {
        var stage = new Stage();
        stage.Jobs.Add(Job(_untouched, State.Completed));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Processing, 1, Guid.NewGuid()));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Completed, 2, Guid.NewGuid()));
        await StageAsync(stage);
        var input = new LedgerInput(
            [new ExpectedJob(_untouched, State.Completed, JobExposure.Untouched)],
            [Attempt(_untouched, LivePid, 1, 2)],
            [],
            new TrialRules(Control: true, RecoveryExpected: false, ExplainedOverlapAllowed: false));

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        Codes(result).ShouldBe(["L15"]);
    }

    // Warp's own recovery writes the rows the checker reads (event type, no worker id, the stat keys), so a rename
    // on either side fails here rather than turning every real trial's L13 red.
    [TimedFact]
    public async Task CheckAsync_AfterWarpsOwnRecoveryAndARerun_Passes()
    {
        var stale = Job(_faulted, State.Processing);
        stale.CurrentWorkerId = Guid.NewGuid();
        stale.RunId = Guid.NewGuid();
        stale.LastKeepAlive = DateTime.UtcNow.AddHours(-1);
        var stage = new Stage();
        stage.Jobs.Add(stale);
        await StageAsync(stage);
        await TestTasks
            .CreateStaleJobRecovery(_fixture.CreateContext(), TimeProvider.System, TimeSpan.FromMinutes(5))
            .RecoverStaleJobsAsync(CancellationToken.None);
        await CompleteAsRerunAsync(_faulted);
        var input = new LedgerInput(
            [new ExpectedJob(_faulted, State.Completed, JobExposure.Faulted, ExactRequeues: 1)],
            [Attempt(_faulted, DeadPid, 1, null), Attempt(_faulted, LivePid, 20, 21)],
            [new ProcessDeath(DeadPid, T0.AddSeconds(2))],
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false));

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        result.Violations.ShouldBeEmpty();
        result.Numbers.RecoveryRequeues.ShouldBe(1);
    }

    private static string[] Codes(LedgerResult result) =>
        [.. result.Violations.Select(x => x.Invariant).Distinct(StringComparer.Ordinal)];

    private static Job Job(Guid id, State state) =>
        new()
        {
            Id = id,
            Kind = JobKind.Job,
            CurrentState = state,
            Queue = "default",
            Type = "LedgerTestJob",
            Message = "{}",
            CreateTime = T0,
            ScheduleTime = T0,
        };

    private static JobLog Log(Guid jobId, string eventType, int second, Guid? workerId) =>
        new()
        {
            JobId = jobId,
            EventType = eventType,
            Timestamp = T0.AddSeconds(second),
            Level = "Information",
            Message = eventType,
            WorkerId = workerId,
        };

    private static HandlerAttempt Attempt(Guid jobId, int pid, int startSecond, int? finishSecond) =>
        new(jobId, Guid.NewGuid(), pid, T0.AddSeconds(startSecond), finishSecond is { } finish ? T0.AddSeconds(finish) : null);

    private Stage GoodStage()
    {
        var stage = new Stage();
        stage.Jobs.Add(Job(_untouched, State.Completed));
        stage.Jobs.Add(Job(_faulted, State.Completed));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Processing, 1, Guid.NewGuid()));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Completed, 2, Guid.NewGuid()));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Processing, 1, Guid.NewGuid()));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Requeued, 22, null));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Processing, 23, Guid.NewGuid()));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Completed, 24, Guid.NewGuid()));

        // Split across a counter row and a folded statistic row, as a live system leaves them.
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Succeeded, Value = 1 });
        stage.Statistics.Add(new Statistic { Key = LedgerStatKeys.Succeeded, Value = 1 });
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Requeued, Value = 1 });
        stage.Statistics.Add(new Statistic { Key = LedgerStatKeys.RequeuedRecovery, Value = 1 });

        return stage;
    }

    // The recovered claim of the faulted job meets a Wait-mode rate limit: its worker reschedules it before the handler
    // (a Processing and a Scheduled row, one more requeue counted), and a later claim runs it.
    private Stage RescheduledStage()
    {
        var stage = GoodStage();
        var limited = Guid.NewGuid();
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Processing, 22, limited));
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Scheduled, 22, limited));
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Requeued, Value = 1 });

        return stage;
    }

    private LedgerInput GoodInput() =>
        new(
            [
                new ExpectedJob(_untouched, State.Completed, JobExposure.Untouched),
                new ExpectedJob(_faulted, State.Completed, JobExposure.Faulted, ExactRequeues: 1),
            ],
            [
                Attempt(_untouched, LivePid, 1, 2),
                Attempt(_faulted, DeadPid, 1, null),
                Attempt(_faulted, LivePid, 23, 24),
            ],
            [new ProcessDeath(DeadPid, T0.AddSeconds(5))],
            new TrialRules(Control: false, RecoveryExpected: true, ExplainedOverlapAllowed: false));

    private async Task StageAsync(Stage stage)
    {
        await using var context = _fixture.CreateContext();
        context.Set<Job>().AddRange(stage.Jobs);
        context.Set<JobLog>().AddRange(stage.Logs);
        context.Set<Counter>().AddRange(stage.Counters);
        context.Set<Statistic>().AddRange(stage.Statistics);
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    // What a second worker writes when it completes the requeued job: its own Processing and Completed rows and
    // the success count, with the row left clean.
    private async Task CompleteAsRerunAsync(Guid id)
    {
        await using var context = _fixture.CreateContext();
        var worker = Guid.NewGuid();
        await context.Set<Job>()
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(
                x => x.SetProperty(y => y.CurrentState, State.Completed),
                Xunit.TestContext.Current.CancellationToken);
        context.Set<JobLog>().Add(Log(id, LedgerEventTypes.Processing, 20, worker));
        context.Set<JobLog>().Add(Log(id, LedgerEventTypes.Completed, 21, worker));
        context.Set<Counter>().Add(new Counter { Key = LedgerStatKeys.Succeeded, Value = 1 });
        await context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    private sealed class Stage
    {
        public List<Job> Jobs { get; } = [];

        public List<JobLog> Logs { get; } = [];

        public List<Counter> Counters { get; } = [];

        public List<Statistic> Statistics { get; } = [];
    }
}
