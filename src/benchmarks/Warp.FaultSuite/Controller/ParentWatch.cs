using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// Looks, while a trial runs, for a parent (message or batch) already terminal while one of its own children is not,
/// and for a continuation released while its parent was not terminal yet: the end state can no longer show either
/// once the child, or the parent, has finished. A continuation is not one of the parent's children (it waits for the
/// parent by design; a batch carries continuation options, a job does not). Each check is one statement, so one
/// snapshot; a pair is recorded once, at the first look that saw it. Looks are sampled, so a release the parent ended
/// right after can be missed; one that ran ahead of a parent still running is seen while the parent runs.
/// </summary>
public sealed class ParentWatch : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    private readonly Trial _trial;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<(Guid Parent, Guid Child), string> _seen = [];
    private readonly Task _loop;
    private int _looks;

    private ParentWatch(Trial trial)
    {
        _trial = trial;
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Starts looking; <see cref="StopAsync"/> ends it and returns what it saw.</summary>
    public static ParentWatch Start(Trial trial) => new(trial);

    /// <summary>
    /// Stops looking and returns one L11 violation per terminal parent seen with a live child, and per continuation
    /// seen released under a parent that had not ended.
    /// </summary>
    public async Task<IReadOnlyList<LedgerViolation>> StopAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _trial.Measure("parent looks", _looks);

        return [.. _seen.Select(x => new LedgerViolation("L11", x.Key.Parent, x.Value))];
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                await LookAsync();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private async Task LookAsync()
    {
        var now = DateTime.UtcNow;
        var pairs = await _trial.QueryAsync(context => context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.ParentJobId != null)
            .Where(x => x.ContinuationOptions == null)
            .Where(x => x.CurrentState != State.Completed)
            .Where(x => x.CurrentState != State.Failed)
            .Where(x => x.CurrentState != State.Deleted)
            .Join(
                context.Set<Job>()
                    .Where(x => x.Kind != JobKind.Job)
                    .Where(x => x.CurrentState == State.Completed || x.CurrentState == State.Failed || x.CurrentState == State.Deleted),
                x => x.ParentJobId,
                x => (Guid?)x.Id,
                (child, parent) =>
                    new
                    {
                        Parent = parent.Id,
                        ParentState = parent.CurrentState,
                        Child = child.Id,
                        ChildState = child.CurrentState,
                    })
            .ToListAsync());
        var early = await _trial.QueryAsync(context => context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.ParentJobId != null)
            .Where(x => x.Kind == JobKind.Batch)
            .Where(x => x.ContinuationOptions != null)
            .Where(x => x.CurrentState != State.Awaiting)
            .Join(
                context.Set<Job>()
                    .Where(x => x.CurrentState != State.Completed)
                    .Where(x => x.CurrentState != State.Failed)
                    .Where(x => x.CurrentState != State.Deleted),
                x => x.ParentJobId,
                x => (Guid?)x.Id,
                (continuation, parent) =>
                    new
                    {
                        Parent = parent.Id,
                        ParentState = parent.CurrentState,
                        Continuation = continuation.Id,
                        ContinuationState = continuation.CurrentState,
                    })
            .ToListAsync());
        _looks++;
        foreach (var pair in pairs)
        {
            _seen.TryAdd((pair.Parent, pair.Child), $"parent {pair.ParentState} at {now:HH:mm:ss.fff} while its child {pair.Child} was {pair.ChildState}");
        }

        foreach (var pair in early)
        {
            _seen.TryAdd((pair.Parent, pair.Continuation), $"continuation {pair.Continuation} released ({pair.ContinuationState}) at {now:HH:mm:ss.fff} while its parent was {pair.ParentState}");
        }
    }
}
