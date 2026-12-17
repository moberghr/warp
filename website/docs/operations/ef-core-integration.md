---
sidebar_position: 2
---

# EF Core Integration

Warp lives inside your `DbContext` — there's no separate broker, no second connection pool, and no out-of-process orchestration. That means Warp depends on a few specific things from your EF Core setup. This page documents the contract and the failure modes when that contract isn't met.

## Which call does what

The registration surface splits responsibilities across four calls. Knowing which one contributes the **EF model**, which adds the **worker**, and which wires the **runtime store** is the key to reasoning about migrations and multi-host deployments:

| Call | Contributes |
|---|---|
| `AddWarp<TContext>(opt => …)` | The mediator, publish-side services (`IPublisher`, query services), **and the EF Core model** (wires `WarpModelCustomizer` onto `DbContextOptions<TContext>`). Use it for dashboard-only / publisher-only processes. Publishing needs nothing more; the dashboard, query and command services need the provider (`opt.UsePostgreSql()` / `UseSqlServer()` / `UseSqlite()`). |
| `AddWarpServer<TContext>(opt => …)` | Everything `AddWarp` does **plus the job worker hosts and server tasks**. Calls `AddWarp` internally. (`opt.DisableWorker()` → service-only server.) |
| `opt.UsePostgreSql()` / `opt.UseSqlServer()` | The **runtime job store and lock provider** for that database — the notification transport, row-lock SQL, `IWarpSqlQueries<TContext>`. It does **not** contribute the EF model; the model comes from `AddWarp`'s customizer regardless of provider. |
| `AddWarpHttp()` / `MapWarpHttp()` | HTTP endpoint generation and mapping (the `[WarpHttpGet/Post/…]` surface). Independent of the model. |

> **2.0 rename:** `AddWarpWorker` / `WarpWorkerConfiguration` / `WarpWorkerBuilder` were renamed to `AddWarpServer` / `WarpServerConfiguration` / `WarpServerBuilder`. The worker is now a component of the server.

The subtlety that bites people: **the model is contributed by `AddWarp`, not by the provider.** A host that calls `UsePostgreSql()` but runs `MigrateAsync` without `AddWarp` (a bare migrator, an Aspire migration host) configures the runtime store but **not** the model — so EF sees a model without the Warp tables and the migration diverges. The next section is how to avoid that.

## DbContext registration — `AddDbContext`, not `AddDbContextFactory` alone

`AddWarp<TContext>` requires `TContext` to be registered as **Scoped**:

```csharp
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connStr));
builder.Services.AddWarp<AppDbContext>(opt => opt.UsePostgreSql());
```

`AddDbContext<T>` registers both `DbContextOptions<T>` (Singleton) and `TContext` itself (Scoped). Warp's scoped services (`IPublisher`, `IMediator`, `IJobCommandService`, etc.) constructor-inject `TContext`, so a Scoped registration is mandatory.

### `AddDbContextFactory<T>` does **not** count

`AddDbContextFactory<T>` registers `IDbContextFactory<T>` but **not** `T` itself. Calling `AddWarp<T>` with only the factory registered throws at startup:

```
System.InvalidOperationException: AddWarp<AppDbContext>() requires AppDbContext to be
registered via services.AddDbContext<AppDbContext>(...). If you're using
AddDbContextFactory<AppDbContext>(...) (e.g. for Blazor / design-time tooling), also call
AddDbContext<AppDbContext>(...) so Warp's scoped services can resolve the context.
```

If your app needs the factory pattern (Blazor Server is the usual case — the factory provides a fresh context per render scope to avoid concurrent enumerator issues), call **both**:

```csharp
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(connStr));
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connStr));
builder.Services.AddWarp<AppDbContext>(opt => opt.UsePostgreSql());
```

### Design-time tooling (`dotnet ef migrations`)

EF Core's design-time tooling bypasses your runtime DI container. It looks for an `IDesignTimeDbContextFactory<T>` or — failing that — boots your `Program.Main` with a minimal host and asks DI for a `TContext`.

Warp's model customizer is registered on `DbContextOptions<TContext>` by `AddWarp`'s service wiring. If design-time tooling can't reach that wiring, it instantiates your `DbContext` without the model customizer and generates an **empty migration** — silently, no warning.

