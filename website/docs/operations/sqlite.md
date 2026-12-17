---
sidebar_position: 6
---

# SQLite

`Warp.Provider.Sqlite` runs Warp on a SQLite file, for applications that ship as one host and one data file and should not need a database server for their job queue.

It is a single-host provider. Everything that makes Warp distributed (several machines sharing one queue) needs PostgreSQL or SQL Server.

:::caution Preview
The SQLite provider is a **preview** in its first release: every change to Warp's claim, completion, lease and lock SQL now lands in three providers instead of two, and that lockstep has not yet been through a release cycle.
:::

## Setup

```csharp
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=app.db"));

builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UseSqlite();
});
```

SQLite has no schemas. Warp's `Schema` setting (default `warp`) is ignored there: the tables are created and addressed without one, and you do not need to change the setting. EF Core logs a warning about the schema for each Warp entity the first time your context's model is built. Set `opt.Schema = null`, or ignore `SqliteEventId.SchemaConfiguredWarning` on your context, to silence it.

Warp checks the database when the process starts and refuses to start, naming the fix, when:

- the database is in memory and a Warp server is registered. Warp's own contexts open their own connections, and an in-memory database belongs to one connection;
- the journal mode is not `wal`. EF Core creates databases in WAL mode, so a database made by `EnsureCreated` or a migration passes. For another file, run `PRAGMA journal_mode = 'wal';` once;
- the SQLite library is older than 3.35;
- a Warp server is registered and the connection string opens the database read-only (`Mode=ReadOnly`, or `mode=ro` in a `file:` URI). Warp's workers and server tasks write through the same connection string.

It logs a warning, and starts, when the database file or the lock directory is a Windows UNC path (`\\server\share\...`).

## What works

| Feature | SQLite |
|---|---|
| Jobs, messages, batches, continuations, scheduled and recurring jobs | Yes |
| Retry, timeout, circuit breaker, no-restart | Yes |
| `[Mutex]`, `[Semaphore]`, `[RateLimit]`, sagas | Yes, on one host |
| Background services | Yes |
| Dashboard | Yes |
| Several Warp processes on one host, sharing the file | Yes |
| `UseDatabasePush()` | No. It throws at registration |
| Dashboard push between processes | No. It works inside one process |
| More than one host on one file | No |
| `RecreateWarpJobIndexesOnline` in migrations | No. EF's ordinary index migration applies |

## One host only

SQLite's file locking is not safe on network file systems, so every process that opens the database must run on the same host, on a local disk. Containers on one host that share a local volume count as one host.

Network file systems are unsupported, and Warp does not check for them beyond the UNC-path warning above: an NFS or SMB mount looks like a local path. Every process must also spell the database path the same way. Warp's in-process write queue and the lock directory are keyed by the full path, so a symlink or a second mount point of the same file gives each spelling its own queue and its own locks, and `[Mutex]` no longer excludes between them.

Locks for `[Mutex]`, `[Semaphore]`, rate limits and sagas are files in a directory beside the database, `<database file>.warp-locks`. Every process works the directory out from its connection string, so they agree without configuration. To put it elsewhere:

```csharp
opt.UseSqlite(x => x.LockDirectory = "/var/lib/myapp/locks");
```

Every process must then use the same directory, and only the application's own account should be able to write to it. File names are hashes of the lock names, never the keys themselves. The operating system releases a lock when its process ends.

## One writer at a time

SQLite lets many connections read while one writes. Every claim, completion, keep-alive and background task Warp runs is a write, and they take turns.

