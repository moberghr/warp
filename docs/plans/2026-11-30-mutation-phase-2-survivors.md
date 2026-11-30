# Plan: mutation testing phase 2 — surviving mutants to pin

- **Source:** the phase-1 re-baseline (branch `test/mutation-baseline`): Stryker.NET 5.2.0, `src/tests/Warp.Tests.Mutation/run-stryker.sh` over the CI slice, run locally on 2026-11-30. The SQLite runners and the 2,506 `Category=NoDb` tests of `Warp.Tests` both ran, with the ignore policy and the equivalent-mutant marks in place. See `src/tests/Warp.Tests.Mutation/STRYKER.md`.
- **Slice score:** 60.29% (416 killed, 201 survived, 73 no coverage). It was 47.15% on main.
- **Goal of phase 2:** write tests that kill these mutants, or show that one is equivalent and mark it (STRYKER.md, "Equivalent mutants"). Do not raise scores any other way: no new `ignore-methods` entries and no disable comments without a proof.

## Result (2026-11-30)

**Slice: 60.29% → 98.40%** (678 killed, 7 survived, 4 no coverage, 689 scored; 12m05s locally). Ten of the 15 files are at 100%. The per-file table, the 11 mutants left and the reason for each are in `src/tests/Warp.Tests.Mutation/STRYKER.md` ("Phase 2").

- **`Helper/JobHelper.cs:72`:** neither a timing-dependent test nor a coverage misattribution. The `<` mutant survived on main too. The line has two "Equality mutation" mutants, and the phase-1 comparison, keyed on file, line and mutator name, crossed them. It survived because every publish test used the default schedule time, which is exactly `now`. `JobHelperTests` kills it.
- **New equivalent marks (3):** the logger lookup in `MarkStaged` (`Publisher.cs`, `BatchPublisher.cs`) and the awaited-child `continue` in `NotificationDispatch.CapturePending`. Proofs in STRYKER.md.
- **The unsaved-outbox conditions:** the plan's reason for them being non-equivalent (a disposed `ChangeTracker`) does not hold, because `Dispose` swallows that exception. They are still not equivalent: `WarpConfiguration` is mutable, and turning `WarnOnUnsavedStagedJobs` off after staging must silence the warning. `UnsavedOutboxWarningTests` pins that.
- **Bugs found, not fixed** (each holds a mutant open):
  1. 6-part (seconds) cron expressions pass validation and are documented, but `AddOrUpdateRecurringJob` and `RecurringJobScheduler` parse them without `CronFormat.IncludeSeconds`, so registering one throws `CronFormatException`.
  2. `GetStatsHistory` does not clamp `hours` (unlike `GetCountersHistory`): `GET {prefix}/api/stats/history?hours=2147483647` throws `ArgumentOutOfRangeException`.
  3. `DashboardStatistics.Pending` counts every job with `ScheduleTime < now`, in any state (completed and failed included). Nothing in the dashboard reads it.

The list below is the phase-2 starting point, kept as it was.

## Read this first

- **Contracts to pin, not to ignore.** Many survivors are values other code or operators read:
  - telemetry tag names (`WarpTelemetry.JobsEnqueued.Add(..., ("queue", ...), ...)`, `producerSpan.SetTag(...)`);
  - `JobLog` `EventType` / `Level` / `Message` (`"Created"`, `"Information"`, `Job created in queue "..."`);
  - lock names (`warp:recurring:{name}`) and counter-key / LIKE patterns (`stats:succeeded:`, `%:pcth:%`, `BucketKeyFilters`).

  A test asserting the exact value kills each one. A NoDb test with a `MeterListener` / `ActivityListener` covers the telemetry.
- **Known equivalents (leave them; they cannot be marked without hiding a killed mutant):**
  - `Notifications/FinalizedParentsPayload.cs:106`, `separator < 0` → `<= 0`;
  - `Notifications/FinalizedParentsPayload.cs:107`, `separator < 0` → `<= 0`.

  STRYKER.md explains why both are equivalent.
- **Investigate first:** `Helper/JobHelper.cs:72` (`scheduleTime > now` → `<`). Two SQLite-runner tests killed it on main (CI run 46385689844), and it survived every run here. Find out whether the killing tests depend on timing, or whether the MTP runner's per-test coverage misattributed them, before writing a new test for it.
- **Unsaved-outbox warning** (`Publisher` / `BatchPublisher` `MarkStaged`, `WarnIfUnsavedStagedJobs`): the logger call itself is ignored, but the conditions around it are not, and a test that captures the warning kills them. They are not equivalent, because the `!_staged` / `HandlerFailed` checks guard `_context.ChangeTracker`, which can be disposed.
- **Rules apply as usual:** NoDb where possible (it runs under Stryker); DB behaviour goes through `[GenerateDatabaseTests]` on both providers (§4.2). Stryker only sees the SQLite-compatible part of DB tests, so prefer NoDb for logic.
- **Re-run** with `./run-stryker.sh --break-at 0 -m "<file glob>"`, about 7 minutes for one file.

## Mutator kinds left in the slice

| Status | Mutator | Count |
|---|---|---|
| Survived | String | 55 |
| Survived | Equality | 38 |
| Survived | Statement | 24 |
| No coverage | Statement | 24 |
| No coverage | Equality | 23 |
| Survived | Logical | 16 |
| Survived | Block removal | 9 |
| Survived | Object initializer | 9 |
| Survived | Conditional (false) / (true) | 7 / 6 |
| Survived | LINQ `OrderBy` ↔ `OrderByDescending`, `ThenBy` ↔ `ThenByDescending` | 15 |
| Survived | LINQ `Sum` → `Max` | 4 |

