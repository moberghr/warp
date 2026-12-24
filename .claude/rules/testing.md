---
paths:
  - "src/tests/**"
  - ".github/workflows/test.yml"
---

# Testing Standards

> ~6,000 tests in `src/tests/Warp.Tests/`, xUnit v3 (`xunit.v3.mtp-v2`) + Shouldly + Moq + Respawn + Testcontainers (Postgres + MSSQL). Full suite about 4–5 minutes locally; ~2,170 NoDb / ~1,910 PostgreSQL / ~1,910 SQL Server / ~2,170 SQLite.
> Two rules from other files that tests need: `WarpTestServer` runs the default dispatcher mode, so a test of single-worker behaviour sets `UseDispatcher = false` and says why (§6.1); a test that waits on worker-written `JobLog` rows polls the committed row (§2.14).

## Structure

- **§4.1** Tests are organised by **feature folder** (`Admin/`, `Core/`, `Features/Retry/`, `Worker/`, `Notifications/`, etc.), not by unit-vs-integration split.
- **§4.2** The `[GenerateDatabaseTests]` source generator (`src/tests/Warp.Tests.SourceGenerator/`) emits `_PostgreSql`, `_SqlServer` and `_Sqlite` concrete subclasses from a single abstract base. Hand-write only the abstract base; the generator handles fixtures, collections, and the `Category` trait. The attribute has three named arguments and no positional one: `WithPush = true` (SQL Server fixture with Service Broker enabled, for database-push tests; no `_Sqlite` class, SQLite has no push), `SerializeInCollection = "HeavyIntegration"` (§4.7.1) and `SkipSqlite = "reason"` (no `_Sqlite` class; the reason is reviewed). One test is skipped on SQLite with `SqliteSkip.When(fixture, "reason")`.
- **§4.3** Test categories (xUnit traits):
  - `NoDb` — ~2,170 tests. No container, no DB, no fixture. Examples: `PollingBackoffTests`, `MetadataSerializerTests`, `DashboardAuthTests` (uses `Microsoft.AspNetCore.TestHost`).
  - `Sqlite` — ~2,170 tests: the same bases on a temporary SQLite file per class (`SqliteClassFixture`), no database container (the `Sqs` bases still start Floci), plus the provider's own tests in `Providers/Sqlite/`.
  - `Sqs` — the AWS bridge's emulator tests (`Bridge/Aws`: listener, SQS and SNS sends) against **Floci**, an AWS emulator (`SharedFlociContainer`: one container per process, started by the first test that needs it; every test makes its own uniquely named queues and topics, so nothing is reset). They are also `[GenerateDatabaseTests]` classes, so they carry `PostgreSql` / `SqlServer` / `Sqlite` too and run in those CI rows (which pre-pull the Floci image so a cold pull stays outside a test's budget). The bridge's NoDb tests (stubbed `IAmazonSQS` / `IAmazonSimpleNotificationService`) need no container.
  - `PostgreSql` / `SqlServer` — ~1,910 each (DB-paired tests generated from a single base). The base class decides the style, not the attribute: a base that takes `IDatabaseFixture` and implements `IAsyncLifetime` is unit-style against the real DB; a base deriving from `IntegrationTestBase` boots a `WarpTestServer` (full worker + background tasks) and configures it per test (`WarpTestServer.StartAsync(Fixture, config => ...)` — batched completion, dispatcher mode and multi-server shapes are server configuration, not fixture kinds).