**Symptoms:** `dotnet ef migrations add UpgradeWarp` produces a file with empty `Up`/`Down` methods even though your `AddWarp<T>` call references new entities (new addon opt-ins, etc.).

**Root cause:** Either an `IDesignTimeDbContextFactory<T>` that constructs the `DbContext` directly without going through `Host.CreateApplicationBuilder` + `AddDbContext` + `AddWarp`, or a migrations project that uses `AddDbContextFactory` instead of `AddDbContext`.

**Fix:** Make the migrations host a real `Host.CreateApplicationBuilder` that calls `AddDbContext` **and** `AddWarp<T>` — including any addon opt-ins (`opt.AddConcurrency()`, etc.) that contribute entities. Concretely:

```csharp
// Migrations/Program.cs
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connStr));

builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
});

builder.Build().Run();
```

Then `dotnet ef migrations add UpgradeWarp` from this project picks up the model customizer and generates a non-empty migration.

### Explicit model registration with `ApplyWarpModel` (recommended for migrator / multi-host)

The implicit `IModelCustomizer` wiring works, but it lives on `DbContextOptions` — so any host that builds its context options *differently* (a bare migrator, design-time tooling that constructs the context directly) sees a different model than your runtime. The robust alternative is to declare Warp's model in the context's **own** `OnModelCreating`:

```csharp
public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // your own entities …

        modelBuilder.ApplyWarpModel(schema: "warp"); // pass null for the DB default schema
    }
}
```

Because the model is now part of the context definition, **every** host — your API, your Workers, a standalone migrator, `dotnet ef` — sees an identical model with no `DbContextOptions` divergence. You still call `AddWarp`/`AddWarpServer` at runtime for the services; `ApplyWarpModel` is **idempotent**, so the implicit customizer detects the model is already present and does nothing. There's no double registration and no conflict.

This is the recommended pattern when you have a dedicated migrations project or an Aspire-style migration host: the migrator only needs `AddDbContext<AppDbContext>` (so `dotnet ef` / `MigrateAsync` can build the model) — the Warp tables come along automatically because they're declared in `OnModelCreating`.

> `ApplyWarpModel` covers all in-tree entities (job store + addon entities) and the UTC converters. External addon entities contributed via `WarpConfiguration.EntityConfigurators` still flow through the DI customizer path, so a host using those must register `AddWarp` for the migration to include them.

### The "model not applied" guard

If you publish against a context that never received the Warp model — e.g. a test or migrator context that registered `UsePostgreSql()` but neither `AddWarp` nor `ApplyWarpModel` — Warp now fails with an explicit message instead of EF Core's cryptic `Cannot create a DbSet for 'Job'`:

```
System.InvalidOperationException: Warp's EF Core model is not present on 'AppDbContext'.
Warp stages jobs on your own DbContext (the transactional outbox), so the context must
include Warp's entities. Fix it one of two ways: (1) call AddWarp<AppDbContext>(...) before
the context's options are built …, or (2) call modelBuilder.ApplyWarpModel(schema) inside
AppDbContext.OnModelCreating …
```