## Per-file survivors (CI slice)

Lines are those of the source at the end of phase 1 (after the equivalent-mutant comments).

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

### `Services/DashboardStatsService.cs` (47 survived, 29 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 122 | survived | UnaryMinusExpression to UnaryPlusExpression mutation | `var droppedSince = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-24);` | `+24` |
| 164 | survived | Block removal mutation | `{` | `{}` |
| 170 | survived | Linq method mutation (ThenBy() to ThenByDescending()) | `var servers = await _context.Set<Server>()` | `_context.Set<Server>()             .OrderBy(s => s` |
| 175 | survived | Linq method mutation (ThenBy() to ThenByDescending()) | `var workers = await _context.Set<Worker>()` | `_context.Set<Worker>()             .Include(w => w` |
| 175 | survived | Linq method mutation (OrderBy() to OrderByDescending()) | `var workers = await _context.Set<Worker>()` | `_context.Set<Worker>()             .Include(w => w` |
| 182 | survived | Equality mutation | `.Where(x => x.CurrentState == State.Processing)` | `x.CurrentState != State.Processing` |
| 183 | survived | Equality mutation | `.Where(x => x.CurrentWorkerId != null)` | `x.CurrentWorkerId == null` |
| 212 | survived | Object initializer mutation | `return new WorkerModel` | `new WorkerModel {}` |
| 239 | survived | Linq method mutation (ThenBy() to ThenByDescending()) | `var workers = await _context.Set<Worker>()` | `_context.Set<Worker>()             .Include(w => w` |
| 239 | survived | Linq method mutation (OrderBy() to OrderByDescending()) | `var workers = await _context.Set<Worker>()` | `_context.Set<Worker>()             .Include(w => w` |
| 247 | survived | Logical mutation | `.Where(x => x.CurrentState == State.Processing && x.CurrentWorkerId != null)` | `x.CurrentState == State.Processing \|\| x.CurrentW` |
| 247 | survived | Equality mutation | `.Where(x => x.CurrentState == State.Processing && x.CurrentWorkerId != null)` | `x.CurrentState != State.Processing` |
| 247 | survived | Equality mutation | `.Where(x => x.CurrentState == State.Processing && x.CurrentWorkerId != null)` | `x.CurrentWorkerId == null` |
| 305 | survived | Boolean mutation | `ClusterWide = true,` | `false` |
| 308 | survived | Conditional (true) mutation | `RunningOn = x.LeaseUntil > now ? x.ClaimedBy : null,` | `(true?x.ClaimedBy :null)` |
| 308 | survived | Conditional (false) mutation | `RunningOn = x.LeaseUntil > now ? x.ClaimedBy : null,` | `(false?x.ClaimedBy :null)` |
| 308 | survived | Equality mutation | `RunningOn = x.LeaseUntil > now ? x.ClaimedBy : null,` | `x.LeaseUntil < now` |
| 308 | survived | Equality mutation | `RunningOn = x.LeaseUntil > now ? x.ClaimedBy : null,` | `x.LeaseUntil >= now` |
| 323 | survived | Linq method mutation (OrderByDescending() to OrderBy()) | `return await query` | `query             .OrderBy` |
| 328 | survived | String mutation | `TaskName = x.TaskName ?? "Server",` | `""` |
| 342 | survived | String mutation | `.Where(x => x.Key.StartsWith("stats:succeeded:") \|\| x.Key.StartsWith("stats:failed:"))` | `""` |
| 342 | survived | String mutation | `.Where(x => x.Key.StartsWith("stats:succeeded:") \|\| x.Key.StartsWith("stats:failed:"))` | `""` |
| 347 | survived | Logical mutation | `.Where(x => x.Key.StartsWith("stats:succeeded:") \|\| x.Key.StartsWith("stats:failed:"))` | `x.Key.StartsWith("stats:succeeded:") && x.Key.Star` |
| 347 | survived | String mutation | `.Where(x => x.Key.StartsWith("stats:succeeded:") \|\| x.Key.StartsWith("stats:failed:"))` | `""` |
| 347 | survived | String mutation | `.Where(x => x.Key.StartsWith("stats:succeeded:") \|\| x.Key.StartsWith("stats:failed:"))` | `""` |
| 349 | survived | Linq method mutation (Sum() to Max()) | `.Select(g => new { Key = g.Key, Value = (long)g.Sum(c => c.Value) })` | `g.Max` |
| 353 | survived | Linq method mutation (Concat() to Except()) | `var hourlyStats = aggregated.Concat(pending)` | `aggregated.Except` |
| 355 | survived | Linq method mutation (Sum() to Max()) | `.Select(g => new { Key = g.Key, Value = g.Sum(x => x.Value) })` | `g.Max` |
| 367 | no cov | Statement mutation | `continue;` | `;` |
| 371 | survived | Equality mutation | `if (hour < since)` | `hour <= since` |
| 373 | no cov | Statement mutation | `continue;` | `;` |
| 378 | survived | Object initializer mutation | `point = new StatsHistoryPoint { Hour = hour };` | `new StatsHistoryPoint {}` |
| 383 | survived | String mutation | `if (baseKey.EndsWith(":succeeded", StringComparison.Ordinal))` | `""` |
| 387 | no cov | Negate expression | `else if (baseKey.EndsWith(":failed", StringComparison.Ordinal))` | `!(baseKey.EndsWith(":failed", StringComparison.Ord` |
| 387 | no cov | String mutation | `else if (baseKey.EndsWith(":failed", StringComparison.Ordinal))` | `""` |
| 389 | no cov | AddAssignmentExpression to SubtractAssignmentExpression mutation | `point.Failed += stat.Value;` | `point.Failed -= stat.Value` |
| 393 | survived | Linq method mutation (OrderBy() to OrderByDescending()) | `return [.. points.Values.OrderBy(p => p.Hour)];` | `points.Values.OrderByDescending` |
| 415 | survived | String mutation | `var prefix = DroppedRecordKeys.Base(pipeline) + ":";` | `""` |
| 425 | survived | Linq method mutation (Sum() to Max()) | `.Select(g => new { Key = g.Key, Value = g.Sum(c => c.Value) })` | `g.Max` |
| 431 | no cov | Logical mutation | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `MetricTiers.TryClassifyKey(row.Key, out _, out _, ` |
| 431 | no cov | Negate expression | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `!(MetricTiers.TryClassifyKey(row.Key, out _, out _` |
| 431 | no cov | Equality mutation | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `bucketStart < since` |
| 431 | no cov | Equality mutation | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `bucketStart > since` |
| 433 | no cov | AddAssignmentExpression to SubtractAssignmentExpression mutation | `total += row.Value;` | `total -= row.Value` |
| 439 | no cov | Logical mutation | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `MetricTiers.TryClassifyKey(row.Key, out _, out _, ` |
| 439 | no cov | Negate expression | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `!(MetricTiers.TryClassifyKey(row.Key, out _, out _` |
| 439 | no cov | Equality mutation | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `bucketStart < since` |
| 439 | no cov | Equality mutation | `if (MetricTiers.TryClassifyKey(row.Key, out _, out _, out var bucketStart) && bucketStart ` | `bucketStart > since` |
| 441 | no cov | AddAssignmentExpression to SubtractAssignmentExpression mutation | `total += row.Value;` | `total -= row.Value` |
| 509 | survived | String mutation | `.Where(x => !EF.Functions.Like(x.Key, "%:pcth:%"))` | `""` |
| 514 | survived | String mutation | `.Where(x => !EF.Functions.Like(x.Key, "%:pcth:%"))` | `""` |
| 516 | survived | Linq method mutation (Sum() to Max()) | `.Select(g => new { Key = g.Key, Value = (long)g.Sum(c => c.Value) })` | `g.Max` |
| 526 | survived | Logical mutation | `if (!TryParseHourlyKey(row.Key, out var baseKey, out var hour)` | `!TryParseHourlyKey(row.Key, out var baseKey, out v` |
| 526 | survived | Logical mutation | `if (!TryParseHourlyKey(row.Key, out var baseKey, out var hour)` | `!TryParseHourlyKey(row.Key, out var baseKey, out v` |
| 527 | survived | Equality mutation | `\|\| hour < since` | `hour <= since` |
| 531 | no cov | Statement mutation | `continue;` | `;` |
| 540 | survived | Linq method mutation (ThenBy() to ThenByDescending()) | `.. buckets` | `buckets                 .Select(kv => new CounterH` |
| 540 | survived | Linq method mutation (OrderBy() to OrderByDescending()) | `.. buckets` | `buckets                 .Select(kv => new CounterH` |
| 564 | survived | Equality mutation | `.Where(x => x.ScheduleTime < now)` | `x.ScheduleTime > now` |
| 564 | survived | Equality mutation | `.Where(x => x.ScheduleTime < now)` | `x.ScheduleTime <= now` |
| 571 | survived | Equality mutation | `.Where(x => x.CurrentState == State.Scheduled)` | `x.CurrentState != State.Scheduled` |
| 580 | survived | Equality mutation | `if (state == State.Enqueued)` | `state != State.Enqueued` |
| 583 | survived | Equality mutation | `query = query.Where(x => x.ScheduleTime <= now);` | `x.ScheduleTime < now` |
| 596 | no cov | Equality mutation | `.Where(w => w.Id == workerId)` | `w.Id != workerId` |
| 599 | no cov | Equality mutation | `if (worker == null)` | `worker != null` |
| 600 | no cov | Block removal mutation | `{` | `{}` |
| 605 | no cov | Equality mutation | `.Where(s => s.Id == worker.ServerId)` | `s.Id != worker.ServerId` |
| 609 | no cov | Equality mutation | `.Where(j => j.CurrentWorkerId == workerId)` | `j.CurrentWorkerId != workerId` |
| 613 | no cov | Object initializer mutation | `return new WorkerDetailModel` | `new WorkerDetailModel {}` |
| 626 | no cov | Null coalescing mutation (remove left) | `ServerName = server?.ServerName ?? "Unknown",` | `"Unknown"` |
| 626 | no cov | String mutation | `ServerName = server?.ServerName ?? "Unknown",` | `""` |
| 640 | no cov | Linq method mutation (ThenByDescending() to ThenBy()) | `var page = await _context.Set<JobLog>()` | `_context.Set<JobLog>()             .Where(x => x.W` |
| 640 | no cov | Linq method mutation (OrderByDescending() to OrderBy()) | `var page = await _context.Set<JobLog>()` | `_context.Set<JobLog>()             .Where(x => x.W` |
| 641 | no cov | Equality mutation | `.Where(x => x.WorkerId == workerId)` | `x.WorkerId != workerId` |
| 645 | no cov | Object initializer mutation | `new WorkerJobLogModel` | `new WorkerJobLogModel {}` |
| 673 | no cov | Block removal mutation | `{` | `{}` |

