using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.RunAgain;

namespace Warp.Tests.Features.RunAgain;

[Trait("Category", "NoDb")]
public class RunAgainPipelineBehaviorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    [TimedFact]
    public async Task HandleAsync_HandlerAsksToRunAgain_ReschedulesTheRowAndCountsTheRun()
    {
        var ctx = NewContext();
        var behavior = Build<PollJob>(ctx);

        await behavior.HandleAsync(new PollJob(), RunAgainIn<PollJob>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Scheduled);
        ctx.Outcome.ScheduleTime.ShouldBe(Now.UtcDateTime.AddMinutes(2));
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.RunAgain);
        ctx.Outcome.ClearHandlerType.ShouldBeTrue();
        ctx.RunAgainCount().ShouldBe(1);
        ctx.Metadata.ShouldNotContainKey("RetriedTimes");
    }

    [TimedFact]
    public async Task HandleAsync_RunAgainInCalledTwice_LastDelayWins()
    {
        var ctx = NewContext();
        var behavior = Build<PollJob>(ctx);

        await behavior.HandleAsync(
            new PollJob(),
            (_, _) =>
            {
                ctx.RunAgainIn(TimeSpan.FromMinutes(5));
                ctx.RunAgainIn(TimeSpan.FromSeconds(30));

                return Task.FromResult(Unit.Value);
            },
            CancellationToken.None);

        ctx.Outcome!.ScheduleTime.ShouldBe(Now.UtcDateTime.AddSeconds(30));
        ctx.RunAgainCount().ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_HandlerThrowsAfterRunAgainIn_TheThrowWinsAndNothingIsRescheduled()
    {
        var ctx = NewContext();
        var behavior = Build<PollJob>(ctx);

        await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(
                new PollJob(),
                (_, _) =>
                {
                    ctx.RunAgainIn(TimeSpan.FromMinutes(2));

                    throw new InvalidOperationException("boom");
                },
                CancellationToken.None));

        ctx.Outcome.ShouldBeNull();
        ctx.RunAgainCount().ShouldBe(0);
        ctx.RunAgainArmed.ShouldBeFalse();
    }

    [TimedFact]
    public async Task HandleAsync_LimitReached_EndsFailedWithItsOwnReason()
    {
        var ctx = NewContext(handlerType: typeof(LimitOneHandler));
        ctx.Metadata["RunAgainCount"] = 1L;
        var behavior = Build<PollJob>(ctx);

        await behavior.HandleAsync(new PollJob(), RunAgainIn<PollJob>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None);

        ctx.Outcome.ShouldNotBeNull();
        ctx.Outcome.State.ShouldBe(State.Failed);
        ctx.Outcome.Reason.ShouldBe(OutcomeReason.RunAgainLimitReached);
        ctx.Outcome.ScheduleTime.ShouldBeNull();
        ctx.RunAgainCount().ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_BelowTheHandlersLimit_RunsAgainAndStampsTheLimit()
    {
        var ctx = NewContext(handlerType: typeof(LimitOneHandler));
        var behavior = Build<LimitThreeJob>(ctx);

        await behavior.HandleAsync(new LimitThreeJob(), RunAgainIn<LimitThreeJob>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None);

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RunAgain);
        ctx.GetMetadata<IRunAgainMetadata>().RunAgainMaxRuns.ShouldBe(1);
    }

    [TimedFact]
    public async Task HandleAsync_LimitOnTheContractOnly_BeatsTheDefault()
    {
        var ctx = NewContext();
        ctx.Metadata["RunAgainCount"] = 3L;
        var behavior = Build<LimitThreeJob>(ctx, defaultMaxRuns: 50);

        await behavior.HandleAsync(new LimitThreeJob(), RunAgainIn<LimitThreeJob>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None);

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RunAgainLimitReached);
    }

    [TimedFact]
    public async Task HandleAsync_NoLimitDeclared_UsesTheDefaultWithoutStampingIt()
    {
        var ctx = NewContext();
        ctx.Metadata["RunAgainCount"] = 2L;
        var behavior = Build<PollJob>(ctx, defaultMaxRuns: 2);

        await behavior.HandleAsync(new PollJob(), RunAgainIn<PollJob>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None);

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RunAgainLimitReached);
        ctx.Metadata.ShouldNotContainKey("RunAgainMaxRuns");
    }

    [TimedFact]
    public async Task HandleAsync_AnotherOutcomeAlreadySet_KeepsIt()
    {
        var ctx = NewContext();
        var behavior = Build<PollJob>(ctx);

        await behavior.HandleAsync(
            new PollJob(),
            (_, _) =>
            {
                ctx.RunAgainIn(TimeSpan.FromMinutes(2));
                ctx.Outcome = new JobOutcome { State = State.Deleted, Reason = OutcomeReason.Timeout };

                return Task.FromResult(Unit.Value);
            },
            CancellationToken.None);

        ctx.Outcome!.State.ShouldBe(State.Deleted);
        ctx.RunAgainCount().ShouldBe(0);
    }

    [TimedFact]
    public async Task HandleAsync_RoutedMessage_KeepsHandlerType()
    {
        var ctx = NewContext();
        var behavior = Build<PollMessage>(ctx);

        await behavior.HandleAsync(new PollMessage(), RunAgainIn<PollMessage>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None);

        ctx.Outcome!.Reason.ShouldBe(OutcomeReason.RunAgain);
        ctx.Outcome.ClearHandlerType.ShouldBeFalse();
    }

    [TimedFact]
    public async Task HandleAsync_NoRequest_LeavesTheAttemptAlone()
    {
        var ctx = NewContext();
        var behavior = Build<PollJob>(ctx);

        await behavior.HandleAsync(new PollJob(), (_, _) => Task.FromResult(Unit.Value), CancellationToken.None);

        ctx.Outcome.ShouldBeNull();
        ctx.RunAgainArmed.ShouldBeFalse();
    }

    [TimedFact]
    public async Task HandleAsync_InMemorySend_RunAgainInThrows()
    {
        // No job row (JobId empty): nothing could be rescheduled, so the call must not pass silently.
        var ctx = new JobContext();
        var behavior = Build<PollJob>(ctx);

        await Should.ThrowAsync<InvalidOperationException>(
            behavior.HandleAsync(new PollJob(), RunAgainIn<PollJob>(ctx, TimeSpan.FromMinutes(2)), CancellationToken.None));
    }

    [TimedTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RunAgainIn_ZeroOrNegativeDelay_Throws(int seconds)
    {
        var ctx = NewContext();
        ctx.RunAgainArmed = true;

        Should.Throw<ArgumentOutOfRangeException>(() => ctx.RunAgainIn(TimeSpan.FromSeconds(seconds)));
    }

    [TimedFact]
    public void RunAgainIn_AddonNotRegistered_Throws()
    {
        var ctx = NewContext();

        var error = Should.Throw<InvalidOperationException>(() => ctx.RunAgainIn(TimeSpan.FromMinutes(1)));

        error.Message.ShouldContain("AddRunAgain");
    }

    [TimedFact]
    public void RunAgainIn_ContextOfAnotherImplementation_Throws()
    {
        var ctx = new Mock<IJobContext>().Object;

        Should.Throw<InvalidOperationException>(() => ctx.RunAgainIn(TimeSpan.FromMinutes(1)));
    }

    [TimedFact]
    public void RunAgainCount_ReadBackFromTheStoredRow_IsTheCountWritten()
    {
        // Rule 8.16: metadata goes through JSON and back as the worker writes and reads it.
        var ctx = NewContext();
        ctx.GetMetadata<IRunAgainMetadata>().RunAgainCount = 4;
        var stored = JsonSerializer.Serialize(ctx.Metadata);

        var read = new JobContext { Metadata = MetadataSerializer.Deserialize(stored) };

        read.RunAgainCount().ShouldBe(4);
        new JobContext().RunAgainCount().ShouldBe(0);
    }

    private static JobContext NewContext(Type? handlerType = null) =>
        new()
        {
            JobId = Guid.NewGuid(),
            HandlerType = handlerType,
        };

    private static RequestHandlerDelegate<TRequest, Unit> RunAgainIn<TRequest>(JobContext ctx, TimeSpan delay)
        where TRequest : IRequest<Unit> =>
        (_, _) =>
        {
            ctx.RunAgainIn(delay);

            return Task.FromResult(Unit.Value);
        };

    private static RunAgainPipelineBehavior<TRequest, Unit> Build<TRequest>(JobContext ctx, int defaultMaxRuns = 20)
        where TRequest : IRequest<Unit> =>
        new(ctx, new RunAgainSettings(defaultMaxRuns), new FakeTimeProvider(Now), NullLogger.Instance);

    public sealed class PollJob : IJob;

    public sealed class PollMessage : IMessage;

    [RunAgainLimit(3)]
    public sealed class LimitThreeJob : IJob;

    [RunAgainLimit(1)]
    public sealed class LimitOneHandler;
}
