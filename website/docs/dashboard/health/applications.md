---
sidebar_position: 4
---

import Screenshot from '@site/src/components/Screenshot';

# Applications

Every running Warp process, grouped by application, and the frontends that report client events. This page was called **Servers** until applications
landed; `/servers` still redirects here.

The roster merges two kinds of process, because every server is an instance but not every instance is a
server:

- **Servers** — processes running `AddWarpServer`, with worker groups and background tasks.
- **Application instances** — `AddWarp`-only processes (publishers, APIs, dashboards) that never run a
  server. They appear once `WarpConfiguration.ApplicationName` is set, and only then.

A frontend that reports [client events](/docs/features/client-observability) has its own card marked **Client**, or
its own row in the card of a backend with the same name. It has no instances: the card shows whether events are
arriving (one received in the last 15 minutes), the last event, events and errors in the last hour, the latest
releases and a link to its Client page. A quiet frontend is grey, never red. Click it for its
[own page](/docs/features/applications#a-frontends-page): what is broken, which release broke it, how slow it is and
the sessions that hit it. See [Frontend applications](/docs/features/applications#frontend-applications).

<Screenshot light="/img/screenshots/08-applications.png" dark="/img/screenshots/08-applications-dark.png" alt="Applications page listing every running Warp process grouped by application, and a frontend that reports client events" />

Set the identity a process reports:

```csharp
builder.Services.AddWarp<AppDbContext>(options =>
{
    options.UsePostgreSql();                    // or UseSqlServer() / UseSqlite(): the heartbeat needs it
    options.ApplicationName = "orders-api";     // cluster-wide identity; groups instances together
    options.ApplicationVersion = "1.4.2";       // per-instance, may differ mid rolling-deploy
    options.ApplicationEnvironment = "prod";
});
```

`ApplicationName` gates all of it for processes: leave it `null` and only servers appear, as a flat list, and
nothing new is written. Frontends are listed either way.

### Liveness

Each instance carries a status dot: green live, amber paused, red silent. Liveness is
`ApplicationInstanceStaleGrace` (2 minutes by default) — the same threshold that decides when a stale
instance row is swept and an `InstanceDown` notification fires.

The API computes it once per read and also publishes the threshold itself, so the browser re-derives
the same answer every second: an instance that stops checking in while you are looking at the roster
goes red on its own, and the headline `3/4 live instances` count drops with it. That holds for the
flat server list this page falls back to when no `ApplicationName` is set, and for a server's own
detail page, which used to apply a tighter rule of its own. The 15-second refresh is still there for
everything that is not liveness — CPU, memory, and instances that started after you opened the page.

See [Status dots](/docs/dashboard/overview#status-dots) for what the dashboard does against a
backend too old to send the threshold.

A **server's own** detail page asks a tighter question and answers it in the browser: silent for more
than 30 seconds (six missed heartbeats at the default 5-second `HealthCheckInterval`) turns the dot
red and adds an **Inactive** badge, without waiting for a refetch. The two can therefore disagree for
up to that grace: "should I worry?" is not the same question as "should this row be deleted?".

Click an application to see its instances, and an instance to see its detail.

<Screenshot light="/img/screenshots/27-application-detail.png" dark="/img/screenshots/27-application-detail-dark.png" alt="Application detail showing instances and job execution stats" />

<Screenshot light="/img/screenshots/48-client-application.png" dark="/img/screenshots/48-client-application-dark.png" alt="A frontend's page: errors against the day before, issues with trends, releases, web vitals and failed requests" />

## Background tasks

Each Warp **server** runs a set of background tasks for orchestration and maintenance. A service-only
server (`opt.DisableWorker()`) runs the shared ones — `Heartbeat`, `ServerCleanup`, `ExpirationCleanup` — plus
the cluster-locked aggregation tasks: `CounterAggregator`, `ErrorGroupAggregator`, `SloEvaluator`,
`StatisticRollup` and `MetricRollup`. It runs no job-only task (`BacklogSampler` included) and claims no job.

| Task | Default interval | Purpose |
|---|---|---|
| **Heartbeat** | 5s (`HealthCheckInterval`) | Updates the server heartbeat so other servers know it is alive; renews singleton background-service leases |
| **ScheduledJobActivation** | 10s (`ScheduledActivationInterval`) | Flips due `Scheduled` jobs to `Enqueued` — the worst-case latency between a schedule time and pickup eligibility |
| **MessageRouting** | 10s (`MessageRoutingInterval`) + signal | Routes `IMessage` jobs to their handlers by creating child jobs |
| **Orchestration** | 10s (`OrchestrationInterval`) + signal | Finalizes parent jobs when all children complete, activates continuations |
| **RecurringJobScheduler** | 15s (`RecurringJobSchedulerInterval`) | Creates job instances when a recurring cron expression fires |
| **StaleJobRecovery** | 30s (`StaleJobRecoveryInterval`) | Requeues jobs stuck in `Processing` after a worker crash, and recovers stuck webhook deliveries |
| **ServerCleanup** | 30s (`ServerCleanupInterval`) | Removes dead servers that stopped sending heartbeats |
| **AggregateCounters** | 1m (`CounterAggregationInterval`) | Rolls write-optimized `Counter` rows into `Statistic` rows for the dashboard |
| **BacklogSampler** | 60s (`BacklogSampleInterval`) | Samples per-queue backlog depth and oldest age off the worker hot path |
| **AggregateErrorGroups** | 60s (`ErrorGroupingInterval`) | Drains the error-occurrence inbox into `ErrorGroup` issues |
| **EvaluateSlos** | 1m (`SloEvaluationInterval`) | Computes attainment, error budget and burn rate for each objective |
| **ExpirationCleanup** | 5m (`ExpirationCleanupInterval`) | Deletes expired jobs, call logs, deliveries and other retention-capped rows |
| **RollupStatistics** | 10m (`StatisticRollupInterval`) | Downsamples time-bucketed statistics fine → hourly → daily |
| **RollupMetrics** | 1m (`MetricRollupInterval`) | Compacts and downsamples [custom application metric](/docs/features/custom-metrics) points fine → hourly → daily |

Every interval is configurable — see [Configuration](/docs/operations/configuration#background-task-intervals).
Setting one to `null` disables that task.

The server detail page shows each task's last status, duration and run time, alongside its worker groups:

<Screenshot light="/img/screenshots/15-server-detail.png" dark="/img/screenshots/15-server-detail-dark.png" alt="Server detail with worker groups and background task status" />

**View jobs on these queues** on a worker group opens the enqueued jobs of the queues it drains. A group that drains only `default` has no such link.

Individual workers have their own page — see [Workers](/docs/dashboard/workers).

### Frontends

**Add a frontend** gives you the script tag for [client observability](/docs/features/client-observability). It is shown when the process that serves the dashboard also maps the ingest endpoint.

**Client events refused in the last 24 hours** appears at the top of the page when the endpoint turned requests away, with the origin, the reason and the number of requests. For an origin that is not allowed it shows the line of code that allows it, to add where the endpoint is mapped. The origin is what the request claims, so only allow sites you know.

## See also

- [Multi-application observability](/docs/features/applications) — how the roster, provenance and per-app
  metrics work.
- [Pause and resume](/docs/features/pause) — pausing a server or a single worker group.