For unit-testing a handler that publishes **without** any Warp store at all, use the in-memory test publisher instead of a real context — see [Testing handlers that publish](#testing-handlers-that-publish).

### Compiled models (`dotnet ef dbcontext optimize`)

Your context can use an EF Core compiled model. Warp's entities are part of your context's model, so they are compiled into it with your own entities:

```bash
dotnet ef dbcontext optimize --context AppDbContext --output-dir CompiledModels --namespace MyApp.CompiledModels
```

- **Generate it with `AddWarp` registered.** `dotnet ef` builds your context from your application's host, so the `AddWarp` / `AddWarpServer` call in `Program.cs` runs and Warp's model, schema and `EntityConfigurators` go into the generated code. A design-time factory (`IDesignTimeDbContextFactory`) that does not call `AddWarp` still gets Warp's in-tree entities if your `OnModelCreating` calls `ApplyWarpModel`, but not the `EntityConfigurators` entities.
- **Use it** the way EF Core says: EF 10 and 11 pick it up by themselves through the generated `[assembly: DbContextModel]` attribute, or you pass it with `options.UseModel(AppDbContextModel.Instance)`.
- **Use a namespace of your own**, not one under `Warp.`: the generated code names Warp's `Worker` entity, which a `Warp.*` namespace would resolve to the `Warp.Worker` namespace.
- The generated converters call `Warp.Core.Data.Converters.WarpStorageConversions`, a public class that exists for this code only. Do not call it yourself.

**A compiled model is frozen when it is generated.** At runtime EF uses it as it is: Warp's model customizer does not run, so `WarpConfiguration.Schema`, `EntityConfigurators` and your naming convention have no effect on it. **Regenerate it after every Warp upgrade** and after changing the schema, an entity configurator or the naming convention, the same moments you would add a migration.

Warp checks the compiled model at startup and refuses to start when:

- it lacks an entity or a column that Warp's own model has (Warp's internal context is always built at runtime from the running Warp version and configuration): a model generated before a Warp upgrade that added one, or before an entity configurator was added. The error names what is missing;
- a Warp column carries a converter that is not Warp's own. Warp recognises the generated copies of its converters, so a correctly generated model passes, and a foreign converter is still rejected as with a runtime-built model ([above](#naming-conventions-are-honoured-type-changing-conventions-are-not)).

A changed schema is not detected: the stale model keeps the old schema, and its queries fail on tables that a migration has moved. A compiled model is also one model per context type, so two hosts in one process that configure the same context with different schemas cannot share it.

## Addon entities are always in the schema

Every addon's EF entities (`ConcurrencyLimit`, `CircuitBreakerState`, `RateLimitBucket`, `RateLimitOverride`, `SagaState`, `SagaJobLink`) and the bridge tables (the inbox `ReceivedMessage` and the sent list `SentMessage`, written by bridges such as `Warp.Bridge.Aws`) are registered unconditionally by `WarpModelCustomizer`, regardless of whether the host called `opt.AddConcurrency()` / `AddCircuitBreaker()` / `AddRateLimit()` / `AddSagas()`. This means:

- A single migration covers every Warp deployment shape — no need to mirror opt-ins between your API host, Workers host, and the migrations host.
- An empty schema on day one is identical to the schema after you opt into the rate-limit addon a year later.
- The builder methods (`opt.AddRateLimit()` etc.) still gate the **runtime behavior**: pipeline behaviors, admin services, and dashboard endpoints. Without opting in, the tables exist but the `[Mutex]` / `[RateLimit]` / `[CircuitBreaker]` attributes on your handlers are no-ops.

The tradeoff: 8 unused tables in deployments that don't use these addons or a bridge. They're cheap (empty B-trees, no inserts, no indexes touched) and the operational simplification — one schema, no opt-in mirroring — is worth it. If you actively need to avoid the tables (multi-tenant DB with very strict schema discipline), file an issue.

## `IModelCustomizer` and naming conventions

`AddWarp` wires a custom `IModelCustomizer` on `DbContextOptions<TContext>`. That customizer:

1. Adds Warp's core entities (`Job`, `JobLog`, `Server`, `Worker`, `ServerTask`, `ServerLog`, `RecurringJob`, `RecurringJobLog`, `BackgroundServiceDefinition`, `BackgroundServiceInstance`, `BackgroundServiceLease`, `BackgroundServiceLog`).
2. Adds every addon entity unconditionally (`ConcurrencyLimit`, `CircuitBreakerState`, `RateLimitBucket`, `RateLimitOverride`, `SagaState`, `SagaJobLink`) and the bridge tables (`ReceivedMessage`, `SentMessage`) — see "Addon entities are always in the schema" above.
3. Replays any callbacks contributed via `WarpConfiguration.EntityConfigurators` (extension point for third-party / provider-package entities).
4. Sets the schema via `entity.Metadata.SetSchema(schema)` — **not** `.ToTable(...)` — so EF naming conventions (e.g., `UseSnakeCaseNamingConvention()`) can transform table and column names without you having to re-pin them.

