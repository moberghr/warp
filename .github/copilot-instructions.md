# Copilot Instructions

The instructions for this repository are in `AGENTS.md` in the repository root: build and test commands, and an index of the detailed rules in `.claude/rules/`. Read it first if you can open files.

The critical rules are repeated here for Copilot features that see only this file. `AGENTS.md` is the source: change them there first.

## Critical Rules

- **§0.1 — IMPORTANT: NEVER push to remote without explicit approval.** Even with green CI. The engineer reviews the diff first.
- **§0.2 — IMPORTANT: NEVER add logic to the worker fetch/execute hot path.** New orchestration belongs in an `IServerTask`, not in `WarpWorkerService` or, in the default dispatcher mode, `WarpDispatcher` / `WarpDispatcherWorker` (§6.1).
- **§0.3 — NEVER raise `[TimedFact]` budgets to fix a flake.** Use the diagnostics infra to root-cause the race; 10s is the default for a reason (§4.4).
- **§0.4 — NEVER mock handlers, sleep in tests, or spray N jobs to test concurrency.** Use `BarrierSignal` to pin handlers and assert with `N=2` (§4.7).
- **§0.5 — NEVER inject `IServiceProvider` and NEVER use `InternalsVisibleTo` for addons.** Inject specific deps (or `IServiceScopeFactory` for scope creation); addons compose against Core's public API only (§2.4, §2.11).
