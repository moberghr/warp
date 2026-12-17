---
sidebar_position: 1
---

# Outbox Pattern

Warp implements the **transactional outbox pattern** — jobs are created inside the same database transaction as your business data. This guarantees that if your `SaveChangesAsync()` succeeds, the jobs are committed too. If it fails, everything rolls back. No orphaned jobs, no lost work.

This is a core design principle of Warp, not an opt-in feature. Every call to `publisher.Enqueue()`, `publisher.Publish()`, or `batchPublisher.StartNew()` writes to the same DbContext your application code uses.

## How It Works

```csharp
public class OrderController : ControllerBase
{
    private readonly IPublisher _publisher;
    private readonly AppDbContext _context;

    public async Task<IActionResult> PlaceOrder(CreateOrderRequest request)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerId = request.CustomerId,
            Total = request.Total,
        };
        _context.Orders.Add(order);

        // These jobs are written to the same DbContext — not yet committed
        await _publisher.Enqueue(new SendConfirmationEmail { OrderId = order.Id });
        await _publisher.Enqueue(new ReserveInventory { OrderId = order.Id });
        await _publisher.Publish(new OrderPlaced { OrderId = order.Id });

        // Single SaveChangesAsync commits the order AND all jobs atomically
        await _context.SaveChangesAsync();

        return Ok(order.Id);
    }
}
```

If `SaveChangesAsync()` throws (constraint violation, connection failure, etc.), both the order and the jobs are rolled back. There is no window where a job exists without its corresponding business data.

:::warning[Database-generated ids]
The example assigns `order.Id` in application code (`Guid.NewGuid()`) so its value is known before the job is published. If your entity uses a **database-generated** id (identity column, `serial`), `order.Id` is still `0` when `Enqueue` serializes the message — the job payload will silently capture the wrong value. See [Referencing New Entities in Jobs](./db-generated-ids.md) for the three patterns that avoid this.
:::

## Why This Matters

Without the outbox pattern, distributed systems face two classic failure modes:

1. **Business data saved, job lost** — The order is committed but the background job fails to enqueue (message broker down, network error). The customer never gets a confirmation email.

2. **Job enqueued, business data lost** — The job is dispatched but the database transaction rolls back. The worker processes a job for an order that doesn't exist.

Warp eliminates both by using a single database transaction. There is no separate message broker — the database **is** the queue.

## DbContext Must Be Scoped

For the outbox pattern to work, the publisher and your application code must share the same `DbContext` instance. This is why Warp requires your DbContext to be registered as **Scoped** (the EF Core default):

```csharp
// Correct — Scoped (default)
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));

// Wrong — Transient creates a new instance per resolution
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString), ServiceLifetime.Transient);
```

When the publisher calls `Enqueue()`, it writes a `Job` entity to the same `DbContext` your controller/service is using. A single `SaveChangesAsync()` commits everything.

The publisher follows the scope: if your `AddDbContext` picks the database per scope (a database per tenant), jobs are staged in that scope's database. Warp's own work does not: its dashboard query and command services, admin managers, background writers and server run on Warp's own context, which uses one database per host: the one its provider (`UsePostgreSql()`, `UseSqlServer()` or `UseSqlite()`) resolves once from your context's options. A database per tenant is therefore not supported for Warp's own services. Publishing needs no Warp provider; Warp's own services do.

## Contexts From `IDbContextFactory`

Sometimes the business write runs on a context that is not the scoped one. The usual case is Blazor Server: the DI scope lives as long as the circuit, so code there creates a short-lived context per operation with `IDbContextFactory<TContext>`. The scoped `IPublisher` stages onto the scoped context, so using it next to a factory-made context gives you two commits, and the second can fail after the first has landed.

Inject `IPublisherFactory<TContext>` and bind a publisher to the context you are writing with:

```csharp
public class CompleteOrderHandler(
    IDbContextFactory<AppDbContext> dbFactory,
    IPublisherFactory<AppDbContext> publishers) : IRequestHandler<CompleteOrder, Unit>
{
    public async Task<Unit> HandleAsync(CompleteOrder request, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var order = await db.Orders.FindAsync([request.OrderId], ct);
        order!.Status = OrderStatus.Completed;

        var publisher = publishers.Create(db);
        await publisher.Enqueue(new SendReceipt { OrderId = order.Id });

        await publisher.SaveChangesAsync(ct); // one commit: the order and the job

        return Unit.Value;
    }
}
```