### `Services/JobGroupQueryService.cs` (37 survived, 13 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 41 | survived | Equality mutation | `if (kind == JobKind.Batch)` | `kind != JobKind.Batch` |
| 45 | survived | String mutation | `"processing" => query.Where(x => x.CurrentState == State.Processing),` | `""` |
| 45 | no cov | Equality mutation | `"processing" => query.Where(x => x.CurrentState == State.Processing),` | `x.CurrentState != State.Processing` |
| 46 | survived | String mutation | `"awaiting" => query.Where(x => x.CurrentState == State.Awaiting),` | `""` |
| 46 | no cov | Equality mutation | `"awaiting" => query.Where(x => x.CurrentState == State.Awaiting),` | `x.CurrentState != State.Awaiting` |
| 47 | survived | String mutation | `"completed" => query.Where(x => x.CurrentState == State.Completed),` | `""` |
| 47 | no cov | Equality mutation | `"completed" => query.Where(x => x.CurrentState == State.Completed),` | `x.CurrentState != State.Completed` |
| 48 | survived | String mutation | `"failed" => query.Where(x => x.CurrentState == State.Failed),` | `""` |
| 48 | no cov | Equality mutation | `"failed" => query.Where(x => x.CurrentState == State.Failed),` | `x.CurrentState != State.Failed` |
| 49 | survived | String mutation | `"deleted" => query.Where(x => x.CurrentState == State.Deleted),` | `""` |
| 49 | no cov | Equality mutation | `"deleted" => query.Where(x => x.CurrentState == State.Deleted),` | `x.CurrentState != State.Deleted` |
| 57 | survived | String mutation | `"enqueued" => query.Where(x => x.CurrentState == State.Enqueued),` | `""` |
| 57 | no cov | Equality mutation | `"enqueued" => query.Where(x => x.CurrentState == State.Enqueued),` | `x.CurrentState != State.Enqueued` |
| 58 | survived | String mutation | `"processing" => query.Where(x => x.CurrentState == State.Processing),` | `""` |
| 58 | no cov | Equality mutation | `"processing" => query.Where(x => x.CurrentState == State.Processing),` | `x.CurrentState != State.Processing` |
| 59 | survived | Equality mutation | `"completed" => query.Where(x => x.CurrentState == State.Completed),` | `x.CurrentState != State.Completed` |
| 60 | survived | String mutation | `"failed" => query.Where(x => x.CurrentState == State.Failed),` | `""` |
| 60 | no cov | Equality mutation | `"failed" => query.Where(x => x.CurrentState == State.Failed),` | `x.CurrentState != State.Failed` |
| 65 | survived | Linq method mutation (OrderByDescending() to OrderBy()) | `return await query` | `query             .OrderBy` |
| 67 | survived | Object initializer mutation | `.Select(x => new JobGroupModel` | `new JobGroupModel {}` |
| 78 | survived | Equality mutation | `TotalJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job),` | `c.Kind != JobKind.Job` |
| 79 | survived | Logical mutation | `CompletedJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job && c.CurrentState == State.Co` | `c.Kind == JobKind.Job \|\| c.CurrentState == State` |
| 79 | survived | Equality mutation | `CompletedJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job && c.CurrentState == State.Co` | `c.Kind != JobKind.Job` |
| 79 | survived | Equality mutation | `CompletedJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job && c.CurrentState == State.Co` | `c.CurrentState != State.Completed` |
| 80 | survived | Logical mutation | `FailedJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job && c.CurrentState == State.Faile` | `c.Kind == JobKind.Job \|\| c.CurrentState == State` |
| 80 | survived | Equality mutation | `FailedJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job && c.CurrentState == State.Faile` | `c.Kind != JobKind.Job` |
| 80 | survived | Equality mutation | `FailedJobs = x.ChildJobs.Count(c => c.Kind == JobKind.Job && c.CurrentState == State.Faile` | `c.CurrentState != State.Failed` |
| 88 | survived | Logical mutation | `.Where(x => x.Id == id && (x.Kind == JobKind.Message \|\| x.Kind == JobKind.Batch))` | `x.Id == id \|\| (x.Kind == JobKind.Message \|\| x.` |
| 89 | survived | Object initializer mutation | `.Select(x => new JobGroupDetailModel` | `new JobGroupDetailModel {}` |
| 101 | survived | Conditional (true) mutation | `ParentJobKind = x.ParentJob != null ? x.ParentJob.Kind : null,` | `(true?x.ParentJob.Kind :null)` |
| 101 | survived | Conditional (false) mutation | `ParentJobKind = x.ParentJob != null ? x.ParentJob.Kind : null,` | `(false?x.ParentJob.Kind :null)` |
| 101 | survived | Equality mutation | `ParentJobKind = x.ParentJob != null ? x.ParentJob.Kind : null,` | `x.ParentJob == null` |
| 112 | survived | Logical mutation | `.Where(x => x.ParentJobId == id && x.Kind == JobKind.Job)` | `x.ParentJobId == id \|\| x.Kind == JobKind.Job` |
| 119 | survived | Linq method mutation (OrderBy() to OrderByDescending()) | `jobGroup.Logs = await _context.Set<JobLog>()` | `_context.Set<JobLog>()             .Where(x => x.J` |
| 142 | survived | Linq method mutation (OrderBy() to OrderByDescending()) | `jobGroup.Continuations = await continuations` | `continuations             .OrderByDescending` |
| 145 | survived | Object initializer mutation | `.Select(x => new ContinuationInfo` | `new ContinuationInfo {}` |
| 161 | survived | Logical mutation | `.Where(x => x.ParentJobId == id && x.Kind == JobKind.Job);` | `x.ParentJobId == id \|\| x.Kind == JobKind.Job` |
| 165 | survived | String mutation | `"awaiting" => query.Where(x => x.CurrentState == State.Awaiting),` | `""` |
| 165 | no cov | Equality mutation | `"awaiting" => query.Where(x => x.CurrentState == State.Awaiting),` | `x.CurrentState != State.Awaiting` |
| 166 | survived | String mutation | `"enqueued" => query.Where(x => x.CurrentState == State.Enqueued),` | `""` |
| 166 | no cov | Equality mutation | `"enqueued" => query.Where(x => x.CurrentState == State.Enqueued),` | `x.CurrentState != State.Enqueued` |
| 167 | survived | String mutation | `"processing" => query.Where(x => x.CurrentState == State.Processing),` | `""` |
| 167 | no cov | Equality mutation | `"processing" => query.Where(x => x.CurrentState == State.Processing),` | `x.CurrentState != State.Processing` |
| 168 | survived | String mutation | `"completed" => query.Where(x => x.CurrentState == State.Completed),` | `""` |
| 168 | no cov | Equality mutation | `"completed" => query.Where(x => x.CurrentState == State.Completed),` | `x.CurrentState != State.Completed` |
| 169 | survived | String mutation | `"failed" => query.Where(x => x.CurrentState == State.Failed),` | `""` |
| 169 | no cov | Equality mutation | `"failed" => query.Where(x => x.CurrentState == State.Failed),` | `x.CurrentState != State.Failed` |
| 173 | survived | Linq method mutation (OrderByDescending() to OrderBy()) | `return await query` | `query             .OrderBy` |
| 175 | survived | Object initializer mutation | `.Select(x => new JobModel` | `new JobModel {}` |
| 192 | survived | Logical mutation | `.Where(x => x.ParentJobId == id && x.Kind == JobKind.Job)` | `x.ParentJobId == id \|\| x.Kind == JobKind.Job` |

