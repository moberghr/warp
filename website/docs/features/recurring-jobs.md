---
sidebar_position: 2
---

# Recurring Jobs

Recurring jobs execute on a cron schedule. Warp handles scheduling, deduplication, and execution history.

## Register a Recurring Job

```csharp
await recurringPublisher.AddOrUpdateRecurringJob(
    new CleanupSessions(),
    name: "session-cleanup",
    cron: "0 * * * *");  // Every hour
```

`AddOrUpdateRecurringJob` only registers (or updates) the definition — it does **not** create a job. The `RecurringJobScheduler` background task creates jobs when the cron time arrives.

:::info[Saves immediately]
`AddOrUpdateRecurringJob` acquires a distributed lock on the job name and calls `SaveChanges` internally. You do **not** need to call `SaveChanges` after this method. The lock prevents race conditions when multiple app instances register the same recurring job concurrently.
:::

:::note[`Failed to release Warp distributed lock`]
`AddOrUpdateRecurringJob` takes a session-scoped advisory lock on the job name (`warp:recurring:{name}`). Releasing a lock never throws: if the release fails, Warp logs a Warning, `Failed to release Warp distributed lock 'warp:recurring:{name}'. The guarded work already completed, so this is not propagated. …`, with the inner exception attached (`Attempted to release a lock that was not held` when the lock session was lost), and registration still succeeds. A repeated Warning usually means the connection is behind a pooler in transaction mode, where the lock gives no mutual exclusion at all — see [Connection Pooling](/docs/operations/connection-pooling).
:::

## How It Works