`CreateBatch(db)` does the same for `IBatchPublisher`. The bound publisher runs the same `IPublishPipelineBehavior<T>` chain as the scoped one. You own the context: the publisher never disposes it.

Commit through either the publisher's `SaveChangesAsync` or `db.SaveChangesAsync()`. Both commit the job and wake a worker for it, as long as the context comes from `AddDbContext`/`AddDbContextFactory` registered alongside `AddWarp`. Inside an explicit transaction (`db.Database.BeginTransactionAsync`) the wake-up waits for the commit and is dropped on rollback.

`IPublisherFactory<TContext>` is registered by `AddWarp`, so it resolves in any process that publishes.

## Multiple Jobs in One Transaction

You can create any number of jobs within a single scope. They all share the same transaction:

```csharp
// All of these are batched into one SaveChangesAsync
await publisher.Enqueue(new SendEmail { To = "user@example.com" });
await publisher.Enqueue(new UpdateAnalytics { Event = "order_placed" });
await publisher.Schedule(new SendFollowUp { OrderId = id }, DateTime.UtcNow.AddDays(3));
await publisher.Publish(new OrderNotification { OrderId = id }); // Message → multiple handlers

await context.SaveChangesAsync(); // Commits all jobs + your business data
```

## With EF Core Transactions

If you use explicit transactions, jobs participate automatically:

```csharp
await using var transaction = await context.Database.BeginTransactionAsync();

context.Orders.Add(order);
await publisher.Enqueue(new ProcessOrder { OrderId = order.Id });

await context.SaveChangesAsync();
await transaction.CommitAsync(); // Jobs become visible to workers here
```

Jobs are only visible to workers after the transaction commits. This prevents workers from picking up jobs for data that hasn't been committed yet.

## Staging Many Jobs in One Save

A staged job is two tracked EF Core entities (the job row and its "Created" log row), held by the context until `SaveChangesAsync` returns. Staging is cheap per job, but the save is not: while it runs, EF Core keeps a record for every column of every row it has already sent, until the whole save completes. Measured with a small payload on PostgreSQL (`src/benchmarks/Warp.MemoryFootprint`, `--staged`):

| 50,000 jobs | Live heap per job | Total |
|---|---|---|
| Staged, before the save | 1.7 KB | ~83 MB |
| Peak during one `SaveChangesAsync` | 8.2 KB | ~410 MB |
| Peak, saved every 5,000 jobs in one transaction | 2.6 KB | ~130 MB |
| Peak, the same plus `ChangeTracker.Clear()` after each save | 1.1 KB | ~56 MB |

So tens of thousands of jobs in one save cost hundreds of megabytes at its peak. To bound it, save in chunks **inside one explicit transaction**: there is still a single commit, nothing is visible to workers until it, a rollback discards every chunk, and the peak scales with the chunk size instead of the total.

```csharp
await using var transaction = await context.Database.BeginTransactionAsync(ct);

for (var i = 0; i < orders.Count; i++)
{
    await publisher.Enqueue(new ProcessOrder { OrderId = orders[i].Id });
    if ((i + 1) % 5_000 == 0)
    {
        await context.SaveChangesAsync(ct);
        context.ChangeTracker.Clear();
    }
}

await context.SaveChangesAsync(ct);
await transaction.CommitAsync(ct); // One commit; workers are woken here
```

Rows a chunk saved stay tracked (as `Unchanged`) until the context is disposed or `ChangeTracker.Clear()` is called, and every later `SaveChangesAsync` scans them again. `Clear()` detaches **every** tracked entity on the context, your own included: a change you made to one of your entities and did not save yet is dropped, and later changes to an entity you loaded earlier are no longer tracked. Save your own changes before the first `Clear()`, or call it only on a context that holds nothing else.

## No Separate Message Broker

Warp uses the same database for business data and job storage. This means:

- **No infrastructure dependency** — no Redis, RabbitMQ, or Kafka needed
- **Atomic guarantees** — impossible for jobs and data to get out of sync
- **Simpler deployment** — one database connection string, one backup strategy
- **ACID transactions** — full database transaction semantics

The trade-off is throughput at extreme scale. For most applications, the database handles the queue load easily. Warp is optimized for this with row-level locking and efficient polling.
