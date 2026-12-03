---
sidebar_position: 6
---

# SQLite

`Warp.Provider.Sqlite` runs Warp on a SQLite file, for applications that ship as one host and one data file and should not need a database server for their job queue.

It is a single-host provider. Everything that makes Warp distributed (several machines sharing one queue) needs PostgreSQL or SQL Server.

## Setup

```csharp
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=app.db"));

builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.Schema = null;      // SQLite has no schemas
    opt.UseSqlite();
});
```

Warp checks the database when the process starts and refuses to start, naming the fix, when:

- the database is in memory and a Warp server is registered. Warp's own contexts open their own connections, and an in-memory database belongs to one connection;
- the journal mode is not `wal`. EF Core creates databases in WAL mode, so a database made by `EnsureCreated` or a migration passes. For another file, run `PRAGMA journal_mode = 'wal';` once;
- the SQLite library is older than 3.35;
- `Schema` is not `null`.

## What works

| Feature | SQLite |
|---|---|
| Jobs, messages, batches, continuations, scheduled and recurring jobs | Yes |
| Retry, timeout, circuit breaker, no-restart | Yes |
| `[Mutex]`, `[Semaphore]`, `[RateLimit]`, sagas | Yes, on one host |
| Background services | Yes |
| Dashboard | Yes |
| Several Warp processes on one host, sharing the file | Yes |
| `UseDatabasePush()` | No |
| Dashboard push between processes | No. It works inside one process |
| More than one host on one file | No |

## One host only

SQLite's file locking is not safe on network file systems, so every process that opens the database must run on the same host, on a local disk. Containers on one host that share a local volume count as one host.

Locks for `[Mutex]`, `[Semaphore]`, rate limits and sagas are files in a directory beside the database, `<database file>.warp-locks`. Every process works the directory out from its connection string, so they agree without configuration. To put it elsewhere:

```csharp
opt.UseSqlite(x => x.LockDirectory = "/var/lib/myapp/locks");
```

Every process must then use the same directory. File names are hashes of the lock names, never the keys themselves. The operating system releases a lock when its process ends.

## One writer at a time

SQLite lets many connections read while one writes. Every claim, completion, keep-alive and background task Warp runs is a write, and they take turns.

- **Workers do not add write capacity.** More workers run more handlers at once, but their database writes still queue. Size `WorkerCount` for what your handlers do, not for queue throughput.
- **Keep your own write transactions short.** A transaction on your `DbContext` holds the database's write lock from the moment it begins. While it is open, Warp cannot claim jobs, record completions or renew keep-alives. One held longer than `InvisibilityTimeout` (5 minutes by default) makes crash recovery requeue jobs that are still running.
- **Do not call a Warp service that writes from inside your own open transaction.** `IJobCommandService`, for example, writes on Warp's own connection and waits for your transaction, which is waiting for it. The call fails when the command timeout runs out. Publishing through `IPublisher` is not affected: it uses your context and commits with your data.
- **A writer that waits blocks its thread.** A connection that finds the database busy waits up to its command timeout (30 seconds by default) and then fails with `SQLITE_BUSY`, which Warp treats as retryable.

## Wake-up latency

Inside one process, a published job wakes that process's workers at once. A job published by another process is picked up at the worker's next poll, because SQLite has nothing like `LISTEN/NOTIFY` between processes.

## Backups

A WAL database is up to three files: `app.db`, `app.db-wal` and `app.db-shm`. Copying only the first can lose recent writes. Use SQLite's backup API (`SqliteConnection.BackupDatabase`) or `VACUUM INTO`. The lock directory holds no data and does not need a backup.

## Testing your application

An application whose tests swap its context to in-memory SQLite keeps working with `UseSqlite()` registered: Warp sees that the database is not a file and runs its services on your context, as described in [Testing apps that use Warp](testing-apps.md). Nothing executes jobs in that mode.