1. **Registration**: `AddOrUpdateRecurringJob` stores the cron expression, message payload, type and [options](#time-zone-and-an-end). Sets `NextExecution` to the next cron occurrence.
2. **Scheduling**: `RecurringJobScheduler` polls every 15 seconds. When `NextExecution <= now`, it creates a job with `ScheduleTime = now` (ready for immediate execution) and updates `NextExecution` to the next cron occurrence. An occurrence it finds too late does not run: see [After downtime](#after-downtime).
3. **One run at a time**: Before creating a new job, the scheduler checks every run of the definition. If one is still `Enqueued`, `Scheduled` (waiting for a delayed retry or a limit) or `Processing`, it waits — no second run. An occurrence held back longer than the on-time window is skipped (see [One run at a time](#one-run-at-a-time)).
4. **Execution**: The created job is a regular job. Workers pick it up, execute the handler, and it follows the normal lifecycle. Once the scheduler's transaction commits, it fires a `JobEnqueued` wake — the in-process signal that shortcuts an idle worker's polling backoff, plus the cross-process push notification when `UseDatabasePush()` is enabled — so a firing is claimed promptly instead of waiting out the backoff.

### Stages that depend on each other

Do not order dependent stages by spacing their cron times apart (import at 01:00, recalculate at 02:00): a slow
or failed stage lets the next one run on incomplete data. Register one recurring job that starts the first
stage and stage the rest as continuations, so each runs when the one before it has completed. See
[Batches and continuations](/docs/features/batches-and-continuations#stages-in-order).

## Execution History

Each firing, by the scheduler or by a [manual trigger](#manual-trigger), is logged in `RecurringJobLog`. The dashboard shows execution history on the recurring job detail page, and the **list** condenses it into the **Last Execution** and **Last Result** columns: when the most recent real run started and how it ended, carried on `RecurringJobModel` as `HasLastRun` / `LastRunAt` / `LastJobId` / `LastState` / `LastRunCleanedUp`. All of them describe one run, the newest firing that was not skipped, so the time, the result and the link can never belong to different runs. A skipped firing is not a run, so a disabled recurring job keeps showing its last actual execution rather than blanking out. The **Last Execution** timestamp links to that run's job, alongside the Last Result badge.

`RecurringJobModel.LastExecution` is a different thing: the scheduler's own record of the cron occurrence it last fired. A manual trigger does not move it, so use `LastRunAt` for "when did this last run".

The `RecurringJobLog` has a FK to `Job` with `SET NULL` cascade. When a job expires and is cleaned up, the log entry survives with `JobId = null`. Up to 100 entries per recurring job are retained: the newest ones, and always the last real run, even when a disabled recurring job has logged more than 100 skipped firings since.

### Outcomes outlive their jobs

`JobExpirationTimeout` defaults to **1 day**, so for anything less frequent than daily the job row is normally gone before the next firing. To keep the history meaningful, `ExpirationCleanup` **stamps the outcome onto `RecurringJobLog.FinalState` immediately before deleting the job** — both in the age-based sweep and in the count-based one (`MaxExpirableJobCount`). The dashboard then reads the live `Job.CurrentState` while the row exists and falls back to `FinalState` once it doesn't, rendering e.g. **`Completed` (cleaned up)**: the result is shown, but it is not a link, because there is no job detail page left to open.

The stamp happens at cleanup time rather than at finalization deliberately — recording it when the job finishes would put a lookup on the worker's hot path.

This also un-hides a case the old bare "Cleaned up" label conflated with success: **failed jobs never auto-expire**, so anything swept was either `Completed` or `Deleted` — and a `Deleted` recurring run (a skip-mode concurrency or rate-limit refusal, or a graceful cancellation) used to be indistinguishable from a clean success.

Four states are distinguishable on the list:

| Last Result | Meaning |
|---|---|
| `—` | `HasLastRun = false` — the definition has never actually fired |
| badge, linked | the job row is still there; click through to its detail page |
| badge + `(cleaned up)` | the job row was swept, but its outcome was preserved |
| `Cleaned up` | swept before 6.1, when outcomes were not yet preserved — unrecoverable |

`FinalState` is one nullable column, so the upgrade is additive: run your usual `dotnet ef migrations add` / `database update` (added in **6.1**). Runs swept before the upgrade keep reading as the bare `Cleaned up` — nothing backfills them, because the information is genuinely gone.

## Cron Expressions

The dashboard's **Schedule** column reads the expression back in plain English — `0 8 * * *` shows as "At 08:00 AM" — with the raw expression on hover. Scanning a list of schedules is what that column is for, and the prose answers it faster; the expression is what you need when reading or copying the real thing, which is a hover away.

**The column header is the switch.** It names whichever half is in the cell (**Schedule** for the reading, **Cron** for the expression) and clicking it swaps the two, so it can never label the wrong one. The choice persists per browser, so anyone who thinks in cron flips it once. Neither half is ever unreachable — whichever is not in the cell is the hint.

An expression that cannot be parsed has no reading, so it always displays as the expression itself. The detail page header shows both at once, no hover needed.

Standard 5-part cron (minute, hour, day, month, weekday) and 6-part with seconds:

```
* * * * *       Every minute
0 * * * *       Every hour
0 9 * * *       Daily at 9 AM
0 0 * * 1       Every Monday at midnight
*/5 * * * *     Every 5 minutes
0 9 * * 1-5     Weekdays at 9 AM
*/30 * * * * *  Every 30 seconds (6-part: the first field is seconds)
0 */5 * * * *   Every 5 minutes, on the minute
```

## Time zone and an end

Pass `RecurringJobOptions` as the last argument. Every member is optional; without options a definition reads its cron in UTC and never ends.

:::caution[Rolling upgrades]
A server on a version before these options can still take the recurring scheduler during a rolling upgrade, and it does not know the time zone, the end date or the run limit: it computes the next run in UTC and keeps running past the end. Register definitions that use `RecurringJobOptions` only once every server runs the new version.
:::

```csharp
await recurringPublisher.AddOrUpdateRecurringJob(
    new SendDailyReport(),
    name: "daily-report",
    cron: "0 9 * * 1-5",
    new RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zagreb"),
        EndAt = new DateTimeOffset(2027, 6, 30, 0, 0, 0, TimeSpan.FromHours(2)),
    });
```

The dashboard API's `RecurringJobModel` reports them as `TimeZone`, `EndAt`, `MaxRuns` and `RunCount`. `NextExecution`, `LastExecution` and `EndAt` are always stored and reported in UTC.

On the dashboard, the schedule's plain-English reading names the zone when it is not UTC (`At 09:00 AM (Europe/Zagreb)`); next and last execution are shown as before. On the list, hovering the schedule also shows the end. The detail page lists the time zone, the end and the scheduled runs so far (`3 of 10` with a run limit). A definition that has ended reads **Ended** in place of its status and its next execution, with the reason (`Ended after 3 of 3 runs`) on hover and on the detail page.

### Time zone

`TimeZone` reads the cron in that zone: `0 9 * * *` in `Europe/Zagreb` runs at 09:00 Zagreb time, which is 08:00 UTC in winter and 07:00 UTC in summer. The zone must be a system time zone, because the scheduler finds it again by its id; registration refuses one it cannot find (`ArgumentException`). A server that cannot find the zone (one on another operating system without it) logs an error and leaves the definition due for a server that can.

Daylight-saving changes:

| Change | What runs |
|---|---|
| Clocks go forward (02:00 → 03:00): `30 2 * * *` names a time that does not exist that day | It runs at the end of the gap, 03:00 |
| Clocks go back (03:00 → 02:00): `30 2 * * *` names a time that happens twice | It runs once, at the first 02:30 |
| Clocks go back, and the hour field is `*` or a step (`*/15 * * * *`) | It runs in both copies of the repeated hour, as the clock shows them |

### An end

- **`EndAt`**: no occurrence after this instant runs; one exactly at it does.
- **`MaxRuns`**: the number of scheduled runs the definition makes. Manual triggers and skipped occurrences (disabled, or missed) do not count; `RunCount` holds the count so far.

When the next occurrence lies past `EndAt`, or `RunCount` reaches `MaxRuns`, the definition stops by itself: `NextExecution` is cleared and the scheduler no longer visits it. The definition and its history stay; delete it when you no longer need them. A manual trigger still runs an ended definition. Registering it again keeps its `RunCount`, so an application that registers on every start does not start it over; raise `MaxRuns` or move `EndAt` to let it run again.


## After downtime

An occurrence runs only when the scheduler finds it on time: at most twice `RecurringJobSchedulerInterval` late, and never less than one minute (one minute with the default 15-second interval). That margin covers the scheduler's own cadence, a pass that starts late, and the scheduling lease moving to another server when one stops, so with a server up a run is not lost to the scheduler's timing. It is still skipped when an earlier run of the job is alive past the margin, or when a pass is delayed past it (a long stall of the server or the database). Anything found later does not run, and there is no setting to change that:

- **A restart or deploy across a due time.** When the first scheduler pass after the restart comes more than the margin past an occurrence, that run does not happen. A daily job due at 10:00 on a single server that is down from 09:59 to 10:02 does not run that day; the next run is tomorrow at 10:00. With several servers deployed one at a time, another server runs it on time (during an upgrade, one on the earlier version may: see the rolling-upgrade note under [Time zone and an end](#time-zone-and-an-end)).
- **An outage.** None of the occurrences that fell due while no server ran is made up. If the scheduler is back within the margin of the newest one, that one runs; otherwise the definition runs at its next occurrence.
- **A run held back by the previous one.** While the previous run is still `Enqueued`, `Scheduled` or `Processing`, the next occurrence waits. If the previous run ends within the margin, the waiting occurrence runs; if it is still alive past the margin, that occurrence is skipped too. Skipped occurrences are recorded, and a definition past its end ends, while the run is still alive.
- **A schedule more frequent than the scheduler.** A recurring job runs at most once per scheduler pass, so a cron tighter than `RecurringJobSchedulerInterval` (every 5 seconds under the default 15-second pass, say) runs at that interval. When a pass finds several occurrences on time, it runs the oldest one and passes over the rest without recording or reporting them: they never run one behind another. Only occurrences older than the margin are skipped runs.

The skipped occurrences of one scheduler pass leave one **Skipped** entry in the history, and the scheduler logs a Warning naming the recurring job and how many runs it skipped.

The margin is worked out from each server's own `RecurringJobSchedulerInterval`, while the cluster runs the scheduler on the interval of the server that started last: keep the setting the same on every server.

Registering the same definition again (as an application does on every start) keeps a pending occurrence when the cron and time zone are unchanged, so a restart just after a due time still runs it if the first pass is on time. Changing either computes the next occurrence again from now. A time zone with UTC's rules (`TimeZoneInfo.Utc`, say) is stored as the default is, so passing one is not a change.
## Policy attributes on recurring job types

Recurring firings are staged directly by the scheduler — they never pass through the publish pipeline — but contract-declared policy is resolved at execution, so `[Mutex]`, `[Semaphore]`, `[RateLimit]`, `[Timeout(Scope = PerAttempt)]`, `[Retry]` and `[CircuitBreaker]` on the job type all apply to firings. A recurring job is the most likely thing you want to mutex: with `[Mutex]` on the type, a firing that starts while the previous one is still running is skipped (`Deleted`) or requeued per the configured `ConcurrencyMode`.

One exception: `[Timeout(Scope = Total)]` measures from enqueue and needs a publish-time deadline, which this path cannot produce — the attribute is refused on recurring firings (Warp logs a one-time warning), and the firing then behaves as if unattributed: a configured `PerAttempt` global default still applies to it. Use `Scope = PerAttempt`.

## One run at a time

A recurring job never has two runs alive at once: a run is alive while its job is `Enqueued`, `Scheduled` or `Processing`. The scheduler starts no run while one is alive, a [manual trigger](#manual-trigger) is refused, and so is a requeue of one of its runs from the dashboard (see [Requeueing a run](#requeueing-a-run)). A run waiting for a delayed retry holds the job too, so occurrences that pass the on-time window meanwhile are skipped. Two servers, two triggers, or a trigger and a requeue, that start a run at the same moment cannot both succeed: each start saves the definition with the version it read, and the later save fails.

### Requeueing a run

A job a recurring job created (by the scheduler or a trigger) is one of its runs, and requeueing it starts that run again. While another run of the same recurring job is alive, the requeue is refused and the job stays as it was: `IJobCommandService.RequeueJob` throws `RecurringJobRunInProgressException`, and the dashboard API answers **409** with the reason (`A run of this recurring job is still in progress.`), which the dashboard shows as its error. Requeueing the alive run itself (a run waiting in `Scheduled`) is allowed: it starts no second run.

A bulk requeue (`BulkRequeueJobs`, and **Requeue all failed** of a type) is not refused as a whole: it skips such runs and counts them in the result's `Skipped`, and requeues the rest. It never leaves two runs of one recurring job alive at once: of several runs of one recurring job, it requeues one and skips the others while that one is alive. A job that is not a run of a recurring job is requeued as before; telling them apart costs one indexed read per 500 jobs.

A run is known by the entry its job's log got when it was created ("created for recurring job …", or "… by a manual trigger of recurring job …"), which stays as long as the job does. So an old failed run is still known after the history cleanup removed its history entry (it keeps the newest 100 per recurring job, and a failed job is never deleted by expiry): its requeue is refused while another run is alive, and when it is requeued it gets a history entry again, dated at the requeue, so the scheduler and a trigger see it alive. This holds for jobs created by earlier versions too. A run of a recurring job that was deleted is requeued like any job.

## Manual Trigger

Trigger a recurring job immediately — from code, from the dashboard, or over the API. `IRecurringJobService` keys on the **name** you registered the definition under, so a code caller needs nothing it does not already have:

```csharp
var svc = serviceProvider.GetRequiredService<IRecurringJobService>();
await svc.TriggerRecurringJob("session-cleanup");
```

The definition's cron schedule is untouched: the trigger stages one extra job with `ScheduleTime = now`, writes its `RecurringJobLog` entry, and fires the `JobEnqueued` wake, so a worker claims it without waiting out its polling backoff. `NextExecution` still points at the next natural cron occurrence, and the stored `LastExecution` stays at the last occurrence the scheduler fired. The triggered run is still the definition's last run: the dashboard's **Last Execution** and **Last Result** show it (see [Execution History](#execution-history)). The job's own log says how it started: its `Created` entry reads `Job {id} was created by a manual trigger of recurring job {n}`.

While a run of the definition is still alive, a trigger is refused and creates no job: `TriggerRecurringJob` throws `RecurringJobRunInProgressException`, and the dashboard API answers **409** with the reason (`A run of this recurring job is still in progress.`), which the page shows as its error. See [One run at a time](#one-run-at-a-time).

An explicit trigger deliberately **ignores `DisabledAt`** — it is an operator override, so a disabled definition still produces a real job (see [Behavior](#behavior)).

A name no definition matches throws `ArgumentException`. The name is trimmed before lookup, so surrounding whitespace never causes a miss.

:::info[The name is the identity]
Every single-definition method on `IRecurringJobService` — `TriggerRecurringJob`, `EnableRecurringJob`, `DisableRecurringJob`, `DeleteRecurringJob`, `GetRecurringJob`, `GetRecurringJobHistory` — takes the registered name. It is unique, it is what your code already holds, and unlike the table's surrogate id it survives a delete-and-re-register unchanged. Names are trimmed, must be non-empty, and are capped at 200 characters (the name also names the registration's distributed lock).
:::

## Enable / Disable

Disable a recurring job to temporarily stop it from creating new jobs. The scheduler still fires on schedule, but instead of creating a real job, it records a **skipped** entry in the execution history. This keeps the cron schedule in sync — when you re-enable, the job resumes from the next natural cron occurrence with no catchup burst.

```
POST /api/recurring/{id}/disable
POST /api/recurring/{id}/enable
```

Or use the Enable/Disable button on the dashboard.

:::note[`{id}` in the dashboard API]
A recurring job name may contain `/` and spaces, so the REST routes carry it as its URL-safe base64 (the same encoding the endpoints and applications routes use): base64 of the UTF-8 bytes with `+`→`-`, `/`→`_`, and trailing `=` trimmed. `session-cleanup` becomes `c2Vzc2lvbi1jbGVhbnVw`. An id that does not decode, or a name no definition matches, answers `404`.
:::

### How It Works

1. **Disable** sets `DisabledAt` timestamp on the recurring job
2. **Scheduler** still picks up the job when `NextExecution <= now`, but sees `DisabledAt != null`
3. Instead of creating a job, it creates a `RecurringJobLog` entry with `Skipped = true` and `JobId = null`
4. `NextExecution` advances normally, so the skip cadence stays cron-paced — a frozen `NextExecution` would leave the row permanently due and record one skipped entry per scheduler tick instead of one per occurrence
5. `LastExecution` does **not** advance — it names the last occurrence that actually ran, and a skip runs nothing. A disabled definition that never ran keeps reading `Never` on the dashboard, until someone triggers it manually
6. **Enable** clears `DisabledAt` — next cron tick creates a real job again

The dashboard hides `NextExecution` for a disabled definition (it renders `—`) rather than showing a firing time that will not produce a job. The column is still maintained in the database; only the display is suppressed.

The scheduler's entry in the server-task history counts the two outcomes separately — `Scheduled 3 recurring jobs, skipped 1 disabled` — so a tick that only skipped disabled definitions never reads as if it had scheduled work. A tick with nothing due writes no message at all.

### Behavior

| Scenario | What happens |
|----------|-------------|
| Disable | Scheduler creates "Skipped" log entries instead of jobs; `LastExecution` stops advancing and the dashboard shows `—` for next execution |
| Enable | Next cron tick creates a real job as normal |
| Manual Trigger while disabled | Creates a real job — explicit trigger ignores disabled state. It becomes the definition's last run on the dashboard |
| Manual Trigger while a run is alive | Refused (409 on the dashboard API), no job created |
| Requeue of a run while another run is alive | Refused (409 on the dashboard API), the job stays as it was; a bulk requeue skips it |
| `AddOrUpdateRecurringJob` while disabled | Updates the definition (cron, payload) but does not change disabled state |

### Execution History

Skipped executions appear in the dashboard history with an orange **Skipped** badge, giving full visibility into what would have run. This is useful for auditing and confirming the schedule is correct before re-enabling.

## Updating a Recurring Job

Call `AddOrUpdateRecurringJob` again with the same name. The cron expression, payload, type and options are updated. `NextExecution` is recalculated when the cron or the time zone changed; otherwise a pending occurrence is kept, and the scheduler runs or skips it as [After downtime](#after-downtime) says. `RunCount` is kept either way.

```csharp
// Change from hourly to every 30 minutes
await recurringPublisher.AddOrUpdateRecurringJob(
    new CleanupSessions(),
    name: "session-cleanup",
    cron: "*/30 * * * *");
```

## Deleting a Recurring Job

```csharp
await recurringJobService.DeleteRecurringJob("session-cleanup");
```

Or use the delete button on the dashboard.

Deleting a recurring job does not stop a run of it that is already alive, and a recurring job registered again under the same name is a new one that does not know that run, so its first run can start beside it.