- **Writes inside one process queue without holding threads.** Warp's contexts and your `DbContext` (the one you passed to `AddWarp`) wait for their turn asynchronously, so a busy queue does not tie up the thread pool. Reads are never queued. A wait that outlasts the command timeout (30 seconds by default) fails with `SQLITE_BUSY`, which Warp treats as retryable.
- **Other processes, and connections you open yourself, wait on a thread.** A writer outside that queue that finds the database busy blocks its thread, and the driver retries every 150 ms, so such writers get the lock one at a time at about that pace, however short each write is. Synchronous calls (`SaveChanges`, `BeginTransaction`) block their thread too, as they do on any database.
- **Keep your own write transactions short.** A transaction on your `DbContext` holds the database's write lock from the moment it begins. While it is open, Warp cannot claim jobs, record completions or renew keep-alives. Jobs are delayed, not lost; but a transaction held longer than `InvisibilityTimeout` (5 minutes by default) makes crash recovery requeue jobs that are still running.
- **Do not call a Warp service that writes from inside your own open transaction.** `IJobCommandService`, for example, writes on Warp's own connection and waits for your transaction, which is waiting for it. The call fails with `SQLITE_BUSY` when the command timeout runs out. Publishing through `IPublisher` is not affected: it uses your context and commits with your data.
- **A background task holds the write lock while it runs.** Warp's maintenance tasks each run in one transaction and work in bounded slices, so a run is short. A run that lasts longer than the task's own interval can be started again right after it ends, by this or another process.

## Throughput

Workers do not add write capacity, but in dispatcher mode (the default) completions are written in batches, so more workers mean more jobs per write.

Measured once, on a 16-core desktop, with handlers that do nothing and 2,000 jobs in one process (`Warp.PerfTest`):

| Workers | Dispatcher mode (default) | `UseDispatcher = false` |
|---|---|---|
| 1 | about 750 jobs/s | about 300 jobs/s |
| 5 | about 1,500 jobs/s | about 350 jobs/s |
| 20 | about 3,000 jobs/s | about 300 jobs/s |

Read these as an order of magnitude, not a benchmark. The practical advice is to stay on dispatcher mode: with it off, each job commits its own completion and throughput stays flat however many workers you add.

Handlers that write cost more, because each write takes its own turn. With every handler enqueuing one more job through the application's context, the same machine ran about 350 jobs/s at 5 workers and about 450 at 20.

## On .NET 10: open connections through EF

Microsoft.Data.Sqlite 10.x has a race in its connection pool: two opens at the same moment can hand one native connection to two `SqliteConnection` objects, which then fail with `database is locked` or `unable to delete/modify user-function due to active statements`. Version 11.0.0 fixes it. On .NET 10, Warp opens connections one at a time per pool on its own contexts and on your `DbContext`, so everything that goes through EF is safe. On .NET 11, which brings 11.0.0, Warp does not add this step.

A `SqliteConnection` you create and open yourself on the same connection string is not covered. On .NET 10, do that work through your `DbContext`, or reference Microsoft.Data.Sqlite 11.0.0 or later.

## Wake-up latency

Inside one process, a published job wakes that process's workers at once. A job published by another process is picked up at the worker's next poll, because SQLite has nothing like `LISTEN/NOTIFY` between processes.

## Backups

A WAL database is up to three files: `app.db`, `app.db-wal` and `app.db-shm`. Copying only the first can lose recent writes. Use SQLite's backup API (`SqliteConnection.BackupDatabase`) or `VACUUM INTO`. The lock directory holds no data and does not need a backup.

## Testing your application

An application's tests can run its context on SQLite in memory with `UseSqlite()` registered: Warp's own context uses the test's open connection (`UseSqlite(connection)`), or opens a named shared-cache database by its connection string, so Warp's services see the same rows, as described in [Testing apps that use Warp](testing-apps.md#tests-that-use-warps-services-sqlite-in-memory). There is no write gate on a database without a file. Nothing executes jobs in that mode.

## What Warp's own tests skip on SQLite

Warp's database tests run on SQLite as they do on PostgreSQL and SQL Server. These are left out, each for a stated reason:

- **Database push:** every push test. SQLite has none.
- **Query plans:** the tests that pin PostgreSQL's and SQL Server's plans for the claim, the completion and the Orchestrator's queries.
- **Row locks:** tests that hold one row locked and expect a second claim to skip past it, or two differently-keyed locks to run side by side. SQLite has one write lock, so the second writer waits.
- **Two tasks at once in the scheduler:** tests that need two background tasks, or a task and its own lease renewal, to write at the same moment.
- **Logins and ports:** the startup tests for a wrong password and a closed port. A missing database file has its own test.
- **Column length:** one test that relies on the database rejecting an over-long value. SQLite stores it.
- **Online index rebuild:** the migration helper's tests.
- **Topology measurement:** one measurement test whose seeding SQL is written for PostgreSQL and SQL Server only. It measures; it does not test a behaviour the provider has.
