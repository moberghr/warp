---
sidebar_position: 2
---

import Screenshot from '@site/src/components/Screenshot';

# Jobs

Browse jobs by state using the left sidebar: Enqueued, Scheduled, Processing, Completed, Failed, Awaiting, Deleted.

Each state shows a count. Bulk requeue or delete with checkboxes.

The Processing total counts the jobs whose state is Processing, which is more than the jobs being run. In
dispatcher mode (the default) a finished job stays Processing until its worker group writes its
[completion batch](/docs/features/batched-completions), usually within 100 ms, and a job claimed ahead of the
workers (`PrefetchCount`) is Processing before a worker starts it. So the total can briefly be higher than the
number of workers.

Beside it, **running** is how many jobs a worker is executing now, its pipeline included: a job counts from the
moment its worker takes it up, so also while a behaviour (a rate limit, a semaphore) holds it before the handler is
called, even when the job is then put back without its handler running. That is the time it occupies a worker. Each
server counts its own and reports the number with its heartbeat, and the dashboard adds them up. It never counts a
finished job waiting for its batch or a prefetched job, so it never exceeds the number of workers. Every server reports its number at every heartbeat, a
server without a worker included (it reports 0); while no server reports one, the dashboard shows no running count.
The two delays add up: a change is stored at the server's next heartbeat (up to `HealthCheckInterval`, 5 seconds by
default), and the page shows it at its next read of the status (about a second while it polls, up to 5 seconds with
[realtime push](/docs/features/dashboard-push) connected, since a heartbeat sends no push event and the page then reads
the status every 5 seconds itself). So at the defaults the count can trail a change by up to about 10 seconds under
push, about 6 seconds without. The status API carries it as `runningJobs`.

Under a separator below them sits [Retrying](/docs/dashboard/retrying) — jobs waiting on their next
attempt. It is a filtered view over Scheduled and Enqueued rather than a state of its own, so those
rows are counted in both places.

### Order of the lists

Enqueued, Scheduled, Processing and Awaiting list the newest job first, by creation time.

Completed, Failed and Deleted, and the Failed list filtered by type, depend on their length:

- **Up to 10,000 jobs:** the job that finished last comes first, over the whole list.
- **More than 10,000 jobs:** the newest job comes first, by creation time, as in the other lists. Sorting a list this long by finish time would read every job's history on each page view.

A list's order therefore changes when it grows past 10,000 jobs, and changes back when it shrinks below. Jobs with the same time are ordered by id, so paging through a list that is not changing shows every job exactly once. A page past the end is empty.

Processing jobs with a cancel or a delete pending display a **"Cancelling..."** badge instead of the normal Processing badge: the request is on the job (`CancellationMode` is `GracefulFail` for a cancel, `Graceful` for a delete) and the handler has not stopped yet. A running job's detail page offers both actions: **Cancel** stops the handler and leaves the job Failed (not retried), **Delete** stops it and leaves the job Deleted. See [Job Cancellation](/docs/features/cancellation).

### Failed Jobs Type Filter

The Failed state includes a type count bar at the top of the job list. Each bar segment represents a job type with its failure count. Click a type to filter the list to only that type. When a type filter is active, **"Delete All"** and **"Requeue All"** buttons appear, allowing bulk operations on all failed jobs of that specific type.

While a [queue filter](#queue-filter) is on, the two buttons read **"(every queue)"**: they act on every failed job of the type, not only on the queues shown.

### Queue Filter

Enqueued, Scheduled, Processing, Awaiting and Failed can be narrowed to one or more queues. **Filter by queue** opens the filter: one button per queue that holds jobs in that state, with its count. Pick as many as you need; **All queues** clears the filter. The selection is in the URL (`/jobs/enqueued?queue=emails&queue=reports`), so a link or a refresh keeps it. Completed and Deleted have no queue filter.

A **Queue** column appears when the jobs on the page are on several queues, or when the list is filtered.

The counts are read when you open the filter and are not refreshed on a timer. Only on Enqueued can the database use an index for the queue. On the other four states, the counts and a filtered list read every job in the state, which can take seconds with around a million jobs in one state.

Two other pages link here: a queue's name on [Counters › Queues](/docs/dashboard/health/counters/queues), and **View jobs on these queues** on a worker group of the server page.

<Screenshot light="/img/screenshots/49-jobs-queue-filter.png" dark="/img/screenshots/49-jobs-queue-filter-dark.png" alt="Enqueued jobs with the queue filter open and one queue picked" />

### Requeue Behavior

Requeueing a job resets its `ScheduleTime` to now, so the job executes immediately rather than retaining its original schedule time.

<Screenshot light="/img/screenshots/02-jobs-failed.png" dark="/img/screenshots/02-jobs-failed-dark.png" alt="Failed Jobs" />

## Job Detail

Click any job to see its full detail in a two-column layout:

**Left column:**
- **Payload** — The serialized job data
- **Details** — Type, handler, timestamps, retry count
- **Flow** — Trace ID, spawned-by link, message link, continuations and spawned jobs (the first 50 of each, with the total)
- **Trace** — All jobs sharing the same TraceId (click to navigate)
- **Sibling Jobs** — Other jobs from the same message
- **Child Jobs** — Continuation jobs waiting on this one

**Right column:**
- **Reported Progress** — One bar per name the handler passed to `IJobContext.ReportProgress`, showing its latest value. Refreshes every 2 seconds until the job finishes
- **History** — Colored state cards (Created → Processing → Completed/Failed) with timestamps and durations
- **Handler Output** — Pipeline behavior logs and ILogger output captured during execution, newest first, with previous/next paging (100 lines per page by default). Until the job finishes, the first page refreshes every 2 seconds
- **Exception** — Full stack trace on failed jobs

### Running Job

While a job runs, the newest handler output sits at the top and the first page refreshes every 2 seconds, so you can watch it work. A chatty job pages back through older lines with the previous and next buttons; those pages hold still while you read them. Background tabs pause until you return.

<Screenshot light="/img/screenshots/30-job-detail-running.png" dark="/img/screenshots/30-job-detail-running-dark.png" alt="Running Job Detail" />

### Completed Job with Trace

<Screenshot light="/img/screenshots/03-job-detail-trace.png" dark="/img/screenshots/03-job-detail-trace-dark.png" alt="Job Detail with Trace" />

### Failed Job with Exception

<Screenshot light="/img/screenshots/09-job-detail-failed.png" dark="/img/screenshots/09-job-detail-failed-dark.png" alt="Failed Job Detail" />