### `BatchPublisher.cs` (31 survived, 10 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 48 | survived | Statement mutation | `WarpModelGuard.EnsureWarpModelApplied(context);` | `;` |
| 49 | survived | Statement mutation | `WarpModelGuard.EnsureWarpStorageContractOnce(context);` | `;` |
| 74 | survived | Logical mutation | `if (batchJobMessages == null \|\| batchJobMessages.Count == 0)` | `batchJobMessages == null && batchJobMessages.Count` |
| 83 | survived | Null coalescing mutation (remove left) | `var resolvedQueue = queue ?? _warpConfiguration.DefaultQueue ?? "default";` | `"default"` |
| 83 | no cov | String mutation | `var resolvedQueue = queue ?? _warpConfiguration.DefaultQueue ?? "default";` | `""` |
| 92 | survived | Conditional (false) mutation | `CurrentState = parentId != null ? State.Awaiting : State.Processing,` | `(false?State.Awaiting :State.Processing)` |
| 102 | survived | Conditional (true) mutation | `var serializedMetadata = metadata.Count > 0 ? JsonSerializer.Serialize(metadata) : null;` | `(true?JsonSerializer.Serialize(metadata) :null)` |
| 102 | survived | Equality mutation | `var serializedMetadata = metadata.Count > 0 ? JsonSerializer.Serialize(metadata) : null;` | `metadata.Count >= 0` |
| 112 | no cov | Block removal mutation | `{` | `{}` |
| 121 | survived | Null coalescing mutation (left to right) | `traceId = trackedParent?.Entity.TraceId` | `await _context.Set<Job>()                     .Whe` |
| 135 | survived | Equality mutation | `if (traceId == null && callerTraceId is { } batchActivityTrace)` | `traceId != null` |
| 136 | survived | Block removal mutation | `{` | `{}` |
| 153 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingMessageId, batchJob.Id.ToString());` | `;` |
| 154 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingConversationId, batchJob.TraceId.ToSt` | `;` |
| 155 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingBatchMessageCount, batchChildJobs.Cou` | `;` |
| 156 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobKind, JobKind.Batch.ToString());` | `;` |
| 157 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobType, WarpTelemetry.GetShortTypeName(ba` | `;` |
| 170 | survived | Object initializer mutation | `logs.Add(new JobLog` | `new JobLog {}` |
| 173 | survived | String mutation | `EventType = "Created",` | `""` |
| 174 | survived | String mutation | `Level = "Information",` | `""` |
| 176 | survived | String mutation | `Message = $"Job created in queue \"{job.Queue}\"",` | `$""` |
| 180 | survived | Object initializer mutation | `logs.Add(new JobLog` | `new JobLog {}` |
| 183 | survived | String mutation | `EventType = "Created",` | `""` |
| 184 | survived | String mutation | `Level = "Information",` | `""` |
| 186 | survived | String mutation | `Message = $"Batch job created in queue \"{batchJob.Queue}\"",` | `$""` |
| 189 | survived | Statement mutation | `WarpTelemetry.JobsEnqueued.Add(batchChildJobs.Count, new KeyValuePair<string, object?>("qu` | `;` |
| 189 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(batchChildJobs.Count, new KeyValuePair<string, object?>("qu` | `""` |
| 189 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(batchChildJobs.Count, new KeyValuePair<string, object?>("qu` | `""` |
| 189 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(batchChildJobs.Count, new KeyValuePair<string, object?>("qu` | `""` |
| 190 | survived | Statement mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", batchJob.Queu` | `;` |
| 190 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", batchJob.Queu` | `""` |
| 190 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", batchJob.Queu` | `""` |
| 190 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", batchJob.Queu` | `""` |
| 194 | survived | Statement mutation | `_context.Set<JobLog>().AddRange(logs);` | `;` |
| 202 | no cov | Statement mutation | `await EnqueueNotifyingSave.SaveChangesAsync(_context, _signals, _notificationTransport, ca` | `;` |
| 267 | survived | CoalesceAssignmentExpression to SimpleAssignmentExpression mutation | `_unsavedWarningLogger ??= _serviceProvider.GetService<ILogger<BatchPublisher<TContext>>>()` | `_unsavedWarningLogger = _serviceProvider.GetServic` |
| 273 | survived | Logical mutation | `if (!_warpConfiguration.WarnOnUnsavedStagedJobs \|\| !_staged)` | `!_warpConfiguration.WarnOnUnsavedStagedJobs && !_s` |
| 275 | survived | Statement mutation | `return;` | `;` |
| 279 | survived | Boolean mutation | `if (JobExecutionContext.Current is { HandlerFailed: true })` | `false` |
| 281 | no cov | Statement mutation | `return;` | `;` |
| 289 | no cov | Statement mutation | `return;` | `;` |

### `Publisher.cs` (18 survived, 10 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 108 | survived | Statement mutation | `WarpModelGuard.EnsureWarpModelApplied(context);` | `;` |
| 109 | survived | Statement mutation | `WarpModelGuard.EnsureWarpStorageContractOnce(context);` | `;` |
| 182 | survived | Block removal mutation | `{` | `{}` |
| 197 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingMessageId, msg.Id.ToString());` | `;` |
| 198 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingConversationId, msg.TraceId.ToString(` | `;` |
| 199 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobKind, JobKind.Message.ToString());` | `;` |
| 200 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobType, WarpTelemetry.GetShortTypeName(ms` | `;` |
| 203 | survived | Statement mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", msg.Queue), n` | `;` |
| 203 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", msg.Queue), n` | `""` |
| 203 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", msg.Queue), n` | `""` |
| 203 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", msg.Queue), n` | `""` |
| 297 | survived | Block removal mutation | `{` | `{}` |
| 312 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingMessageId, newJob.Id.ToString());` | `;` |
| 313 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.MessagingConversationId, newJob.TraceId.ToStri` | `;` |
| 314 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobKind, JobKind.Job.ToString());` | `;` |
| 315 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobType, WarpTelemetry.GetShortTypeName(ne` | `;` |
| 316 | no cov | Statement mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobScheduled, scheduleTime != null);` | `;` |
| 316 | no cov | Equality mutation | `producerSpan.SetTag(WarpTelemetryAttributes.WarpJobScheduled, scheduleTime != null);` | `scheduleTime == null` |
| 319 | survived | Statement mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", newJob.Queue)` | `;` |
| 319 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", newJob.Queue)` | `""` |
| 319 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", newJob.Queue)` | `""` |
| 319 | survived | String mutation | `WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", newJob.Queue)` | `""` |
| 326 | survived | String mutation | `Level = "Information",` | `""` |
| 328 | survived | String mutation | `Message = $"Job created in queue \"{newJob.Queue}\"",` | `$""` |
| 330 | survived | Statement mutation | `MarkStaged();` | `;` |
| 417 | survived | CoalesceAssignmentExpression to SimpleAssignmentExpression mutation | `_unsavedWarningLogger ??= _serviceProvider.GetService<ILogger<Publisher<TContext>>>();` | `_unsavedWarningLogger = _serviceProvider.GetServic` |
| 423 | survived | Logical mutation | `if (!_configuration.WarnOnUnsavedStagedJobs \|\| !_staged)` | `!_configuration.WarnOnUnsavedStagedJobs && !_stage` |
| 425 | survived | Statement mutation | `return;` | `;` |

### `Notifications/NotificationDispatch.cs` (17 survived, 2 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 32 | survived | Boolean mutation | `var sawMessage = false;` | `true` |
| 39 | survived | Logical mutation | `if (entry.State == EntityState.Added && entry.Entity.CurrentState == State.Awaiting && ent` | `entry.State == EntityState.Added \|\| entry.Entity` |
| 41 | survived | CoalesceAssignmentExpression to SimpleAssignmentExpression mutation | `awaitedParents ??= [];` | `awaitedParents = []` |
| 44 | survived | Statement mutation | `continue;` | `;` |
| 49 | no cov | Statement mutation | `continue;` | `;` |
| 55 | survived | CoalesceAssignmentExpression to SimpleAssignmentExpression mutation | `seenQueues ??= new HashSet<string>(StringComparer.Ordinal);` | `seenQueues = new HashSet<string>(StringComparer.Or` |
| 56 | survived | Conditional (true) mutation | `var queue = string.IsNullOrEmpty(job.Queue) ? "default" : job.Queue;` | `(true?"default" :job.Queue)` |
| 56 | survived | Conditional (false) mutation | `var queue = string.IsNullOrEmpty(job.Queue) ? "default" : job.Queue;` | `(false?"default" :job.Queue)` |
| 56 | survived | String mutation | `var queue = string.IsNullOrEmpty(job.Queue) ? "default" : job.Queue;` | `(job.Queue!=null)` |
| 56 | survived | String mutation | `var queue = string.IsNullOrEmpty(job.Queue) ? "default" : job.Queue;` | `(job.Queue!="")` |
| 56 | no cov | String mutation | `var queue = string.IsNullOrEmpty(job.Queue) ? "default" : job.Queue;` | `""` |
| 62 | survived | Logical mutation | `else if (job.Kind == JobKind.Message && !sawMessage)` | `job.Kind == JobKind.Message \|\| !sawMessage` |
| 62 | survived | Negate expression | `else if (job.Kind == JobKind.Message && !sawMessage)` | `!(job.Kind == JobKind.Message && !sawMessage)` |
| 62 | survived | Equality mutation | `else if (job.Kind == JobKind.Message && !sawMessage)` | `job.Kind != JobKind.Message` |
| 62 | survived | LogicalNotExpression to un-LogicalNotExpression mutation | `else if (job.Kind == JobKind.Message && !sawMessage)` | `sawMessage` |
| 64 | survived | Statement mutation | `result.Add(new Notification(NotificationKind.MessageEnqueued, null));` | `;` |
| 65 | survived | Boolean mutation | `sawMessage = true;` | `false` |
| 141 | survived | Statement mutation | `signals.SignalMessageEnqueued();` | `;` |
| 154 | survived | Logical mutation | `return entry.State == EntityState.Added` | `entry.State == EntityState.Added             \|\| ` |

### `Services/RecurringJobService.cs` (14 survived, 0 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 60 | survived | Linq method mutation (ThenBy() to ThenByDescending()) | `var page = await _context.Set<RecurringJob>()` | `_context.Set<RecurringJob>()             .OrderBy(` |
| 115 | survived | Block removal mutation | `{` | `{}` |
| 119 | survived | Linq method mutation (OrderByDescending() to OrderBy()) | `return await _context.Set<RecurringJobLog>()` | `_context.Set<RecurringJobLog>()             .Where` |
| 126 | survived | Equality mutation | `JobExists = l.Job != null,` | `l.Job == null` |
| 127 | survived | Conditional (true) mutation | `Type = l.Job != null ? l.Job.Type : null,` | `(true?l.Job.Type :null)` |
| 127 | survived | Conditional (false) mutation | `Type = l.Job != null ? l.Job.Type : null,` | `(false?l.Job.Type :null)` |
| 127 | survived | Equality mutation | `Type = l.Job != null ? l.Job.Type : null,` | `l.Job == null` |
| 128 | survived | Conditional (true) mutation | `CurrentState = l.Job != null ? l.Job.CurrentState : l.FinalState,` | `(true?l.Job.CurrentState :l.FinalState)` |
| 128 | survived | Conditional (false) mutation | `CurrentState = l.Job != null ? l.Job.CurrentState : l.FinalState,` | `(false?l.Job.CurrentState :l.FinalState)` |
| 128 | survived | Equality mutation | `CurrentState = l.Job != null ? l.Job.CurrentState : l.FinalState,` | `l.Job == null` |
| 151 | survived | Object initializer mutation | `await _context.Set<JobLog>().AddAsync(new JobLog` | `new JobLog {}` |
| 154 | survived | String mutation | `EventType = "Created",` | `""` |
| 156 | survived | String mutation | `Level = "Information",` | `""` |
| 157 | survived | String mutation | `Message = $"Job {job.Id} was created from recurring job {recurringJob.Id}",` | `$""` |

### `Services/BucketKeyFilters.cs` (11 survived, 0 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 30 | survived | String mutation | `"%:" + MetricTiers.FineMarker + ":____-__-__-__-__",` | `""` |
| 30 | survived | String mutation | `"%:" + MetricTiers.FineMarker + ":____-__-__-__-__",` | `""` |
| 31 | survived | String mutation | `"%:" + MetricTiers.HourlyMarker + ":____-__-__-__",` | `""` |
| 31 | survived | String mutation | `"%:" + MetricTiers.HourlyMarker + ":____-__-__-__",` | `""` |
| 42 | survived | Block removal mutation | `{` | `{}` |
| 75 | survived | Equality mutation | `if (days > maxDays)` | `days < maxDays` |
| 75 | survived | Equality mutation | `if (days > maxDays)` | `days >= maxDays` |
| 75 | survived | Negate expression | `if (days > maxDays)` | `!(days > maxDays)` |
| 76 | survived | Block removal mutation | `{` | `{}` |
| 88 | survived | String mutation | `"%:" + MetricTiers.DailyMarker + ":" + x,` | `""` |
| 88 | survived | String mutation | `"%:" + MetricTiers.DailyMarker + ":" + x,` | `""` |

### `RecurringJobPublisher.cs` (5 survived, 5 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 48 | survived | Statement mutation | `ValidateCronExpression(cron);` | `;` |
| 50 | survived | String mutation | `var handle = await _lockProvider.TryAcquireAsync($"warp:recurring:{jobName}", RecurringJob` | `$""` |
| 65 | no cov | Block removal mutation | `{` | `{}` |
| 95 | survived | Statement mutation | `ParseCronExpression(cronExpression);` | `;` |
| 99 | no cov | Statement mutation | `throw new ArgumentException(` | `;` |
| 108 | survived | Statement mutation | `ArgumentNullException.ThrowIfNull(cronExpression);` | `;` |
| 115 | no cov | OrAssignmentExpression to AndAssignmentExpression mutation | `format \|= CronFormat.IncludeSeconds;` | `format &= CronFormat.IncludeSeconds` |
| 115 | no cov | OrAssignmentExpression to ExclusiveOrAssignmentExpression mutation | `format \|= CronFormat.IncludeSeconds;` | `format ^= CronFormat.IncludeSeconds` |
| 119 | no cov | Statement mutation | `throw new CronFormatException(` | `;` |
| 123 | survived | Statement mutation | `CronExpression.Parse(cronExpression, format);` | `;` |

### `Events/ServerTaskSignals.cs` (7 survived, 1 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 149 | no cov | Boolean mutation | `_parentSweepRequested = true;` | `false` |
| 175 | survived | Equality mutation | `\|\| Stopwatch.GetElapsedTime(_lastParentSweep, now) >= every * SweepDueAfter;` | `Stopwatch.GetElapsedTime(_lastParentSweep, now) > ` |
| 200 | survived | OrAssignmentExpression to ExclusiveOrAssignmentExpression mutation | `_parentSweepRequested \|= sweep;` | `_parentSweepRequested ^= sweep` |
| 214 | survived | Statement mutation | `hints.Clear();` | `;` |
| 217 | survived | Statement mutation | `return;` | `;` |
| 343 | survived | Block removal mutation | `{` | `{}` |
| 352 | survived | Equality mutation | `if (_wake is null)` | `_wake is not null` |
| 359 | survived | Statement mutation | `_list.Remove(_wake);` | `;` |

### `Services/MetricTiers.cs` (5 survived, 1 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 95 | survived | Bitwise mutation | `return DateTime.TryParseExact(stamp, Format(resolved), CultureInfo.InvariantCulture, DateT` | `DateTimeStyles.AssumeUniversal & DateTimeStyles.Ad` |
| 108 | survived | Bitwise mutation | `=> DateTime.TryParseExact(stamp, HourlyFormat, CultureInfo.InvariantCulture, DateTimeStyle` | `DateTimeStyles.AssumeUniversal & DateTimeStyles.Ad` |
| 121 | survived | String mutation | `baseKey = string.Empty;` | `"Stryker was here!"` |
| 124 | survived | Equality mutation | `if (lastColon <= 0)` | `lastColon < 0` |
| 126 | no cov | Boolean mutation | `return false;` | `true` |
| 133 | survived | Equality mutation | `if (prevColon > 0 && TryParse(beforeStamp[(prevColon + 1)..], stamp, out tier, out bucketS` | `prevColon >= 0` |

### `Notifications/FinalizedParentsPayload.cs` (5 survived, 0 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 51 | survived | Statement mutation | `return;` | `;` |
| 91 | survived | Equality mutation | `while (p < parentList.Count \|\| s < settledList.Count);` | `p > parentList.Count` |
| 106 | survived | Equality mutation | `var parentsPart = separator < 0 ? payload : payload[..separator];` | `separator <= 0` |
| 107 | survived | Conditional (false) mutation | `var settledPart = separator < 0 ? None : payload[(separator + 1)..];` | `(false?None :payload[(separator + 1)..])` |
| 107 | survived | Equality mutation | `var settledPart = separator < 0 ? None : payload[(separator + 1)..];` | `separator <= 0` |

### `Helper/JobHelper.cs` (2 survived, 2 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 18 | no cov | String mutation | `var effectiveQueue = queue ?? "default";` | `""` |
| 21 | no cov | Statement mutation | `throw new ArgumentException(` | `;` |
| 72 | survived | Equality mutation | `if (scheduleTime > now)` | `scheduleTime < now` |
| 73 | survived | Block removal mutation | `{` | `{}` |

### `RecurringJobName.cs` (2 survived, 0 no coverage)

| Line | Status | Mutator | Code | Mutated to |
|---|---|---|---|---|
| 24 | survived | Statement mutation | `ArgumentNullException.ThrowIfNull(name);` | `;` |
| 37 | survived | Equality mutation | `if (normalized.Length > MaxNameLength)` | `normalized.Length >= MaxNameLength` |

## Outside the slice (whole-Core reference run)

The whole-Core run (47.10%, 48 min locally) shows which other files the NoDb tests now cover and where they leave survivors. The list below is the next slice candidates and phase-2 targets. That run was made before the equivalent-mutant marks. Its full report is not committed; re-run `./run-stryker.sh --break-at 0` (or with `-m` per file) to get the line lists.

Covered now, many survivors (killed ≥ 20, ranked by survivors):

| File | Score | Killed | Survived | No coverage |
|---|---|---|---|---|
| `ServiceConfiguration.cs` | 76.4% | 560 | 170 | 3 |
| `Services/TopologyGraphBuilder.cs` | 34.1% | 89 | 110 | 62 |
| `Services/MetricQueryService.cs` | 32.8% | 78 | 89 | 71 |
| `Services/DeployVerdictMath.cs` | 77.9% | 194 | 43 | 12 |
| `RateLimit/RateLimitPipelineBehavior.cs` | 25.7% | 39 | 39 | 74 |
| `Services/JobQueryService.cs` | 24.5% | 59 | 39 | 143 |
| `Services/TopologyPostProcess.cs` | 21.8% | 32 | 36 | 79 |
| `ErrorGrouping/ErrorFingerprint.cs` | 63.1% | 65 | 33 | 5 |
| `Services/JobCommandService.cs` | 25.4% | 65 | 33 | 158 |
| `Metrics/MetricFlusher.cs` | 18.4% | 35 | 29 | 126 |
| `Slo/SloValidation.cs` | 86.7% | 215 | 29 | 4 |
| `Services/JobStatsKeys.cs` | 67.0% | 75 | 27 | 10 |
| `ClientObservability/ClientEventKeys.cs` | 68.4% | 78 | 26 | 10 |
| `Metrics/MetricChartQuery.cs` | 86.1% | 204 | 25 | 8 |
| `Services/SloMath.cs` | 86.5% | 160 | 23 | 2 |
| `Adapters/AdapterCallScope.cs` | 73.5% | 61 | 22 | 0 |
| `Metrics/MetricCardinalityGuard.cs` | 78.4% | 87 | 22 | 2 |
| `Services/MetricBoardMath.cs` | 76.9% | 83 | 22 | 3 |
| `WarpStartupGate.cs` | 64.4% | 58 | 22 | 10 |
| `Metrics/MetricSeries.cs` | 80.6% | 104 | 19 | 6 |

`ServiceConfiguration.cs` stays out of the slice: its survivors are DI registration details that say little about behaviour. `JobCommandService`, `JobQueryService` and `RateLimitPipelineBehavior` are mostly reached through provider SQL, which Stryker cannot run (STRYKER.md, "Dropped runners").
