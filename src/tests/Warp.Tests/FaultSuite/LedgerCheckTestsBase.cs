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
// breaks exactly one thing and asserts the exact violations it yields (invariant, job and detail), one test per
// branch of the checker at least. The good ledger holds one job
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
        var missing = Guid.NewGuid();
        var input = GoodInput() with { Jobs = [.. GoodInput().Jobs, new ExpectedJob(missing, State.Completed, JobExposure.Untouched)] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(result, new LedgerViolation("L1", missing, "0 job rows, expected exactly one"));
    }

    [TimedFact]
    public async Task CheckAsync_JobRowNobodyAccepted_FailsL1()
    {
        var stage = GoodStage();
        var phantom = Guid.NewGuid();
        stage.Jobs.Add(Job(phantom, State.Completed));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L1", phantom, "a job row exists that no committed enqueue produced"));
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

        ShouldBeExactly(result, new LedgerViolation("L2", _untouched, "ended Deleted, expected Completed"));
    }

    [TimedFact]
    public async Task CheckAsync_TwoTerminalLogRows_FailsL3()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Completed, 4, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L3", _untouched, "2 terminal log rows, expected exactly one"));
    }

    [TimedFact]
    public async Task CheckAsync_TerminalLogRowNamingAnotherState_FailsL3()
    {
        var stage = GoodStage();
        stage.Logs.RemoveAll(x => x.JobId == _untouched && string.Equals(x.EventType, LedgerEventTypes.Completed, StringComparison.Ordinal));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Failed, 2, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L3", _untouched, "terminal log row says Failed, the row says Completed"));
    }

    [TimedFact]
    public async Task CheckAsync_RunIdLeftOnTheRow_FailsL4()
    {
        var stage = GoodStage();
        var runId = Guid.NewGuid();
        stage.Jobs[0].RunId = runId;
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L4", _untouched, $"row not clean: run id {runId}, worker -, keep-alive -, cancellation None"));
    }

    [TimedFact]
    public async Task CheckAsync_MoreAttemptsThanClaims_FailsL5()
    {
        await StageAsync(GoodStage());
        var input = GoodInput() with { Attempts = [.. GoodInput().Attempts, Attempt(_faulted, LivePid, 30, 31)] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(result, new LedgerViolation("L5", _faulted, "3 handler attempts but only 2 claims that could run the handler"));
    }

    [TimedFact]
    public async Task CheckAsync_AttemptUnfinishedOnAProcessThatLived_FailsL6()
    {
        // The faulted job's first attempt never finished, on a process that never died (a recovery row explains the
        // overlap with the second, which this trial allows): only the unfinished attempt is wrong.
        await StageAsync(GoodStage());
        var lost = Attempt(_faulted, OtherPid, 1, null);
        var input = GoodInput() with
        {
            Attempts = [Attempt(_untouched, LivePid, 1, 2), lost, Attempt(_faulted, LivePid, 23, 24)],
            Rules = GoodInput().Rules with { ExplainedOverlapAllowed = true },
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(result, new LedgerViolation("L6", _faulted, $"attempt {lost.AttemptId} on pid {OtherPid} never finished, and that process did not die"));
    }

    [TimedFact]
    public async Task CheckAsync_CompletedJobWithNoFinishedAttempt_FailsL6()
    {
        // Both attempts of the faulted job died with their processes, yet the job reads Completed.
        await StageAsync(GoodStage());
        var input = GoodInput() with
        {
            Attempts = [Attempt(_untouched, LivePid, 1, 2), Attempt(_faulted, DeadPid, 1, null), Attempt(_faulted, OtherPid, 23, null)],
            Deaths = [new ProcessDeath(DeadPid, T0.AddSeconds(5)), new ProcessDeath(OtherPid, T0.AddSeconds(25))],
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(result, new LedgerViolation("L6", _faulted, "completed, but no handler attempt finished"));
    }

    [TimedFact]
    public async Task CheckAsync_SecondAttemptStartedBeforeTheFirstProcessDied_FailsL7()
    {
        await StageAsync(GoodStage());
        var first = Attempt(_faulted, DeadPid, 1, null);
        var second = Attempt(_faulted, LivePid, 23, 24);
        var input = GoodInput() with
        {
            Attempts = [Attempt(_untouched, LivePid, 1, 2), first, second],
            Deaths = [new ProcessDeath(DeadPid, T0.AddSeconds(25))],
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(
            result,
            new LedgerViolation("L7", _faulted, $"attempt {second.AttemptId} (pid {LivePid}) started while attempt {first.AttemptId} (pid {DeadPid}) still ran; a recovery row explains it, but this trial allows no overlap"));
    }

    [TimedFact]
    public async Task CheckAsync_MoreProcessingRowsThanClaims_FailsL8()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_faulted, LedgerEventTypes.Processing, 23, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L8", _faulted, "3 Processing log rows but only 2 claims"));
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

        ShouldBeExactly(result, new LedgerViolation("L9", _untouched, "1 recovery requeues on a job the fault could not reach"));
    }

    [TimedFact]
    public async Task CheckAsync_HandBackInATrialThatDoesNotAllowThem_FailsL9()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Enqueued, 0, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L9", _untouched, "1 hand-backs on a job the fault could not reach"));
    }

    [TimedFact]
    public async Task CheckAsync_CancellationRowOnAJobNobodyCancelled_FailsL9()
    {
        var stage = GoodStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Cancelled, 2, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L9", _untouched, "1 cancellation log rows, but nothing cancelled it"));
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

        ShouldBeExactly(result, new LedgerViolation("L10", _faulted, "1 recovery requeues, expected exactly 2"));
    }

    [TimedFact]
    public async Task CheckAsync_UntouchedJobThatNeverRan_FailsL10()
    {
        // The job the fault could not reach ended Failed, as expected, but no handler attempt of it was recorded.
        var stage = GoodStage();
        stage.Jobs[0].CurrentState = State.Failed;
        stage.Logs.RemoveAll(x => x.JobId == _untouched && string.Equals(x.EventType, LedgerEventTypes.Completed, StringComparison.Ordinal));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Failed, 2, Guid.NewGuid()));
        stage.Statistics.RemoveAll(x => string.Equals(x.Key, LedgerStatKeys.Succeeded, StringComparison.Ordinal));
        await StageAsync(stage);
        var input = GoodInput() with
        {
            Jobs = [.. GoodInput().Jobs.Select(x => x.Id == _untouched ? x with { ExpectedState = State.Failed } : x)],
            Attempts = [.. GoodInput().Attempts.Where(x => x.JobId != _untouched)],
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(result, new LedgerViolation("L10", _untouched, "the fault could not reach it, yet it has 0 attempts and 1 Processing rows (expected 1 and at most 1)"));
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
        ShouldBeExactly(
            result,
            new LedgerViolation("L5", _untouched, "2 handler attempts but only 1 claims that could run the handler"),
            new LedgerViolation("L9", _untouched, "1 hand-backs on a job the fault could not reach"),
            new LedgerViolation("L10", _untouched, "the fault could not reach it, yet it has 2 attempts and 1 Processing rows (expected 1 and at most 1)"));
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

        ShouldBeExactly(result, new LedgerViolation("L13", null, $"{LedgerStatKeys.Requeued} = 2, but 1 recovery requeue rows"));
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

        ShouldBeExactly(result, new LedgerViolation("L5", _faulted, "3 handler attempts but only 2 claims that could run the handler"));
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

        ShouldBeExactly(result, new LedgerViolation("L10", _faulted, "2 handler attempts, expected exactly 1"));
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
        var first = Attempt(_faulted, DeadPid, 1, 30);
        var later = Attempt(_faulted, LivePid, 21, 24);
        var input = GoodInput() with
        {
            Attempts = [Attempt(_untouched, LivePid, 1, 2), first, later],
            Deaths = [],
            Rules = GoodInput().Rules with { ExplainedOverlapAllowed = true },
        };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(
            result,
            new LedgerViolation("L7", _faulted, $"attempt {later.AttemptId} (pid {LivePid}) started while attempt {first.AttemptId} (pid {DeadPid}) still ran; no recovery row explains it"));
    }

    [TimedFact]
    public async Task CheckAsync_RecoveryStatDisagreesWithTheRecoveryRows_FailsL13()
    {
        var stage = GoodStage();
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Requeued, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L13", null, $"{LedgerStatKeys.Requeued} = 2, but 1 recovery requeue rows"));
    }

    [TimedFact]
    public async Task CheckAsync_RecoveryReasonStatDisagreesWithTheRecoveryRows_FailsL13()
    {
        var stage = GoodStage();
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.RequeuedRecovery, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L13", null, $"{LedgerStatKeys.RequeuedRecovery} = 2, but 1 recovery requeue rows"));
    }

    [TimedFact]
    public async Task CheckAsync_MoreSuccessesCountedThanCompletedJobs_FailsL14()
    {
        var stage = GoodStage();
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Succeeded, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L14", null, $"{LedgerStatKeys.Succeeded} = 3, more than the 2 completed jobs"));
    }

    [TimedFact]
    public async Task CheckAsync_MoreFailuresCountedThanFailedJobs_FailsL14()
    {
        var stage = GoodStage();
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Failed, Value = 1 });
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), GoodInput());

        ShouldBeExactly(result, new LedgerViolation("L14", null, $"{LedgerStatKeys.Failed} = 1, more than the 0 failed jobs"));
    }

    [TimedFact]
    public async Task CheckAsync_ControlTrialWithARecovery_FailsL15()
    {
        await StageAsync(GoodStage());
        var input = GoodInput() with { Rules = new TrialRules(Control: true, RecoveryExpected: false, ExplainedOverlapAllowed: false) };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        // A control trial expects no recovery, so the requeue on the faulted job is one the fault could not reach (L9).
        ShouldBeExactly(
            result,
            new LedgerViolation("L9", _faulted, "1 recovery requeues on a job the fault could not reach"),
            new LedgerViolation("L15", null, "a control trial must expose no job to a fault"),
            new LedgerViolation("L15", null, "1 Requeued, Failed or Deleted log rows in the control trial"));
    }

    [TimedFact]
    public async Task CheckAsync_ControlTrialExposingAJob_FailsL15()
    {
        await StageAsync(ControlStage());
        var input = ControlInput() with { Jobs = [new ExpectedJob(_untouched, State.Completed, JobExposure.Faulted)] };

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), input);

        ShouldBeExactly(result, new LedgerViolation("L15", null, "a control trial must expose no job to a fault"));
    }

    [TimedFact]
    public async Task CheckAsync_ControlTrialWithARequeueRow_FailsL15()
    {
        // A worker's requeue row (a retry's, not recovery's): nothing else objects to it, the control trial does.
        var stage = ControlStage();
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Requeued, 2, Guid.NewGuid()));
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), ControlInput());

        ShouldBeExactly(result, new LedgerViolation("L15", null, "1 Requeued, Failed or Deleted log rows in the control trial"));
    }

    [TimedFact]
    public async Task CheckAsync_ControlTrialCountingTooFew_FailsL15()
    {
        var stage = ControlStage();
        stage.Counters.Clear();
        await StageAsync(stage);

        var result = await LedgerCheck.CheckAsync(_fixture.CreateContext(), ControlInput());

        ShouldBeExactly(result, new LedgerViolation("L15", null, $"{LedgerStatKeys.Succeeded} = 0, expected 1 in the control trial"));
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

    // The whole list, in any order: a test that names one violation fails when the checker reports another beside it.
    private static void ShouldBeExactly(LedgerResult result, params LedgerViolation[] expected) =>
        result.Violations.ShouldBe(expected, ignoreOrder: true);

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

    // A perfect control trial: one job, claimed once, run once, counted once.
    private Stage ControlStage()
    {
        var stage = new Stage();
        stage.Jobs.Add(Job(_untouched, State.Completed));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Processing, 1, Guid.NewGuid()));
        stage.Logs.Add(Log(_untouched, LedgerEventTypes.Completed, 2, Guid.NewGuid()));
        stage.Counters.Add(new Counter { Key = LedgerStatKeys.Succeeded, Value = 1 });

        return stage;
    }

    private LedgerInput ControlInput() =>
        new(
            [new ExpectedJob(_untouched, State.Completed, JobExposure.Untouched)],
            [Attempt(_untouched, LivePid, 1, 2)],
            [],
            new TrialRules(Control: true, RecoveryExpected: false, ExplainedOverlapAllowed: false));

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
