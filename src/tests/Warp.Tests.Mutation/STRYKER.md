# Stryker.NET Mutation Testing

## Overview

Mutation testing for Warp runs two sets of tests, neither of which needs Docker:

- **The SQLite runners** in this project (`Warp.Tests.Mutation`): 307 tests (275 run, 32 skipped on SQLite), about 12 seconds.
- **The `Category=NoDb` tests of `Warp.Tests`**: 2,593 tests in 226 classes, about 40 seconds. They are most of the coverage of the pure-logic files (`ServerTaskSignals`, `MetricTiers`, `FinalizedParentsPayload` and the like). See [How the NoDb tests are included](#how-the-nodb-tests-are-included).

Other details:

- **Tool:** `dotnet-stryker` 5.2.0, pinned in the repo-root `dotnet-tools.json` (`dotnet tool restore`). Stryker 5 runs on the .NET 10 runtime.
- **Runner:** `"test-runner": "mtp"` (Microsoft Testing Platform; xUnit v3 is MTP-only). It is still marked preview upstream.
- **Entry point:** `run-stryker.sh`, which wraps `dotnet stryker`. Use it instead of a bare `dotnet stryker`, which runs only the SQLite runners.
- **CI:** `.github/workflows/mutation.yml`, weekly plus manual runs. It reports the score and does not gate on it (see [CI](#ci)).

## How to run

```bash
dotnet tool restore                     # once, from the repo root
cd src/tests/Warp.Tests.Mutation

# Check the project is green first (a red project makes every mutant look killed)
dotnet run

# CI slice (see below), about 10-11 min locally
./run-stryker.sh --break-at 0 \
  -m "**/Warp.Core/Publisher.cs" -m "**/Warp.Core/BatchPublisher.cs" \
  -m "**/Warp.Core/RecurringJobPublisher.cs" -m "**/Warp.Core/RecurringJobName.cs" \
  -m "**/Services/RecurringJobService.cs" -m "**/Services/ServerCommandService.cs" \
  -m "**/Services/DashboardStatsService.cs" -m "**/Services/JobGroupQueryService.cs" \
  -m "**/Services/MetricTiers.cs" -m "**/Services/BucketKeyFilters.cs" -m "**/Helper/JobHelper.cs" \
  -m "**/Events/ServerTaskSignals.cs" -m "**/Notifications/NotificationDispatch.cs" \
  -m "**/Notifications/FinalizedParentsPayload.cs" -m "**/Notifications/EnqueueNotifyingSave.cs"

# Single file (about 7 min: the build, the initial test run and the per-test coverage capture are a fixed cost)
./run-stryker.sh --break-at 0 -m "**/Services/JobGroupQueryService.cs"

# Whole Warp.Core / Warp.Worker per config (Core took 48 min locally)
./run-stryker.sh
./run-stryker.sh --config-file stryker-config.worker.json
```

`--break-at 0` keeps a low score from exiting 1. Without it the configs' `break` thresholds apply. Reports go to `StrykerOutput/<timestamp>/reports/` (`mutation-report.html`, `mutation-report.json`), which is gitignored. The script also leaves the NoDb test list and the generated filter in `StrykerOutput/`.

Where the time goes (CI slice, MacBook, `concurrency` 4): about 1 min to build, 6 min for the initial test run and the per-test coverage capture of the 2,900 tests, and 4 min to test the mutants. The fixed cost is the same for one file or fifteen.

## How the NoDb tests are included

The NoDb tests stay in `Warp.Tests` and run from its own assembly. They cannot be copied into this project, because Warp.Core, Warp.Worker and the provider packages grant `InternalsVisibleTo` to `Warp.Tests` only, and production code is not changed for mutation testing.

`stryker.slnx` therefore lists `Warp.Tests` beside this project, and `test-case-filter` keeps its DB tests out:

- **Stryker 5.2 cannot filter on a trait with xUnit v3.** Its MTP runner applies `test-case-filter` itself when the test app has no MTP `--filter` option (xUnit v3 has `--filter-trait` and similar instead). In that mode it accepts only `FullyQualifiedName`, `Name`, `DisplayName` and `ClassName`, and rejects `Category=NoDb` with "The test-case-filter property 'Category' is not supported". It also has no way to pass extra arguments to the test app.
- **Class names cannot stand in for the category either.** Excluding `*_PostgreSql` and `*_SqlServer` (the generated DB classes) still leaves 34 hand-written DB tests, such as `PostgresLockProviderDataSourceTests` and `SqlServerCompatibilityLevelTests`.
- **So `run-stryker.sh` asks xUnit which tests are NoDb:**
  1. It builds `Warp.Tests` (`net10.0`).
  2. It lists `--filter-trait Category=NoDb`. Listing never constructs a fixture, so no container starts.
  3. It reduces that list to its classes and builds `FullyQualifiedName~Warp.Tests.Mutation.|FullyQualifiedName~<Ns.Class>.|...`. The trailing dot keeps `FooTests` from matching `FooTestsBase`.
  4. It checks that the class filter selects exactly the NoDb tests out of the full list, using the same "contains" match Stryker uses. If a class mixed NoDb and DB tests, or one class name were a prefix of another, the script stops and prints the extra tests. Nothing runs that could start a container.
  5. It passes the filter with `--test-case-filter`. The command line overrides the config's filter.
- **The configs' own `test-case-filter` is `FullyQualifiedName~Warp.Tests.Mutation.`**, so a bare `dotnet stryker` runs only the SQLite runners. It never runs a DB test, even though `Warp.Tests` is in the solution.
- **Stryker runs tests by UID.** It discovers every test in `Warp.Tests`, which constructs nothing. It then runs only the selected tests by UID. xUnit builds only the class and collection fixtures of the tests it runs, so the DB fixtures, and with them Testcontainers, are never created. Every run behind the numbers below was checked with `docker ps -a --filter label=org.testcontainers`: no container.
- **New NoDb tests are picked up without any change here**, because the filter is rebuilt from the trait on every run. A new NoDb class with a DB-category test in it fails the script's check.

## Ignore policy

Mutations that no test should pin are ignored with `ignore-methods`, in both configs:

| Pattern | What it covers |
|---|---|
| `*Exception.ctor` | Every argument of `new XxxException(...)`: messages and their interpolations. The `throw` itself is still mutated (statement removal), so a test must still show that the exception is thrown. |
| `*LogTrace`, `*LogDebug`, `*LogInformation`, `*LogWarning`, `*LogError`, `*LogCritical` | The calls on `ILogger` (`_logger.LogWarning(...)`, `_logger?.LogWarning(...)`), including their message templates. Warp.Core has no `[LoggerMessage]` methods. |
| `Debug.WriteLine` | Debugger-only diagnostics (the unsaved-outbox check's own failure). |

`ignore-methods` ignores every mutation inside the matching call, and also the removal of the call statement. A removed log line or a changed exception message is never what a test should fail on.

These stay mutated on purpose, because they are contracts and phase-2 tests should pin them:

- Telemetry: `WarpTelemetry.*.Add(...)` tag names (`"queue"`, `"type"` and others), `Activity.SetTag(...)`.
- `JobLog` rows: `EventType`, `Level` and `Message`, which are written through object initializers, not a logger.
- Lock names and key patterns: `$"warp:recurring:{jobName}"`, `stats:` and other counter keys, LIKE patterns.

A note on `JobLogger`: while a job runs, Information-and-above log lines go to the job's log too (`JobLoggerProvider`). The handlers' own `ILogger` lines are the point of that. Warp.Core's own log lines that reach a job log are diagnostics, not a contract, so the policy above still applies to them.

In the CI slice the policy ignores 23 mutants: 13 in exception messages, 4 in logger calls, and 6 for `Debug.WriteLine`, including the removal of the two `catch` blocks that hold nothing else. In the whole of Warp.Core it ignores 533.

## Equivalent mutants

A mutant that no test can kill, because the mutated code behaves identically, is marked in the source:

```csharp
// Stryker disable once Statement : with both lists empty the loops below add nothing; the return only skips the lock
return;
```

Rules:

- **Only provable equivalence.** The reason must show that no caller can see a difference, for example a fast path that skips work that is a no-op anyway. "Hard to test" or "the test would be slow" is not a reason: such a mutant goes in the phase-2 list.
- **`disable once <Mutator>` silences every mutation of that kind on the next statement**, not one replacement. Check the report before adding a comment. If the same statement has a killed mutant of the same kind, leave the equivalent one surviving and list it as a known equivalent instead. `FinalizedParentsPayload.cs` lines 106–107 are examples: `separator <= 0` is equivalent, but `separator > 0` on the same expression is killed.
- The reason is the comment's text. Stryker reports it as the mutant's status reason.
- **Disabling a `return;` statement brings back the removal of its `{ return; }` block**, which Stryker otherwise filters as "block already covered". Put the comment above the `if` and name both: `Statement,Block`.

Marked so far (15 mutants: 12 in phase 1, 3 in phase 2, 2026-11-30):

| File | Line(s) | Mutator | Why it is equivalent |
|---|---|---|---|
| `Events/ServerTaskSignals.cs` | `NoteFinalized` early return | Statement, Block | With both lists empty the loops add nothing; the return only skips the lock. |
| `Events/ServerTaskSignals.cs` | `TakeSettledJobs` empty check | Block | The spread of the empty set is an empty array too, and `Clear` on it is a no-op. |
| `Events/ServerTaskSignals.cs` | `Subscription.Dispose` and `PayloadSubscription.Dispose` second-call return | Statement, Block (×2) | `_wake` is null only after a first `Dispose`; `Remove(null)` finds nothing (the waker is never null) and `_wake` stays null. |
| `Notifications/NotificationDispatch.cs` | `FireAsync` fast path | Logical, Statement, Block | It only skips a loop that is empty or calls the sealed `NullNotificationTransport`, whose `PublishAsync` does nothing. |
| `Publisher.cs` | `RunPublishPipeline` no-behavior return | Block | With no behaviors the chain is a completed task and the same context is returned. |
| `BatchPublisher.cs` | `RunPublishPipeline` no-behavior return | Block | With no behaviors the chain is a completed task and `context.Metadata` is the same dictionary. |
| `Publisher.cs`, `BatchPublisher.cs` | `MarkStaged` logger lookup (`??=` → `=`) | Assignment (×2) | `MarkStaged` runs only inside a publish call, while the scope is alive; `AddLogging` registers `ILogger<>` as a singleton, so every lookup on that provider returns the same logger (or null each time without logging). Looking it up again logs to the same place. |
| `Notifications/NotificationDispatch.cs` | `CapturePending` awaited-child `continue` | Statement | The entry is `Awaiting`, so `ShouldEmit` (`Enqueued` only) is false and the next check continues anyway. |

Known equivalents left surviving (they cannot be marked without hiding a killed mutant):

- `Notifications/FinalizedParentsPayload.cs:106`: `separator < 0` → `separator <= 0`. With separator 0 the parents part is empty, and the whole `;...` payload fails to decode the same way.
- `Notifications/FinalizedParentsPayload.cs:107`: `separator < 0` → `separator <= 0`. With separator 0 the parents part has already failed to decode, so `&&` never reads the settled part.
- `Services/JobGroupQueryService.cs:101`: `x.ParentJob != null ? x.ParentJob.Kind : null` → `true ? ...`. The projection runs as SQL, where a missing parent is a LEFT JOIN row of NULLs, so the parent's kind reads null either way. The `false` mutant on the same statement is killed.
- `Services/RecurringJobService.cs:127`: `l.Job != null ? l.Job.Type : null` → `true ? ...`. The same LEFT JOIN argument; the `false` mutant on the statement is killed.
- `RecurringJobPublisher.cs:115`: `format |= CronFormat.IncludeSeconds` → `format ^= ...`. `format` is always `CronFormat.Standard` (0) there, and `0 ^ 1 == 0 | 1`. The `&=` mutant on the same statement is not (it has no coverage, see phase 2 below).

## CI

`.github/workflows/mutation.yml`:

- **Schedule:** Sunday 04:00 UTC, which does not collide with `test.yml` (Monday 02:00) or `perf.yml` (Monday 03:00). It runs the **core** config over the CI slice.
- **Manual:** Actions > Mutation > Run workflow, with these inputs:
  - `config`: `core` or `worker`.
  - `mutate`: optional comma-separated globs. When empty, `core` runs the slice and `worker` runs the whole configured project.
  - The inputs reach the script through `env`. They are never interpolated into `run:`.
- **Report only:** `--break-at 0`, so the score never fails the run.
- **What does fail the run:**
  - The mutation project failing its own tests. A separate step runs it first, and `--break-on-initial-test-failure` is set, which also covers the NoDb tests in Stryker's initial run.
  - `run-stryker.sh` refusing the NoDb filter.
  - Stryker erroring out (build failure, compile error, crash). Stryker 5.2 exits 1 on a compile error.
- **Output:** the score and a per-file table go to the job summary. The HTML/JSON report is uploaded as the `mutation-report-<config>` artifact (30 days).
- **Timeout:** 60 minutes. The slice takes about 11 minutes locally. A whole-Core run (48 minutes locally) will likely not fit on a 4-vCPU runner, so run it locally or with a narrower `mutate`.

The slice is defined in `CORE_SLICE` in the workflow. Keep the two lists in step.

## CI slice and baseline (2026-11-30, Stryker 5.2.0)

**Phase 2 (same day): 60.29% → 98.40%**, 689 mutants scored, 12m05s locally. See [Phase 2](#phase-2-2026-11-30) below; the phase-1 numbers follow it.

The slice is the 15 Warp.Core files picked in #395 from the files the SQLite runners covered. It is unchanged here, so the before and after numbers compare the same mutants. With the NoDb tests in, more files are now worth a slice slot: see the whole-Core table and the phase-2 list.

**Slice: 47.15% → 60.29%**, 690 mutants scored, in about 10–11 min locally (10m02s and 10m33s on the last two runs; MacBook, `concurrency` 4; expect longer on a 4-vCPU runner).

| Run | Score | Killed | Survived | No coverage | Mutants scored |
|---|---|---|---|---|---|
| Before: main, CI run 46385689844 (SQLite runners only) | 47.15% | 339 | 227 | 153 | 719 |
| Ignore policy only (the before run without the 21 scored mutants it now ignores) | 48.57% | 339 | 220 | 139 | 698 |
| NoDb tests + ignore policy (local, before the equivalent marks) | 59.60% | 416 | 208 | 74 | 698 |
| After: NoDb tests + ignore policy + equivalent marks (local) | 60.29% | 416 | 201 | 73 | 690 |

What changed, mutant by mutant (the same mutants compared between the before and the after run):

- **The NoDb tests** killed 87 more mutants: 43 that survived before and 44 that had no coverage. Another 21 went from no coverage to survived. They are now covered but not pinned, and they are in the phase-2 list.
- **The ignore policy** dropped 21 scored mutants (23 in all; the other 2 were not scored before either). They were 7 survivors and 14 with no coverage, all of them messages.
- **The equivalent marks** dropped 8 scored mutants: 7 survived and 1 with no coverage. They mark 12 in all; the other 4 are `{ return; }` blocks that Stryker had hidden behind its "block already covered" filter until their statement mutant was disabled.
- **No mutant went from killed to survived.** An earlier version of this list named `Helper/JobHelper.cs:72` (`scheduleTime > now` → `scheduleTime < now`). That line has two "Equality mutation" mutants, and the comparison matched mutants by file, line and mutator name, so it crossed them. Main's report (CI run 46385689844) and every later run agree: `>=` and the negation are killed by two SQLite-runner tests, and `<` survived on main too. Nothing depended on timing or on the coverage attribution. It survived because every publish test used the default schedule time, which is exactly `now`. Phase 2 kills it with `JobHelperTests`.

Per file (after phase 1; the phase-2 table below supersedes it):

| File | Score | Killed | Survived | No coverage |
|---|---|---|---|---|
| `Services/DashboardStatsService.cs` | 53.4% | 87 | 47 | 29 |
| `Services/JobGroupQueryService.cs` | 30.6% | 22 | 37 | 13 |
| `BatchPublisher.cs` | 51.2% | 43 | 31 | 10 |
| `Publisher.cs` | 66.3% | 55 | 18 | 10 |
| `Notifications/NotificationDispatch.cs` | 53.7% | 22 | 17 | 2 |
| `Services/RecurringJobService.cs` | 57.6% | 19 | 14 | 0 |
| `Services/BucketKeyFilters.cs` | 47.6% | 10 | 11 | 0 |
| `RecurringJobPublisher.cs` | 44.4% | 8 | 5 | 5 |
| `Events/ServerTaskSignals.cs` | 85.7% | 48 | 7 | 1 |
| `Services/MetricTiers.cs` | 71.4% | 15 | 5 | 1 |
| `Notifications/FinalizedParentsPayload.cs` | 90.9% | 50 | 5 | 0 |
| `Helper/JobHelper.cs` | 73.3% | 11 | 2 | 2 |
| `RecurringJobName.cs` | 71.4% | 5 | 2 | 0 |
| `Notifications/EnqueueNotifyingSave.cs` | 100.0% | 4 | 0 | 0 |
| `Services/ServerCommandService.cs` | 100.0% | 17 | 0 | 0 |

**Whole projects** (same day, same machine):

| Config | Score | Killed | Survived | No coverage | Duration |
|---|---|---|---|---|---|
| Core, before (SQLite runners only, #395) | 4.30% | 460 | 1061 | 9170 | 4m01s |
| Core, after (NoDb + ignore policy) | 47.10% | 5165 | 1865 | 3935 | 47m44s |
| Worker, before (#395) | 5.12% | 194 | 140 | 3471 | 1m58s |

Notes on the table:

- **Killed** includes timeouts (25 in the Core after run).
- The Core after run was made before the equivalent marks, which change 10 of its mutants.
- The Worker config was not re-run here. Its scores still measure little, because the worker execute path needs provider SQL. See [Dropped runners](#dropped-runners-2026-11-30).

The top surviving mutator kinds in the whole Core run, which is where phase-2 tests pay off most:

- **No coverage:** equality (1,089), statement (614), string (351).
- **Survived:** statement (479), equality (360), string (256), logical (147).

The 2026-04-17 baseline (Core 99.60%, Worker 51.53%) is **no longer comparable**. It predates the 3.0 server-context change and the provider-SQL rework, and the runner set has shrunk since (see below).

The per-file survivor list for phase 2 is `docs/plans/2026-11-30-mutation-phase-2-survivors.md`.

### Phase 2 (2026-11-30)

Tests that pin the contract values (telemetry tags, `JobLog` rows, lock names, LIKE patterns, windows and orderings) killed the phase-2 list. Most are NoDb tests on the EF Core in-memory provider, so Stryker runs them. The DB-backed ones were added to bases that already had a SQLite runner, plus two new runners (`WorkerDetailTests`, `WorkerJobLogsTests`). Every DB test also runs on PostgreSQL and SQL Server through `[GenerateDatabaseTests]`.

| Run | Score | Killed | Survived | No coverage | Mutants scored |
|---|---|---|---|---|---|
| Before: end of phase 1 | 60.29% | 416 | 201 | 73 | 690 |
| After: phase-2 tests + 3 new equivalent marks | 98.40% | 678 | 7 | 4 | 689 |

The scored count drops by one, not three. The 3 new marks remove 3 survivors (one each in `Publisher.cs`, `BatchPublisher.cs` and `NotificationDispatch.cs`), but `Publisher.cs` and `BatchPublisher.cs` still score 83 and 84 mutants, as before, so each now scores one mutant the phase-1 run did not. Which mutant that is was not traced.

| File | Before | After | Killed | Survived | No coverage |
|---|---|---|---|---|---|
| `BatchPublisher.cs` | 51.2% | 100.0% | 84 | 0 | 0 |
| `Publisher.cs` | 66.3% | 100.0% | 83 | 0 | 0 |
| `Events/ServerTaskSignals.cs` | 85.7% | 100.0% | 56 | 0 | 0 |
| `Notifications/NotificationDispatch.cs` | 53.7% | 100.0% | 40 | 0 | 0 |
| `Services/BucketKeyFilters.cs` | 47.6% | 100.0% | 21 | 0 | 0 |
| `Services/MetricTiers.cs` | 71.4% | 100.0% | 21 | 0 | 0 |
| `Helper/JobHelper.cs` | 73.3% | 100.0% | 15 | 0 | 0 |
| `RecurringJobName.cs` | 71.4% | 100.0% | 7 | 0 | 0 |
| `Services/ServerCommandService.cs` | 100.0% | 100.0% | 17 | 0 | 0 |
| `Notifications/EnqueueNotifyingSave.cs` | 100.0% | 100.0% | 4 | 0 | 0 |
| `Services/JobGroupQueryService.cs` | 30.6% | 98.6% | 71 | 1 | 0 |
| `Services/DashboardStatsService.cs` | 53.4% | 97.5% | 159 | 2 | 2 |
| `Notifications/FinalizedParentsPayload.cs` | 90.9% | 96.4% | 53 | 2 | 0 |
| `Services/RecurringJobService.cs` | 57.6% | 93.9% | 31 | 2 | 0 |
| `RecurringJobPublisher.cs` | 44.4% | 88.9% | 16 | 0 | 2 |

What is left (11 mutants), and why:

- **Known equivalents** (listed under [Equivalent mutants](#equivalent-mutants)): `FinalizedParentsPayload.cs:106` and `:107`, `JobGroupQueryService.cs:101`, `RecurringJobService.cs:127`, `RecurringJobPublisher.cs:115` (`^=`).
- **Blocked on open bugs** (reported, not fixed in phase 2):
  - `DashboardStatsService.cs:564` (×2): `DashboardStatistics.Pending` counts every job with `ScheduleTime < now` in any state. A test would pin that, so it waits for a decision on what Pending should mean.
  - `DashboardStatsService.cs:367` (the `continue` after a key that does not classify): on a failed classify the bucket start is `DateTime.MinValue`, and the hour cut drops it unless the window starts exactly at `MinValue`. That needs a window of about 17.8 million hours, which `GetStatsHistory` accepts because, unlike `GetCountersHistory`, it does not clamp `hours`. `?hours=2147483647` makes it throw. With a clamp, this mutant is provably equivalent.
  - `RecurringJobPublisher.cs:115` (`&=`): only a valid 6-part (seconds) cron reaches it, and registering one throws, because `AddOrUpdateRecurringJob` and `RecurringJobScheduler` parse the expression without `CronFormat.IncludeSeconds`. The docs promise 6-part expressions.
- **Reachable only through a race**: `DashboardStatsService.cs:626` (`"Unknown"` server name). The worker's server row has a required FK with cascade delete, so the server is missing only if `ServerCleanup` deletes it between the method's two reads.
- **Differs only on SQL Server**: `RecurringJobService.cs:115` (the empty-page return for an unknown name). Without it, the query runs with `RecurringJobId == null`, which matches nothing, and the page is the same, except for a negative `pageSize`, where SQL Server rejects `OFFSET ... FETCH -1`. SQLite and the in-memory provider accept it, so no test Stryker runs can tell.

## Architecture

- **`Warp.Tests.Mutation/`**: a separate test project with only the SQLite fixture. No Testcontainers, no Docker.
- **`SqliteTestRunners.cs`**: a hand-curated list of `Warp.Tests` abstract bases, each run as a `_Sqlite` class on `SqliteFixture`.
- **`Fixtures/SkipOnSqliteAttribute.cs`**: skips named inherited tests of a runner whose base is mostly SQLite-compatible. The tests are named with `nameof(Base.Method)`, so a rename breaks the build instead of silently un-skipping a test.
- **`run-stryker.sh`**: the entry point. It builds the NoDb filter and calls `dotnet stryker` (see [How the NoDb tests are included](#how-the-nodb-tests-are-included)).
- **`stryker-config.json`**: the Core config. It mutates `Warp.Core` and excludes entities, DTOs and interfaces. It also holds the ignore policy and the SQLite-only default filter.
- **`stryker-config.worker.json`**: the Worker config. It mutates `Warp.Worker`, has lower thresholds, and shares the ignore policy and default filter.
- **`stryker.slnx`**: a mini solution for Stryker that holds Warp.Core, Warp.Worker, the source generator, this project and `Warp.Tests`.
  - It declares its only solution platform as `AnyCPU` (no space). Stryker 5.2 passes the solution platform unchanged to its Buildalyzer analysis. With the default `Any CPU`, Warp.Worker then resolves Warp.Core's reference assembly at `obj/Any CPU/...`, which the real build never writes, and the Worker config dies with `FileNotFoundException`.
  - With `solution` set, Stryker 5.1+ refuses `test-projects` ("Test projects cannot be specified when running Stryker in solution context"). The test projects are found through the solution.
  - Building the solution builds `Warp.Tests` for both TFMs, so the .NET 11 SDK is needed. Stryker itself uses `net10.0` (`target-framework`).
- **`SqliteFixture`**: in-memory SQLite with `schema: null` (SQLite has no schema support). A named shared-cache memory database (`Mode=Memory;Cache=Shared`) that the fixture's open connection keeps alive, not `:memory:`: tests that build an `AddWarp` host from the fixture's connection string need a new connection to reach the same database, and the SQLite provider refuses one private to its connection.

## Dropped runners (2026-11-30)

Since 3.0, the worker claim, the message claim and every row lock are provider SQL (`IWarpSqlQueries`, implemented for PostgreSQL and SQL Server only). The row locks cover requeue, delete, stale-job recovery and server cleanup. `TestTasks.QueriesFor` hands any non-Npgsql context the SQL Server implementation, so on SQLite these paths fail with T-SQL syntax errors or a `SqlParameter` cast. Production code is never changed for SQLite, and a third SQL implementation in test code would mutate-test SQL that ships nowhere. These runners were therefore removed, because most or all of their tests reach that SQL:

`ActivityTrace`, `CancellationMode`, `CrashRecovery`, `HandlerLog`, `JobExpirationTimeout`, `JobLog`, `MessageRoutingError`, `MessageRoutingTask`, `Mutex`, `Pipeline`, `Priority`, `RequeueEdgeCase`, `Retention`, `RetentionEdgeCase`, `Retry`, `StatCounter`, `Worker`, `WorkerIdLog`.

These runners stay, with `[SkipOnSqlite]` on the tests that reach provider SQL:

| Runner | Skipped | Why |
|---|---|---|
| `BackgroundTask` | 4 | Server cleanup and stale-job recovery row locks |
| `FailedJobTypeFilter` | 2 | Requeue row lock |
| `HourlyStats` | 2 | Worker claim |
| `JobCommandService` | 20 | Requeue and delete row locks |
| `RecurringJobBug` | 1 | Requeue row lock |
| `SpanPropagation` | 2 | Message claim |

As a result, `JobCommandService`, `StaleJobRecovery`, `MessageRouter` and the worker execute path (`WarpWorkerService`, the dispatcher, the retry and concurrency pipelines) are still mostly **NoCoverage** under Stryker, NoDb tests or not. Those paths are covered by the PostgreSQL and SQL Server suites in `Warp.Tests`, which Stryker does not run.

## Adding tests for new code

- **A NoDb test** (`[Trait("Category", "NoDb")]` in `Warp.Tests`) is picked up by the next `run-stryker.sh` run. Nothing to do here. Keep a class's tests all NoDb: the script refuses a class that mixes categories.
- **A new SQLite-compatible abstract base** in `Warp.Tests` (no worker claim, no row locks, no nested transactions) needs one entry in `SqliteTestRunners.cs`:

```csharp
[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class NewTests_Sqlite(SqliteFixture fixture) : NewTestsBase(fixture);
```

If a few of its tests reach provider SQL, skip them by name:

```csharp
[SkipOnSqlite("Requeue locks job rows with provider SQL", nameof(NewTestsBase.Requeue_Something))]
```

Then run `dotnet run` and confirm the project has 0 failures.

## Config details

### Excluded from mutation (Core)

Entities, DTOs, interfaces, enums and attributes are excluded. They are pure data containers, where mutations are noise. See the `mutate` array in `stryker-config.json`. A `--mutate` on the command line (as in CI) replaces the configured patterns.

### Thresholds

| Project | Break | Low | High |
|---------|-------|-----|------|
| Core    | 60    | 70  | 80   |
| Worker  | 50    | 60  | 70   |

CI passes `--break-at 0` (report only), so the break value applies only to local runs without that flag.

### Stryker 5 notes

- The `$schema` URL was dropped from both configs. Its old path (`.../src/Stryker.Core/Stryker.Core/stryker-config.schema.json`) returns 404, and Stryker.NET no longer publishes a schema.
- 5.1 aborts on conflicting options, which is why `test-projects` was removed (see Architecture).
- `test-case-filter` with the MTP runner is applied by Stryker itself for xUnit v3, and supports only `FullyQualifiedName`, `Name`, `DisplayName` and `ClassName` (see [How the NoDb tests are included](#how-the-nodb-tests-are-included)). The SQLite runners' skips still live in the test project, so that `dotnet run` and Stryker agree.
- `language-version` is deprecated (use `LangVersion` in the csproj). `--diag` replaces `dev-mode`.

### Known limitations

- Provider SQL (claim, row locks) cannot run on SQLite. See [Dropped runners](#dropped-runners-2026-11-30).
- SQLite has no schema support, so `TestContext` uses `schema: null`.
- SQLite doesn't support nested transactions.
- The Stryker log shows several hundred `CompileError` mutants (for example around the `WarpMeterCollector` struct fields). Stryker's safe mode removes them, and they do not count toward the score.
- The filter is about 15 KB of command line. That is fine on Linux and macOS, but on Windows it is half of `CreateProcess`'s 32K limit.
- Kill the LSP (`csharp-ls`) before running if the IDE has the worktree open, because it locks `SourceGenerator.dll`.

## Troubleshooting

### "SourceGenerator.dll is locked"
```bash
taskkill //F //PID $(tasklist | grep csharp-ls | awk '{print $2}')
```

### "Test projects cannot be specified when running Stryker in solution context"
Remove `test-projects` from the config. With `solution` set, Stryker 5.1+ finds the test projects through `stryker.slnx`.

### Worker run fails with "Could not find file .../obj/Any CPU/Debug/net10.0/ref/Warp.Core.dll"
`stryker.slnx` lost its `<Platform Name="AnyCPU" />` (see Architecture). The "simulated build failed ... Stryker may fail later" warnings for Warp.Worker and the test projects are expected and harmless.

### "The test-case-filter property 'Category' is not supported"
Stryker 5.2 cannot filter on an xUnit v3 trait. Use `run-stryker.sh`, which turns `Category=NoDb` into class names.

### `run-stryker.sh`: "the class filter selects N tests but M are Category=NoDb"
A NoDb class also holds DB tests, or one class's full name is a prefix of another's. The script prints the extra tests. Move them so each class has one category.

### Did a run start containers?
Check with `docker ps -a --filter label=org.testcontainers`. If one did, a DB test got through the filter: check `StrykerOutput/test-case-filter.txt`, and make sure the run went through `run-stryker.sh` or used the configs' default filter.
