# Contributing to Warp

Thanks for helping. Bug reports, documentation fixes and pull requests are all welcome.

## Before you start

- **A bug or a small fix:** open a pull request directly.
- **A new feature or a change in behaviour:** open an [issue](https://github.com/moberghr/warp/issues) first, so the design can be agreed before you write the code.
- **A security problem:** do not open an issue. See [SECURITY.md](SECURITY.md).

## Set up

You need the .NET 11 SDK and the .NET 10 runtime (the packages and tests target `net10.0;net11.0`), Docker (the database tests start PostgreSQL and SQL Server containers) and Node.js 22, which builds the dashboard and the docs site.

The dashboard's built files (`src/core/Warp.Dashboard/dist`) are not committed. Building `Warp.Dashboard`, or anything that references it such as the test project, runs `npm install` (first time only) and `npm run build` in `src/ui` and embeds the result, so the first build needs Node.js and network access. Visual Studio skips that UI build once `dist/index.html` exists; run `npm run build` in `src/ui` to refresh the dashboard there.

```bash
dotnet build src/Warp.slnx

# All tests on both target frameworks, about 5 minutes per framework
dotnet test --project src/tests/Warp.Tests/Warp.Tests.csproj

# One framework and one category (NoDb, PostgreSql or SqlServer)
dotnet test --project src/tests/Warp.Tests/Warp.Tests.csproj -f net11.0 -- --filter-trait "Category=NoDb"

# Dashboard, on :5173
cd src/ui && npm install && npm run dev

# Docs site
cd website && npm install && npm start
```

| Folder | Contents |
|---|---|
| `src/core` | The libraries and the PostgreSQL and SQL Server providers |
| `src/ui` | The dashboard (React) |
| `src/tests` | The test suite |
| `src/benchmarks` | Benchmarks and the Hangfire comparison |
| `src/demo` | Demo applications |
| `website` | The docs site (Docusaurus) |

## What a pull request needs

- **A clean build.** Warnings are errors, and StyleCop, Roslynator, SonarAnalyzer and Meziantou all run in the build. Run `dotnet format --verbosity quiet` before you commit.
- **Tests on both databases.** Write one abstract test class with `[GenerateDatabaseTests]`; the generator produces the PostgreSQL and SQL Server versions.
- **What CI runs.** A pull request is tested on the newest stack only: `net11.0` on NoDb, PostgreSQL 18 and SQL Server 2025. The full matrix (`net10.0` and `net11.0`, each on PostgreSQL 17 and 18, SQL Server 2022 and 2025, and NoDb) runs weekly, before every release (a release is not packed unless it is green), and on demand from Actions > Test. If your change touches something version-specific (EF Core 10 vs 11, an older database), run that row locally with `-f net10.0` and `WARP_TEST_POSTGRES_IMAGE` / `WARP_TEST_SQLSERVER_IMAGE`, or start the full workflow on your branch.
- **Deterministic tests.** No `Task.Delay`, no mocked handlers, and no raising a `[TimedFact]` budget to get past a flaky test. Find the race.
- **Docs for anything a user can see.** Update the page under `website/docs`. If you add a page, add it to `website/sidebars.ts` and `website/static/llms.txt`; the docs build fails if `llms.txt` is missing a page.
- **One concern per pull request**, on a branch named like `fix/short-description` or `feat/short-description`, with commit messages in the imperative ("Add retry jitter").

## Design rules that reviews check

These are the ones that most often send a pull request back:

- Workers only fetch and execute jobs. Orchestration belongs in an `IServerTask`, not in the worker's fetch and execute path.
- No raw SQL in `Warp.Core`. Provider-specific SQL lives in the provider packages.
- Add-ons build on Core's public API. No `InternalsVisibleTo`, and no injected `IServiceProvider`.
- Production code takes time from `TimeProvider`, never `DateTime.UtcNow`.
- New enums start at 1.

The full set is in [`CLAUDE.md`](CLAUDE.md) and [`.claude/rules/`](.claude/rules), which are written for coding agents and are just as accurate for people. If you work with a coding agent, [`AGENTS.md`](AGENTS.md) is the short version.

## Licence

Warp is MIT licensed. By contributing you agree that your contribution is released under the same [licence](LICENSE).