If you compose your own `IModelCustomizer` chain, the Warp customizer must run **after** your entity registrations (it doesn't depend on yours, but composability is one-directional).

### Naming conventions are honoured; type-changing conventions are not

The distinction matters because Warp's server-internal work runs on its own context (see [Server-internal logging](#server-internal-logging--the-warp-server-context) below). That context mirrors the **resolved table, schema, and column names** from your model — which is why `UseSnakeCaseNamingConvention()` and friends need no re-pinning — but it does not replay your `ConfigureConventions`, and Warp's providers compare against literals of a fixed type in their atomic claim statements. So **no model-wide convention you declare reaches a Warp entity**: `ApplyWarpModel` strips every storage-affecting setting a convention injected into Warp's own properties — conversions *and* facets — and re-declares its own:

| What your convention sets | On your entities | On Warp's entities |
|---|---|---|
| Column/table **names** (`UseSnakeCaseNamingConvention()` etc.) | applies | **applies** — honoured by design |
| Conversions and their value comparers (`Properties<Enum>().HaveConversion<string>()`, `Properties<DateTime>().HaveConversion<TConv, TComparer>()`, `Properties<Guid>()`, `Properties<bool>()`, …) | applies | never applies — enums stay `integer`, timestamps native + Warp's UTC converter, everything else native, change tracking on default comparers |
| Facets (`HaveMaxLength(n)`, `HaveColumnType(...)`, `AreUnicode(...)`, `HavePrecision(...)`) | applies | never applies — a global length cap cannot truncate `Job.Message` |

That makes model-wide conventions safe to declare — they apply to your entities and stop at Warp's:

```csharp
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    // Your entities get string enums and capped strings. Warp's are untouched.
    configurationBuilder.Properties<Enum>().HaveConversion<string>();
    configurationBuilder.Properties<string>().HaveMaxLength(256);
}
```

The ownership pass is scoped to Warp's own entity CLR types by assembly, so it never reaches an entity of yours — including one that happens to live in a `Warp.*` namespace, and including entities a third-party addon contributes through `WarpConfiguration.EntityConfigurators` (those live in the addon's assembly; an addon should pin its own storage the same way).

Two edges remain, both deliberate:

- **A hand-written override placed *after* `ApplyWarpModel`** in your `OnModelCreating` still wins for *facets* — the escape hatch if you genuinely need, say, a longer cap or a different collation on one Warp column. It is for **non-type-changing** facets only: an override that changes the column's underlying *type* (`HasColumnType("jsonb")` on `Job.Message`, say) recreates exactly the divergence this section exists to prevent — your migration reshapes the physical column while Warp's internal server context keeps mapping the declared type, and the server tasks fail on their own tables. Overriding a Warp column's **conversion** from any position is rejected by the startup check below.
- **A runtime convention you add via `ConfigureConventions(c => c.Conventions.Add(...))`** runs at model *finalization*, after `OnModelCreating` entirely, where no build-time ordering can neutralize it. Warp validates the finalized model at host startup instead (and once per model in non-hosted publisher processes): a Warp column whose storage was retyped — through a converter, a provider type, or a foreign `DateTime` round-trip converter that would smuggle local-time semantics — fails fast with an error naming the property, instead of the worker silently never executing a job while server tasks fail every tick with `42883: operator does not exist: text = integer`.

:::info[How this behaved in earlier versions]

- **4.x and earlier:** conventions applied to Warp's columns unchecked. A global enum→string conversion physically created `Job.Kind`/`Job.CurrentState` as `text`, and Warp silently never executed a job ([#279](https://github.com/moberghr/warp/issues/279)); a global `HaveMaxLength` silently truncated `Job.Message`. A hand-set converter on a Warp property was preserved.
- **5.0.0:** enum, `DateTime` and `Guid` conversions were pinned; other conversions, comparers and all facets still leaked through, and nothing was validated.
- **5.1.0 (current):** the full ownership pass above — every conversion, comparer and facet convention stops at Warp's entities, and the startup check catches what model building cannot.

:::

## Testing handlers that publish

A handler that calls `IPublisher.Enqueue` / `Publish` / `Schedule` doesn't need a database to be unit-testable. Warp ships `InMemoryPublisher` (in `Warp.Core.Testing`) — a drop-in `IPublisher` that records every publish in memory and never touches a `DbContext`:

