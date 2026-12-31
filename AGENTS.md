# AGENTS.md — Warp

> The single source of instructions for AI agents working in this repository. `CLAUDE.md` imports it; the Gemini, Copilot, Cursor, Cline and Windsurf files only point here. The detail is in `.claude/rules/` (index below).

> **Using Warp in another project, not changing this one?** Read <https://moberghr.github.io/warp/llms.txt> (index) or <https://moberghr.github.io/warp/llms-full.txt> (full reference) instead. This file is for work inside this repository.

Distributed job processing and message queue library for .NET 10 and .NET 11. Provider-agnostic core + Postgres / SQL Server providers, and a single-host SQLite provider. Ships as `Warp.Mediator` (the in-memory mediator alone, no EF Core; Core depends on it), `Warp.Core` (includes durable outbound webhook delivery — `Warp.Core.Webhooks`, always-on, no opt-in), `Warp.Worker`, `Warp.Dashboard`, `Warp.Http` (inbound HTTP endpoints), `Warp.Adapters.Http` + `Warp.Adapters.Refit` (outbound service-call observability), `Warp.Bridge.Aws` (SQS / SNS message broker bridge), `Warp.Provider.PostgreSql`, `Warp.Provider.SqlServer`, `Warp.Provider.Sqlite` (single host).

## Critical rules (always apply)

- **§0.1 — IMPORTANT: NEVER push to remote without explicit approval.** Even with green CI. The engineer reviews the diff first.
- **§0.2 — IMPORTANT: NEVER add logic to the worker fetch/execute hot path.** New orchestration belongs in an `IServerTask`, not in `WarpWorkerService` or, in the default dispatcher mode, `WarpDispatcher` / `WarpDispatcherWorker` (§6.1).
- **§0.3 — NEVER raise `[TimedFact]` budgets to fix a flake.** Use the diagnostics infra to root-cause the race; 10s is the default for a reason (§4.4).
- **§0.4 — NEVER mock handlers, sleep in tests, or spray N jobs to test concurrency.** Use `BarrierSignal` to pin handlers and assert with `N=2` (§4.7).
- **§0.5 — NEVER inject `IServiceProvider` and NEVER use `InternalsVisibleTo` for addons.** Inject specific deps (or `IServiceScopeFactory` for scope creation); addons compose against Core's public API only (§2.4, §2.11).

## Domain model

Everything is a **Job** with a `Kind` discriminator (`Job=1, Message=2, Batch=3`). Messages and Batches are Jobs that spawn/group child jobs via `ParentJobId`. Workers are **pure executors** for `Kind=Job`; routing/orchestration lives in `IServerTask` implementations driven by `ServerTaskHost<TContext>`. In-memory `IRequest<T>` and `IStreamRequest<T>` go through `IMediator` and never touch the DB. Addons are opt-in (§2.11); background services, webhooks, queue metrics, error grouping and metrics retention tiers are base features, not addons.

## Build, test, format