- **§4.3.1** **Database versions.** The shared test containers default to `postgres:latest` and `mcr.microsoft.com/mssql/server:2022-latest`. Set `WARP_TEST_POSTGRES_IMAGE` / `WARP_TEST_SQLSERVER_IMAGE` to a full image reference to run against another version (e.g. `WARP_TEST_POSTGRES_IMAGE=postgres:17.12`). The Floci container (`Category=Sqs`) defaults to `floci/floci:2.5.0`; `WARP_TEST_FLOCI_IMAGE` swaps it (another LocalStack-compatible emulator, or a newer Floci; keep `test.yml`'s pre-pull in step). `Warp.Tests` (and `Warp.Adapters.Refit.Refit11Tests`) multi-target `net10.0;net11.0`: `dotnet test` runs both unless `-f` picks one. CI (`test.yml`) has two shapes, each row's image pinned to an exact tag: **latest** on every push/PR — `net11.0` on NoDb (Refit 11 tests included), PostgreSQL 18, SQL Server 2025, SQLite; **full** weekly (`schedule`), on `workflow_dispatch` and via `workflow_call` from `release.yml` (the pack job `needs` it) — `net10.0` and `net11.0` × PostgreSQL 17 and 18, SQL Server 2022 and 2025, SQLite, NoDb. A break on an older version or on `net10.0` therefore shows up weekly or at release, not on the PR: when a change is version-sensitive, run that row locally or start the full workflow on the branch. Check names are `{database} ({framework})` in the latest shape and `Full · {database} ({framework})` in the full one, so a full run on a PR branch never overwrites the PR's latest-run checks on the same SHA.

- **§4.3.2** `Warp.Mediator.Tests` (+ `Warp.Mediator.Tests.Library`, a handler library its host never touches first) tests `Warp.Mediator` alone and references nothing else of Warp. Keep it so: a reference to Core would hide a dependency the package must not have (§2.6.1). Run `dotnet test --project src/tests/Warp.Mediator.Tests/Warp.Mediator.Tests.csproj`; CI runs it in the NoDb rows.

## Timing & Determinism

- **§4.4** Every test-affecting attribute defaults to **10s** (`[TimedFact]`, `[TimedTheory]`). A short default surfaces deadlocks and hangs immediately. Tests exercising genuinely slow behaviour (retry chains, end-to-end workloads) opt in explicitly with `[TimedFact(N_000)]`. See `src/tests/Warp.Tests/TestData/TimedFactAttribute.cs`. **NEVER raise the budget to fix a flake** — root-cause via the diagnostics infra.
- **§4.5** No `Task.Delay` in tests **except** for handlers meant to be cancelled (`CancellableCommand`).
- **§4.6** Tests needing deterministic timing configure `HealthCheckInterval = null` and call `WarpTestServer.RunHeartbeatOnceAsync` to drive the pause-state holder flip explicitly.
- **§4.7** No spray-N concurrency tests. Use `BarrierSignal` to pin handlers inside the critical section and assert with `N=2`, not by spraying 50 jobs and hoping.
- **§4.7.1** **Heavy integration classes serialize; light tests parallelize.** DB tests run `maxParallelThreads: 4` (matches a CI runner's vCPUs — `xunit.runner.json`). Classes that boot one or more full `WarpTestServer` hosts (each = 5 workers @100ms poll + ~10 server-task timers) opt into a shared serialized xUnit collection via `[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]` so at most one heavy server hammers the shared container at a time — light classes still parallelize freely. This is the load-side cure for thread-pool/DB-pool **starvation** that surfaces as an *unrelated* timing flake (a starved process freezes a victim test's server mid-run — its own `ScheduledJobActivation` stops firing — and its async continuations can't get a thread). When a previously-stable timing test starts flaking right after a new heavy-host test lands, suspect neighbor contention and add the neighbor to the serialized collection **before** touching the victim's budget (never bump `[TimedFact]` to mask — §0.3/§4.4). Also assert the result of any `SemaphoreSlim.WaitAsync(timeout)` — it returns `false` on timeout, and silently proceeding masks the real failure behind a generic hang.

## Test Construction

- **§4.8** Each test calls exactly ONE public method on ONE class. State set up via direct DB inserts. Fresh `_fixture.CreateContext()` for arrange / act / assert — no shared change tracking.
- **§4.9** Integration tests (`IntegrationTestBase`) publish jobs and wait for completion via `Server.WaitForCompletion()` / `Server.WaitForJobState()`. Cancel long-running jobs at the end so they don't block teardown (~600ms vs 30s).
- **§4.10** Test handlers are simple: empty body, throw, increment a counter. No unnecessary abstractions.
- **§4.11** Test naming: `MethodName_Scenario_ExpectedResult`.
- **§4.12** Use Shouldly: `job.CurrentState.ShouldBe(State.Completed)`, `result.ShouldNotBeNull()`, etc.
- **§4.13** Test code may use `DateTime.UtcNow` directly. Production code uses `TimeProvider` (§5.7).

## Writing a Unit Test (template)

```csharp
[GenerateDatabaseTests]
public abstract class MyTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;
    protected MyTestsBase(IDatabaseFixture fixture) => _fixture = fixture;
    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task MethodName_Scenario_ExpectedResult()
    {
        var ctx = _fixture.CreateContext();
        // arrange: direct DB inserts
        await ctx.SaveChangesAsync();

        // act: ONE call on ONE service
        var svc = TestTasks.CreateJobCommandService(_fixture.CreateContext());
        await svc.DeleteJob(jobId);

        // assert: fresh context
        var job = await _fixture.CreateContext().Set<Job>().FindAsync(jobId);
        job.CurrentState.ShouldBe(State.Deleted);
    }
}
```
