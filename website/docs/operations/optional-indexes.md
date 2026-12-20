---
sidebar_position: 6
---

# Optional indexes

Warp's model creates the indexes that every installation needs. The indexes on this page help only some installations, and they cost write work on every one that has them, so Warp leaves them out of its model. Add one when its read is slow on your data.

**EF does not manage these indexes.** No migration creates them, and no migration drops them. Create each one once, by hand or in a migration of your own with `migrationBuilder.Sql(..., suppressTransaction: true)`. If you drop and recreate the table yourself, create the index again.

The statements below use the default schema (`warp`). On PostgreSQL they use the snake case naming convention (`UseSnakeCaseNamingConvention()`); on SQL Server and SQLite they use no naming convention. With another schema (`opt.Schema`) or naming convention, use the names your model gives them: see [Finding your table and column names](#finding-your-table-and-column-names).

## The job log by worker

**Speeds up:** the dashboard's worker page, which lists the log of one worker newest first. Without this index that read scans the whole job log; with it, the read is a seek on the worker. How much faster depends on the size of your job log: the gain was not measured as a figure.

**Costs:** each job writes several job log rows, and the rows a worker writes go into this index. Measured once, in Warp's performance workflow on PostgreSQL: about 3% more write-ahead log per job. The write cost on SQL Server and SQLite was not measured.

**Worth adding when** the worker page is slow on a large job log and you use it. The index holds only rows that carry a worker (`WorkerId IS NOT NULL`), so it stays smaller than the job log.

```sql
-- PostgreSQL: job log worker index
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_job_log_worker_id_timestamp ON warp.job_log (worker_id, timestamp) WHERE worker_id IS NOT NULL;
```

```sql
-- SQL Server: job log worker index
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_JobLog_WorkerId_Timestamp' AND object_id = OBJECT_ID(N'[warp].[JobLog]'))
    CREATE INDEX [IX_JobLog_WorkerId_Timestamp] ON [warp].[JobLog] ([WorkerId], [Timestamp]) WHERE [WorkerId] IS NOT NULL WITH (ONLINE = ON);
```

```sql
-- SQLite: job log worker index
CREATE INDEX IF NOT EXISTS "IX_JobLog_WorkerId_Timestamp" ON "JobLog" ("WorkerId", "Timestamp") WHERE "WorkerId" IS NOT NULL;
```

- **PostgreSQL:** `CREATE INDEX CONCURRENTLY` builds the index while the table stays readable and writable. It cannot run inside a transaction block. If it fails, it leaves an invalid index behind: drop it (`DROP INDEX CONCURRENTLY warp.ix_job_log_worker_id_timestamp;`) and run the statement again.
- **SQL Server:** `ONLINE = ON` keeps the table writable during the build. Enterprise and Developer editions, Azure SQL Database and Managed Instance have it. On other editions remove `WITH (ONLINE = ON)` and run the statement in a quiet window, since writes to the job log wait for the build. A filtered index needs `QUOTED_IDENTIFIER ON`, which SqlClient and SSMS set by default.
- **SQLite:** the build takes the database's write lock: run it when the application is idle.

## Statistic key prefixes (PostgreSQL)

**Speeds up:** the dashboard reads that ask for every statistic whose key starts with a prefix: the status page (the dropped-record counts), the queue metrics and the outcome history. They are `LIKE 'prefix%'` reads of the statistic table.

**Worth adding when** the statistic table is large (many applications, job types or adapters, and long retention tiers keep many rows), those pages are slow, **and** the database's collation is not `C`. Under any other collation PostgreSQL cannot use an ordinary text index, the primary key included, for `LIKE`, so each of those reads scans the table. Check the collation with:

```sql
SELECT datcollate FROM pg_database WHERE datname = current_database();
```

With the `C` collation, or a small table, leave it out. It costs one more index entry for every statistic row the counter fold inserts. Neither the gain nor the write cost was measured as a figure: what is checked is that the read uses the index instead of scanning the table. SQL Server and SQLite do not need it.

```sql
-- PostgreSQL: statistic key prefix index
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_statistic_key_prefix ON warp.statistic (key text_pattern_ops);
```

If the build fails, drop the invalid index (`DROP INDEX CONCURRENTLY warp.ix_statistic_key_prefix;`) and run the statement again.

Do not add the same index to the counter table. It is the most written table, the counter fold removes its rows continuously so it stays small, and its prefix reads are already cheap.

## Finding your table and column names

Your context's model has the names:

```csharp
var statistic = context.Model.FindEntityType(typeof(Warp.Core.Data.Entities.Statistic))!;
var schema = statistic.GetSchema();                           // "warp", or null for the default schema
var table = statistic.GetTableName();                         // "statistic" or "Statistic"
var column = statistic.FindProperty("Key")!.GetColumnName();  // "key" or "Key"
```

The same works for `Warp.Core.Data.Entities.JobLog` and its `WorkerId` and `Timestamp` properties. Without a naming convention the table and column keep their C# names, which PostgreSQL needs quoted: `ON "warp"."Statistic" ("Key" text_pattern_ops)`.

You can also ask the database, for example on PostgreSQL:

```sql
SELECT table_schema, table_name, column_name FROM information_schema.columns
WHERE table_name ILIKE 'statistic' OR table_name ILIKE 'job_log' OR table_name ILIKE 'joblog';
```
