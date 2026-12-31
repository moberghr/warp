---
paths:
  - "src/core/**/*.cs"
---

# Data layer

> §5.12 and §5.13 (who owns the storage of Warp's columns, time columns) are in `model-storage.md`. Read it before you add or change an entity, a property or a model convention.

- **§5.1** No raw SQL in `Warp.Core`. All queries use EF Core LINQ. **Exception:** provider-native APIs are allowed inside the provider packages (`src/core/providers/Warp.Provider.PostgreSql/` — LISTEN/NOTIFY via `NpgsqlConnection`, row-lock SQL via `FromSqlRaw`; `src/core/providers/Warp.Provider.SqlServer/` — Service Broker via `SqlConnection`, row-lock SQL; `src/core/providers/Warp.Provider.Sqlite/` — single-writer statements, `json_each`). `Warp.Core` must not reference `Npgsql`, `Microsoft.Data.SqlClient` or `Microsoft.Data.Sqlite`. **Second exception:** `WarpPartialIndexes` (`Warp.Core.Data`) builds the job table's index FILTER predicates as SQL fragments (`HasFilter`, column names quoted with double quotes, states as integer literals, §6.15) — EF Core has no LINQ form for an index filter. They are model metadata, never executed as a query from Core; do not add any other SQL text to Core on the strength of it.
- **§5.2** No `_context.Set<>()` subqueries inside `.Select()` projections. Use **navigation properties** or **two-step fetch** (query IDs first, then load related data). EF Core generates broken SQL for subqueries inside projections.
- **§5.3** `AsNoTracking()` on read-only queries. `.Select()` projections over `.Include()` for reads — only load full entities when updating.
- **§5.4** EF Core entity configurations applied via `WarpModelCustomizer` (auto-registered by `AddWarp`). Configurations do **not** call `.ToTable()` — schema is set via `entity.Metadata.SetSchema()` so EF Core naming conventions (e.g., `UseSnakeCaseNamingConvention()`) can transform table/column names freely without re-pinning.
- **§5.5** DbContext lifetime is `Scoped`. Never register as `Transient` — the outbox pattern requires the publisher and application code to share the same DbContext instance within a scope.
- **§5.6** Default schema is `"warp"`. Configurable via `WarpConfiguration.Schema`. Set to `null` for the database's default schema.
- **§5.7** `TimeProvider` for all timestamps in production code. Never `DateTime.UtcNow` outside of test code. Registered as `TryAddSingleton(TimeProvider.System)` in `AddWarp` so test fakes can override it.
- **§5.8** One `SaveChanges` per handler / operation. Services should not call `SaveChanges` — the caller saves. **Deliberate exceptions:** `RateLimitStore` and `CircuitBreakerStore` commit inside the pipeline scope because the addon must persist live state before yielding to the handler (capture-save-fire pattern, with clear-tracker-on-conflict). `AddOrUpdateRecurringJob` also saves inside its own lock — race-protection trumps §5.8 there.
- **§5.9** Add entities to the context just before `SaveChanges`, not at the top of the method.
- **§5.10** Use async EF Core methods (`ToListAsync`, `FirstOrDefaultAsync`, `SaveChangesAsync`). Pass `CancellationToken` through.
- **§5.11** Row-level locking goes through the `IWarpSqlQueries.LockXAsync` methods (§1.4), which the provider packages implement with their own lock SQL (`FOR NO KEY UPDATE` on Postgres / `WITH (UPDLOCK, ROWLOCK)` on SQL Server). The older `TagWith(InterceptorConstants.RowLockTable*)` + interceptor pattern was removed — do not reintroduce it; a row-locked fetch on a new table gets a new `LockXByYAsync` method on every provider.
