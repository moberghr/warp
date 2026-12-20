---
sidebar_position: 6
---

# PostgreSQL

Notes for running Warp on PostgreSQL beyond what the [configuration](./configuration.md) and [connection pooling](./connection-pooling.md) pages cover.

## Optional: an index for prefix reads of statistics

Warp's folded statistics live in one table (`Statistic`, `statistic` with the snake case naming convention), keyed by a text key such as `stats:succeeded` or `warpsys:records-dropped:adapter:h1:...`. Several dashboard reads ask for every key that starts with a prefix: the status page (the dropped-record counts), the queue metrics and the outcome history. They are `LIKE 'prefix%'` reads.

On a database whose collation is not `C`, the table's primary key cannot serve such a read: PostgreSQL can use an ordinary text index for `LIKE` only under the `C` collation. Each of those reads then scans the whole statistic table. Check the collation with:

```sql
SELECT datcollate FROM pg_database WHERE datname = current_database();
```

**When it is worth adding:** a large statistic table (many applications, job types or adapters, and long retention tiers keep many rows) in a database whose collation is not `C`, where the status page or queue metrics are slow. With the `C` collation, or a small table, leave it out. It costs one more index entry for every statistic row the counter fold inserts.

The index is not part of Warp's model. **EF does not manage it**: no migration creates it, and no migration drops it. Create it once, by hand or in a migration of your own with `migrationBuilder.Sql(..., suppressTransaction: true)`; if you drop and recreate the statistic table yourself, create the index again.

With the default schema (`warp`) and the snake case naming convention (`UseSnakeCaseNamingConvention()`), the statement is:

```sql
-- PostgreSQL: statistic key prefix index
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_statistic_key_prefix ON warp.statistic (key text_pattern_ops);
```

Without a naming convention the table and column keep their C# names, quoted: `ON "warp"."Statistic" ("Key" text_pattern_ops)`. With another schema (`opt.Schema`) or naming convention, use the names your model gives them. Your context's model has them:

```csharp
var statistic = context.Model.FindEntityType(typeof(Warp.Core.Data.Entities.Statistic))!;
var schema = statistic.GetSchema();                           // "warp", or null for the default schema
var table = statistic.GetTableName();                         // "statistic" or "Statistic"
var column = statistic.FindProperty("Key")!.GetColumnName();  // "key" or "Key"
```

or the database: `SELECT table_schema, table_name, column_name FROM information_schema.columns WHERE column_name ILIKE 'key' AND table_name ILIKE 'statistic';`.

`CREATE INDEX CONCURRENTLY` builds the index while the table stays readable and writable. It cannot run inside a transaction block. If it fails, it leaves an invalid index behind: drop it (`DROP INDEX CONCURRENTLY warp.ix_statistic_key_prefix;`) and run the statement again.

Do not add the same index to the counter table (`Counter`). It is the most written table, its rows are folded away continuously so it stays small, and its prefix reads are already cheap.