- **Tools:** .NET 11 SDK (it builds both target frameworks) plus the .NET 10 runtime, Node.js 26, Docker. An older SDK cannot build the solution: packages and `Warp.Tests` target `net10.0;net11.0`. When files you did not touch report analyzer errors, compare `dotnet --list-sdks` with CI first.
- **Build:** `dotnet build src/Warp.slnx`. Warnings are errors. Building `Warp.Dashboard`, or anything that references it (`Warp.Tests` does), also runs `npm ci` (first time) and `npm run build` in `src/ui`.
- **Test:** `dotnet test --project src/tests/Warp.Tests/Warp.Tests.csproj -f net11.0`. Without `-f` it runs both frameworks, about 4–5 minutes each. Filters go after `--`: `-- --filter-trait "Category=NoDb"` (no Docker), `PostgreSql`, `SqlServer`, `Sqlite` (no database container, but its SQS bridge tests start Floci in Docker), `Sqs` (Floci); one class: `-- --filter-class "*MediatorTests*"`. **A filter that matches nothing still reports `failed: 0`: check `total:`.**
- **Format:** `dotnet format src/Warp.slnx --verbosity quiet`. From the repo root it fails without the solution path.
- **Dashboard UI (`src/ui`):** Vite, React 19, TypeScript, Tailwind + shadcn/ui, Zustand, TanStack Query and Table, Axios. `npm install && npm run dev` (Vite on localhost:5173, proxies `/warp` → `http://localhost:5104`; `--mode demo` serves demo data with no proxy). Tests: `npm test -- --coverage`, as CI runs it, with a coverage gate on `lib`, `stores`, `hooks` and `utils`. CI does not run `npm run lint`: run it yourself.
- **Two framework lines:** `net10.0` builds against EF Core 10 / Npgsql EF 10, `net11.0` against the 11.x line, through per-TFM `PackageReference` groups in each csproj. Use `#if NET11_0_OR_GREATER` only where an API differs. C# 14 on both (`src/Directory.Build.props`).
- **CI on a pull request** runs the newest stack only (`net11.0`; PostgreSQL 18, SQL Server 2025, SQLite, NoDb). `net10.0` and the older database versions run weekly and before a release (§4.3.1).

## Every change

- **Tests on every provider:** every new behavior asserts on Postgres, SQL Server and SQLite via the `[GenerateDatabaseTests]` source generator. A base opts out of SQLite only with `SkipSqlite = "reason"`.
- **Docs:** update `website/docs` for anything a user can see. A new page also goes into `website/sidebars.ts` and `website/static/llms.txt`; the docs build fails when `llms.txt` misses a page.
- **Branches, commits, hooks:** `git-workflow.md`.

## Rules index (`.claude/rules/`)

Section numbers (§x.y) are cited in code comments, workflows and design notes: never renumber them. Claude Code loads a rule when you open a file it covers. **With any other tool, or when you change an area from a file outside it, open the rule before you edit.**

- **Always:** `security.md` §1 · `git-workflow.md` §7
- **Any C#:** `coding-style.md` §3. **In `src/core`:** `architecture.md` §2 · `data-layer.md` §5 · `performance.md` §6.1–§6.8 · `project-specific.md` §8 conventions · `locking-and-loops.md` lock shapes, lossy pipelines, loops
- **Tests:** `testing.md` §4
- **Worker and server:** `performance-claiming.md` · `performance-worker.md` running and finalizing · `server-tasks.md` server tasks, leases, Orchestrator · `job-lifecycle.md` retention, cancel, recovery, outcome stats · `server-context.md` which DbContext does what
- **Providers and infrastructure:** `architecture-infra.md` DB push, dashboard push, pools, clock · `model-storage.md` Warp's columns · `bridging.md` SQS / SNS
- **Features:** `addons.md` concurrency, timeout, rate limit, circuit breaker · `recurring-jobs.md` · `sagas-and-background-services.md` · `source-generators.md`
- **Observability:** `observability.md` shared rules, then `adapters-and-endpoints.md`, `webhooks.md`, `client-observability.md`, `metrics.md` (with SLOs), `issues.md`, `applications-and-topology.md` (with traces)
- **Dashboard access:** `dashboard-security.md` · **Performance CI:** `performance-ci.md`

Read on demand:

- `.claude/references/design-notes/<section>-*.md`: why a §2, §6 or §8 rule exists, its measurements and guards. Read the note before you change that area.
- In `.claude/references/`: `coding-guidelines.md` (Moberg C# style), `quick-check-list.md` and `pre-commit-review-list.md` (before a commit), `architecture-principles.md` and `conventions.md` (audit snapshots of 2026-11-25; the rules win).
- `tasks/lessons.md`: dated log of past mistakes. Long, and old entries may be out of date: search it by keyword when you debug something odd.
