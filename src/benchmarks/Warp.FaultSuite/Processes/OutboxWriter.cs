using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Warp.Core;
using Warp.FaultSuite.Effects;
using Warp.FaultSuite.Jobs;

namespace Warp.FaultSuite.Processes;

/// <summary>What the outbox writer does: <paramref name="Transactions"/> transactions, every other one rolled back, then <paramref name="Holds"/> held open at the gate.</summary>
public sealed record OutboxPlan(int Transactions, int Holds);

/// <summary>
/// The application side of the outbox scenario, run in a worker process: each transaction saves a
/// <see cref="FaultOrder"/> and stages a job on the same context in one save, then commits or rolls back, recording
/// both steps in the <see cref="OutboxJournal"/>. A held transaction waits at the gate between its save and its commit,
/// which is where the controller kills the process.
/// </summary>
public sealed class OutboxWriter(IServiceScopeFactory scopes, OutboxJournal journal, Gate gate, OutboxPlan plan) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await journal.EnsureCreatedAsync();
        var intents = Enumerable.Range(0, plan.Transactions)
            .Select(x => x % 2 == 0 ? OutboxIntent.Commit : OutboxIntent.Rollback)
            .Concat(Enumerable.Repeat(OutboxIntent.Hold, plan.Holds));
        foreach (var intent in intents)
        {
            await RunAsync(intent, stoppingToken);
        }
    }

    private async Task RunAsync(OutboxIntent intent, CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FaultContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        await using var transaction = await context.Database.BeginTransactionAsync(stoppingToken);
        var order = new FaultOrder { Id = Guid.NewGuid(), JobId = await publisher.Enqueue(new ShortJob()) };
        context.Add(order);
        await context.SaveChangesAsync(stoppingToken);
        await journal.StagedAsync(order.Id, order.JobId, intent);
        if (intent == OutboxIntent.Hold)
        {
            await gate.WaitAsync(stoppingToken);
        }

        if (intent == OutboxIntent.Rollback)
        {
            await transaction.RollbackAsync(stoppingToken);
            await journal.EndedAsync(order.Id, OutboxJournal.RolledBack);

            return;
        }

        await transaction.CommitAsync(stoppingToken);
        await journal.EndedAsync(order.Id, OutboxJournal.Committed);
    }
}