```csharp
using Warp.Core.Testing;

var publisher = new InMemoryPublisher();

// register it in place of the real publisher, or pass it to the handler directly
services.AddSingleton<IPublisher>(publisher);

// … exercise the handler …

var published = publisher.Published.ShouldHaveSingleItem();
published.Kind.ShouldBe(PublishedJobKind.Job);
published.Payload.ShouldBeOfType<SendEmailJob>();
publisher.SaveChangesCount.ShouldBe(1);
```

`Published` records each call's payload, kind (`Job` / `Message`), queue, schedule time, and parent id; `SaveChangesCount` tracks `SaveChangesAsync` calls. `InMemoryPublisher` also implements `IBatchPublisher`, so handlers that fan out batches (`StartNew` / `ContinueBatchWith`) are testable the same way — recorded calls land in `Batches`, each with its name, continuation options, metadata and queue. This is the supported way to test publish-side logic without standing up the Warp store — no `Job` DbSet, no migrations, no container.

> Other Warp services don't need a fake: `IMediator` dispatches in-memory (no DB), and `IJobContext` is a plain `JobContext` you can `new` up directly. The query/command services (`IJobQueryService`, `IJobCommandService`, etc.) *are* the data-access layer — test those against a real database.

## Server-internal logging — the Warp server context

Warp's server-internal work — the **job worker** (fetch/execute/complete), the `Heartbeat`, `Orchestrator`, `MessageRouter`, `ScheduledJobActivation`, `RecurringJobScheduler`, `StaleJobRecovery`, `CounterAggregator`, the cleanups, and the background-service host — polls the database continuously. If those queries ran on your `DbContext`, EF Core's command logging would flood your application's logs (under `Microsoft.EntityFrameworkCore.Database.Command`) with Warp's polling SQL, indistinguishable from your own queries.

To prevent that, `AddWarpServer` runs **all** of that work — worker fetch/execute included — on a dedicated **Warp server context**: a runtime-only mirror of the Warp model that maps to the exact same tables as your `DbContext` (names pulled from your context's model, so a naming convention like `UseSnakeCaseNamingConvention()` is honoured), but carries its **own quiet logger**: it demotes the command-executed event to `Debug`. So at a default `Information` log level, **Warp's server SQL no longer appears in your logs, and your own `DbContext`'s command logging is completely unaffected.** No configuration required.

The only DB work left on your `DbContext` is the **outbox** (the publisher staging job rows inside your transaction) and your **handler's own code** (plus any addon pipeline state it commits) — i.e. exactly the queries you'd *want* logged.

The server context is internal infrastructure; you never register or reference it. It is the same internal context the dashboard's services use (one type, one model, registered by `AddWarp` in every process and pooled; the server's work and the dashboard's each lease their own instance). Nothing connects until it is used, and a provider (`opt.UsePostgreSql()` / `opt.UseSqlServer()`) supplies its connection from your context's options. The dashboard's SQL is demoted the same way; its lease keeps your context's command timeout, the server's keep the provider's default.

To see the server context's SQL (e.g. when debugging Warp itself), opt back in:

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.EnableServerCommandLogging = true; // server SQL logs at the normal level
});
```

## Coexisting with your own EF Core and mediator setup

Warp lives in your `DbContext` and ships its own mediator, so it has to share both with code that already exists. Five things to know when you adopt it in an application that has its own interceptors, its own `IModelCustomizer` or MediatR. The first four are about EF Core and the last one about MediatR.

**1. `AddDbContext` must come before `AddWarp`.** Warp attaches its model customizer and its interceptor by wrapping the `DbContextOptions<TContext>` registration that `AddDbContext` made. `AddWarp` looks for that registration when it runs. If there is no factory-built `DbContextOptions<TContext>` at that point (a context you registered by hand, or an options registration that comes later), the wrapping silently does nothing. There is no error: the Warp model customizer and interceptors are simply not attached, so the Warp tables are missing from your model and a plain `db.SaveChangesAsync()` no longer wakes workers for the jobs it commits (only the publishers' own `SaveChangesAsync` still does). `AddWarp` only fails fast when `TContext` itself is not registered as scoped. Call `AddDbContext` first, then `AddWarp`.

**2. Warp replaces a custom `IModelCustomizer`.** The wrapping calls `ReplaceService<IModelCustomizer, WarpModelCustomizer>()`, so a customizer you configured with `ReplaceService` or `UseModelCustomizer` stops running. Do not try to chain it. Move that logic into `OnModelCreating` and declare Warp's model there with [`ApplyWarpModel`](#explicit-model-registration-with-applywarpmodel-recommended-for-migrator--multi-host). `ApplyWarpModel` is idempotent, so the runtime customizer then finds the model already present and does nothing.

**3. Warp adds one interceptor, and it leaves yours alone.** It is a `SaveChangesInterceptor` that overrides only the **async** path (`SavingChangesAsync`) and touches only entities that implement `IConcurrencyToken` (Warp's own `RecurringJob` and `SagaState`; it stamps a new `Version`). Your own interceptors, sync and async, fire the same number of times with the same effects with and without Warp, and an entity of yours that does not implement `IConcurrencyToken` is never modified by it. `HostDbContextCoexistenceTests` covers this with a host interceptor that stamps an audit column.

**4. Warp's tables come through your normal migrations.** There is no separate Warp migration tool. `dotnet ef migrations add` on your context produces create-table operations for every table in the `warp` schema (including the custom-metrics tables `metric_point` and `metric_instrument`), under whatever naming convention you use. Every Warp release that adds a table or a column is picked up by the next `dotnet ef migrations add` the same way. See [Design-time tooling](#design-time-tooling-dotnet-ef-migrations) if the migration comes out empty.

**5. MediatR and Warp share type names.** `Warp.Core.Handlers` and `MediatR` both define `IRequest`, `IRequestHandler`, `IPipelineBehavior` and `IMediator`. A file that imports both namespaces fails with CS0104 (ambiguous reference). Alias the one you use less, or fully qualify it:

```csharp
using WarpMediator = Warp.Core.Handlers.IMediator;

