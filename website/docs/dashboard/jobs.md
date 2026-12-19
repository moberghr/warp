---
sidebar_position: 2
---

# Jobs

Browse jobs by state using the left sidebar: Enqueued, Scheduled, Processing, Completed, Failed, Awaiting, Deleted.

Each state shows a count. Bulk requeue or delete with checkboxes.

In dispatcher mode (the default) a finished job stays Processing until its worker group writes its
[completion batch](/docs/features/batched-completions), usually within 100 ms, so the Processing total can
briefly be higher than the number of workers.

Under a separator below them sits [Retrying](/docs/dashboard/retrying) — jobs waiting on their next
attempt. It is a filtered view over Scheduled and Enqueued rather than a state of its own, so those
rows are counted in both places.

### Order of the lists

Enqueued, Scheduled, Processing and Awaiting list the newest job first, by creation time.

Completed, Failed and Deleted (and the Failed list filtered by type) list the job that finished last first. To keep these lists cheap on a large table, a page does not sort the whole state. Page *n* (from 0) of size *s* takes the `(n + 1) × s + 1,000` newest jobs of the state by creation time and sorts only those by the time they finished. The count above the list is still the whole state's.

This gives the same order as sorting the whole state, unless a job was overtaken by more than 1,000 jobs of the same list: more than 1,000 jobs of the list were created after it and finished before it. A job that waited or ran that long is left out of the pages its finish time belongs on. It shows up only on a later page, or on no page at all. It is still counted, and its detail page opens. Deeper pages cost more, because each page sorts every job above it plus 1,000.

Processing jobs with a cancel or a delete pending display a **"Cancelling..."** badge instead of the normal Processing badge: the request is on the job (`CancellationMode` is `GracefulFail` for a cancel, `Graceful` for a delete) and the handler has not stopped yet. A running job's detail page offers both actions: **Cancel** stops the handler and leaves the job Failed (not retried), **Delete** stops it and leaves the job Deleted. See [Job Cancellation](/docs/features/cancellation).

### Failed Jobs Type Filter

The Failed state includes a type count bar at the top of the job list. Each bar segment represents a job type with its failure count. Click a type to filter the list to only that type. When a type filter is active, **"Delete All"** and **"Requeue All"** buttons appear, allowing bulk operations on all failed jobs of that specific type.

### Requeue Behavior

Requeueing a job resets its `ScheduleTime` to now, so the job executes immediately rather than retaining its original schedule time.

import Screenshot from '@site/src/components/Screenshot';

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
