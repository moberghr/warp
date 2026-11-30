---
sidebar_position: 7.5
---

import Screenshot from '@site/src/components/Screenshot';

# System topology

The [trace view](./tracing.md) answers *what did this one request do*. The **Topology** page answers *what does the system do*: which endpoints start which jobs, which messages fan out to which handlers, which jobs call which outside services, and where the errors and the latency sit along those paths. It draws the aggregate of every trace in a time window, from the rows Warp already stores. There is nothing to enable and nothing new is recorded.

<Screenshot light="/img/screenshots/47-topology.png" dark="/img/screenshots/47-topology-dark.png" alt="Topology page: an endpoint in one application lane starts a message whose handlers, in another lane, publish jobs and call outside services and a webhook" />

Open it from **Workloads → Topology** in the dashboard.

## What is on the graph

**Nodes**, left to right (a type is one node across deploys: the assembly version is not part of its name):

| Column | Nodes |
|---|---|
| Entry points | Endpoint routes (`POST api/orders`), recurring schedules, and one **external** entry per lane for jobs with no recorded source |
| What Warp runs | Messages, batches, job types, and message handlers (a routed job is shown as its handler, since one message fans out to several) |
| Outside world | Adapter operations (`stripe.CreatePaymentIntent`) and webhooks (by event type) |

**Edges** mean "X led to Y". Each carries the count, the error rate, p50/p95 of the target's duration and, into a job, the queue wait.

- **Thickness** is throughput (log-scaled); **colour** is the error rate: neutral under 1 %, amber 1–5 %, red from 5 %.
- **Dashed** edges are approximate (see below). Counts marked **≈** were scaled up from sampled rows; **≥** means rows were dropped, so the number is a floor.

**Lanes**: one horizontal band per application (needs [`ApplicationName`](./applications.md)). A job or handler sits in the lane of the application that **executes** it, which is not necessarily the one that published it. Applications that also run it are listed on the node.

**Badges**, shown only where they name the node exactly: the worst state of its [SLOs](./slo-error-budget.md), an open [circuit breaker](./circuit-breaker.md) on its default group, its unresolved [issues](./error-grouping.md), and the backlog of its queue.

Click a node to open its page (endpoint, adapter, webhook group, recurring job, job list). Click an edge into a job to open the job list **narrowed to that pair** and to the window: for example, the `ShipItemRequest` jobs published by `ChargePaymentHandler` in the last hour.

## How each edge is derived

| Edge | From | Exact |
|---|---|---|
| Job → job, message or batch it published | `Job.SpawnedByJobId` | yes |
| Message → handler job | `Job.ParentJobId`, parent is a message | yes |
| Batch → its jobs; job → continuation | `Job.ParentJobId` | yes |
| Recurring schedule → job | `RecurringJobLog.JobId` | yes |
| Endpoint → the job it started | same trace id on `EndpointCallLog` and the root job | yes (see sampling) |
| Job → outbound call | same trace id, and the call started while the job was running | **approximate** |
| Job → webhook | the delivery behind the `ExecuteWebhookDelivery` job; the executor job itself is not drawn | yes |

An outbound call row has only the trace id, not the job that made it. Warp gives it to the job of that trace whose execution contains the call's start time; if several do, to the one that started last. That is the same picture the trace waterfall shows. Two jobs of one trace running concurrently can be told apart wrongly, which is why these edges are dashed.

## Limits

The page lists whichever of these apply above the graph.

- **Window and job retention.** Completed jobs are deleted after `JobExpirationTimeout` (1 day by default), failed jobs are kept. A window reaching further back would show mostly failures, so the window is capped at the retention, and longer presets are disabled. **Compare to previous** needs both windows inside retention (1 h compares with the hour before; with the default retention, up to 12 h).
- **Row caps.** A request reads at most the newest 20,000 jobs and 20,000 outbound calls of the window. Past that the graph covers the newest part of the window and says how much. Measured at 1 M jobs a day: under a second on PostgreSQL and SQL Server.
- **Sampling.** Endpoint and adapter `SampleRate` drops successful rows only. The hourly *counters* count every call, so endpoint and adapter counts are the window's rows with the successes scaled by the share of rows kept over the same hours (**≈**). An endpoint → job edge of a sampled route is a floor (**≥**): the jobs of requests whose row was not kept enter through *external*.
- **Call-log retention** (`AdapterCallLogRetentionCount`, `EndpointCallLogRetentionCount`) can trim rows inside the window. Failures are never sampled, so fewer failure rows than the counters saw means rows were trimmed or dropped; those counts are marked **≥**.
- **What must be recorded.** Jobs, messages, batches and recurring jobs always appear. Endpoints need [endpoint observability](./endpoint-observability.md); outbound calls need `AddAdapters()` with the database sink; lanes need `ApplicationName`.
- The graph is computed per window and cached for 30 seconds per process; the page refreshes every 30 seconds.

## API

```http
GET {prefix}/api/topology?range=1h&application=orders-api&compare=previous
```

`range` is `15m`, `1h`, `6h` or `24h` (or pass `from` and `to`). `application` keeps that lane plus every node one edge away. `compare=previous` adds the previous window's numbers per node and edge. A window outside job retention returns 400.

The job list behind an edge is `GET {prefix}/api/jobs/by-type?type=…` with the optional `from`, `to`, `handler`, `spawnedByType`, `spawnedByHandler`, `parentType` and `parentHandler` filters.
