# Stryker.NET Mutation Testing

## Overview

Mutation testing for Warp uses a dedicated SQLite-only test project (`Warp.Tests.Mutation`). It needs no Docker: 266 tests (234 run, 32 skipped on SQLite) finish in about 12 seconds.

- **Tool:** `dotnet-stryker` 5.2.0, pinned in the repo-root `dotnet-tools.json` (`dotnet tool restore`). Stryker 5 runs on the .NET 10 runtime.
- **Runner:** `"test-runner": "mtp"` (Microsoft Testing Platform; xUnit v3 is MTP-only). It is still marked preview upstream.
- **CI:** `.github/workflows/mutation.yml`, weekly plus manual runs. It reports the score and does not gate on it (see [CI](#ci)).
- **Durations:** every run below took about 2–4 minutes locally. The 60-minute CI timeout leaves room for a slower runner and for whole-project runs.

## How to run

```bash
dotnet tool restore                     # once, from the repo root
cd src/tests/Warp.Tests.Mutation

# Check the project is green first (a red project makes every mutant look killed)
dotnet run

# CI slice (see below), about 2 min locally
dotnet stryker --break-at 0 \
  -m "**/Warp.Core/Publisher.cs" -m "**/Warp.Core/BatchPublisher.cs" \
  -m "**/Warp.Core/RecurringJobPublisher.cs" -m "**/Warp.Core/RecurringJobName.cs" \
  -m "**/Services/RecurringJobService.cs" -m "**/Services/ServerCommandService.cs" \
  -m "**/Services/DashboardStatsService.cs" -m "**/Services/JobGroupQueryService.cs" \
  -m "**/Services/MetricTiers.cs" -m "**/Services/BucketKeyFilters.cs" -m "**/Helper/JobHelper.cs" \
  -m "**/Events/ServerTaskSignals.cs" -m "**/Notifications/NotificationDispatch.cs" \
  -m "**/Notifications/FinalizedParentsPayload.cs" -m "**/Notifications/EnqueueNotifyingSave.cs"

# Single file (fast feedback, ~2 min: most of it is the build and the coverage capture)
dotnet stryker --break-at 0 -m "**/Services/JobGroupQueryService.cs"

# Whole Warp.Core / Warp.Worker per config (long; most mutants have no SQLite coverage, see below)
dotnet stryker
dotnet stryker --config-file stryker-config.worker.json
```

`--break-at 0` keeps a low score from exiting 1. Without it the configs' `break` thresholds apply. Reports go to `StrykerOutput/<timestamp>/reports/` (`mutation-report.html`, `mutation-report.json`), which is gitignored.

## CI

`.github/workflows/mutation.yml`:

- **Schedule:** Sunday 04:00 UTC, which does not collide with `test.yml` (Monday 02:00) or `perf.yml` (Monday 03:00). It runs the **core** config over the CI slice.
- **Manual:** Actions > Mutation > Run workflow, with these inputs:
  - `config`: `core` or `worker`.
  - `mutate`: optional comma-separated globs. When empty, `core` runs the slice and `worker` runs the whole configured project.
  - The inputs reach the script through `env`. They are never interpolated into `run:`.
- **Report only:** `--break-at 0`, so the score never fails the run.
- **What does fail the run:** the mutation project failing its own tests (a separate step runs it first, and `--break-on-initial-test-failure` is set), or Stryker erroring out (build failure, compile error, crash). Stryker 5.2 exits 1 on a compile error.
- **Output:** the score and a per-file table go to the job summary. The HTML/JSON report is uploaded as the `mutation-report-<config>` artifact (30 days). The job timeout is 60 minutes.

The slice is defined in `CORE_SLICE` in the workflow. Keep the two lists in step.

## CI slice and baseline (2026-11-30, Stryker 5.2.0, local run)

The slice is the 15 Warp.Core files that the remaining SQLite runners actually exercise. They were picked from a full Core run: every file with killed mutants, minus `ServiceConfiguration.cs` (DI registration, 605 survivors that say nothing) and the model-building helpers (`WarpStorageTypes`, `WarpModelGuard` and similar, which are hit only by `EnsureCreated`). It covers publishing, batch publishing, recurring jobs, dashboard stats and job-group queries, server commands and notification dispatch.

**Slice: 47.43%**, 566 mutants tested in **about 2 min** (2m06s and 1m49s on two runs) (MacBook, `concurrency` 4; expect longer on a 4-vCPU runner).

| File | Score | Killed | Survived | No coverage |
|---|---|---|---|---|
| `Services/ServerCommandService.cs` | 100.0% | 17 | 0 | 0 |
| `Notifications/EnqueueNotifyingSave.cs` | 100.0% | 4 | 0 | 0 |
| `Helper/JobHelper.cs` | 68.8% | 11 | 2 | 3 |
| `Services/MetricTiers.cs` | 66.7% | 14 | 6 | 1 |
| `Services/RecurringJobService.cs` | 55.9% | 19 | 15 | 0 |
| `Services/DashboardStatsService.cs` | 53.4% | 87 | 47 | 29 |
| `Notifications/NotificationDispatch.cs` | 51.2% | 22 | 12 | 9 |
| `Publisher.cs` | 47.7% | 42 | 20 | 26 |
| `Notifications/FinalizedParentsPayload.cs` | 43.6% | 24 | 12 | 19 |
| `Events/ServerTaskSignals.cs` | 42.6% | 26 | 15 | 20 |
| `RecurringJobName.cs` | 38.5% | 5 | 8 | 0 |
| `RecurringJobPublisher.cs` | 38.1% | 8 | 5 | 8 |
| `BatchPublisher.cs` | 36.7% | 33 | 32 | 25 |
| `Services/BucketKeyFilters.cs` | 33.3% | 7 | 14 | 0 |
| `Services/JobGroupQueryService.cs` | 30.6% | 22 | 37 | 13 |

**Whole projects** (same day, same machine):

| Config | Score | Killed | Survived | No coverage | Duration |
|---|---|---|---|---|---|
| Core (`stryker-config.json`) | 4.30% | 460 | 1061 | 9170 | 4m01s |
| Worker (`stryker-config.worker.json`) | 5.12% | 194 | 140 | 3471 | 1m58s |

Whole-project runs are cheap but their scores are not a useful signal: most mutants are NoCoverage on SQLite, and `ServiceConfiguration.cs` alone contributes 605 survivors. Use the slice, or a `mutate` glob, to judge test quality.

The 2026-04-17 baseline (Core 99.60%, Worker 51.53%) is **no longer comparable**. It predates the 3.0 server-context change and the provider-SQL rework, and the runner set has shrunk since (see below).

## Architecture

- **`Warp.Tests.Mutation/`**: a separate test project with only the SQLite fixture. No Testcontainers, no Docker.
- **`SqliteTestRunners.cs`**: a hand-curated list of `Warp.Tests` abstract bases, each run as a `_Sqlite` class on `SqliteFixture`.
- **`Fixtures/SkipOnSqliteAttribute.cs`**: skips named inherited tests of a runner whose base is mostly SQLite-compatible. The tests are named with `nameof(Base.Method)`, so a rename breaks the build instead of silently un-skipping a test.
- **`stryker-config.json`**: the Core config. It mutates `Warp.Core` and excludes entities, DTOs and interfaces.
- **`stryker-config.worker.json`**: the Worker config. It mutates `Warp.Worker` and has lower thresholds.
- **`stryker.slnx`**: a mini solution for Stryker that excludes `Warp.Tests`, which would otherwise start Docker containers. It declares its only solution platform as `AnyCPU` (no space). Stryker 5.2 passes the solution platform unchanged to its Buildalyzer analysis. With the default `Any CPU`, Warp.Worker then resolves Warp.Core's reference assembly at `obj/Any CPU/...`, which the real build never writes, and the Worker config dies with `FileNotFoundException`. With `solution` set, Stryker 5.1+ refuses `test-projects` ("Test projects cannot be specified when running Stryker in solution context"). The test project is found through the solution.
- **`SqliteFixture`**: in-memory SQLite with `schema: null` (SQLite has no schema support).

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

As a result, `JobCommandService`, `StaleJobRecovery`, `MessageRouter` and the worker execute path (`WarpWorkerService`, the dispatcher, the retry and concurrency pipelines) are now mostly **NoCoverage** under Stryker. A whole-project score is therefore dominated by code the SQLite runners cannot reach, and the Worker config in particular measures little. Those paths are covered by the PostgreSQL and SQL Server suites in `Warp.Tests`.

## Adding tests for new code

When a new abstract base in `Warp.Tests` is SQLite-compatible (no worker claim, no row locks, no nested transactions), add one entry to `SqliteTestRunners.cs`:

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
- 5.1 supports `test-case-filter` with the MTP runner. Stryker applies it itself for xUnit v3. It is not used here: skips live in the test project so that `dotnet run` and Stryker agree.
- `language-version` is deprecated (use `LangVersion` in the csproj). `--diag` replaces `dev-mode`.

### Known limitations

- Provider SQL (claim, row locks) cannot run on SQLite. See [Dropped runners](#dropped-runners-2026-11-30).
- SQLite has no schema support, so `TestContext` uses `schema: null`.
- SQLite doesn't support nested transactions.
- The Stryker log shows several hundred `CompileError` mutants (for example around the `WarpMeterCollector` struct fields). Stryker's safe mode removes them, and they do not count toward the score.
- Kill the LSP (`csharp-ls`) before running if the IDE has the worktree open, because it locks `SourceGenerator.dll`.

## Troubleshooting

### "SourceGenerator.dll is locked"
```bash
taskkill //F //PID $(tasklist | grep csharp-ls | awk '{print $2}')
```

### "Test projects cannot be specified when running Stryker in solution context"
Remove `test-projects` from the config. With `solution` set, Stryker 5.1+ finds the test project through `stryker.slnx`.

### Worker run fails with "Could not find file .../obj/Any CPU/Debug/net10.0/ref/Warp.Core.dll"
`stryker.slnx` lost its `<Platform Name="AnyCPU" />` (see Architecture). The "simulated build failed ... Stryker may fail later" warnings for Warp.Worker and the test project are expected and harmless.

### Stryker picks up Warp.Tests (Docker containers)
The `stryker.slnx` mini solution excludes `Warp.Tests`. Make sure the config has `"solution": "stryker.slnx"`.