public sealed class Checkout(MediatR.ISender mediatr, WarpMediator warp) { /* … */ }
```

The two do not cross-register. `AddWarp` registers no MediatR request, handler or pipeline-behavior type, and `AddMediatR` (even when scanning the assembly that holds your Warp handlers) registers no handler for a Warp request. A MediatR request runs through your MediatR behaviors exactly once, and a Warp request runs through Warp's own mediator and its `IPipelineBehavior` chain. `MediatRCoexistenceTests` pins this against MediatR 12.5.0. Warp does not bridge the two: a Warp handler cannot be sent through `ISender`, and the other way round.

## Connection string vs `NpgsqlDataSource`

Both work. If a runtime uses an `NpgsqlDataSource` (Aspire's `AddAzureNpgsqlDataSource` / `AddNpgsqlDataSource`, AWS RDS IAM auth, Cloud SQL, Managed Identity, custom SSL / password providers), Warp's notification transport, lock, semaphore, and server-context connections thread that same data source through — so they inherit its auth and encryption settings instead of opening from a bare connection string that would drop them. If you pass a connection string instead, Warp uses that.

Warp picks up the data source whether it's attached to the `DbContext` (`UseNpgsql(dataSource)`) **or** registered in DI (`AddNpgsqlDataSource()` / Aspire, with `UseNpgsql()` resolving it from the container). The options-attached one wins when both are present. *(Prior to 3.6.0 only the `DbContext`-attached data source was consulted; a DI-only registration was silently ignored and Warp fell back to the connection string.)*

## Connection poolers

Warp needs a **session-mode** connection. A pooler in transaction mode — Neon's `-pooler` host, Supabase's `6543`, Azure's `6432`, any PgBouncer with `pool_mode = transaction` — silently breaks session-scoped advisory locks and `LISTEN`/`NOTIFY`, which surfaces as `InvalidOperationException: Attempted to release a lock that was not held`. See [Connection Pooling](/docs/operations/connection-pooling) for the full picture, a two-line test for any connection string, and what a stranded lock costs you.

## What lives in the database, what lives in DI

Everything Warp persists is in your `DbContext`. Everything Warp orchestrates (workers, server tasks, background services, dashboard push, distributed locks) is in DI. There is no out-of-band state — no Redis, no message broker, no separate service catalog. A consequence: `EnsureCreatedAsync()` is sufficient for getting started, but migrations are still mandatory for production (so that schema changes ship with your application code, not as a tooling step).
