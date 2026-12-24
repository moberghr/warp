@AGENTS.md

# Claude Code notes

- Rules in `.claude/rules/` with `paths:` load when you open a file they cover. `security.md` and `git-workflow.md` load in every session. If you plan a change before opening the files, read the matching rule from the index above first.
- Add new rule text to the narrowest file that fits, keep the `§x.y` number, and put history and measurements in a design note. Keep every file under 40,000 characters.

## Skill Routing

| What you need | Skill | When |
|---|---|---|
| Build a feature | `/mtk <description>` | New endpoints, addons, multi-file work |
| Quick fix | `/mtk fix <description>` | Bug fixes, 1–3 file changes |
| Pre-commit check | `/mtk review before commit` | Before every commit |

<!-- mtk-setup: v7.10.2
     coding-guidelines: moberghr/coding-guidelines@4043387ca2c70ed0cd76e005861f5c471908c3bb
     generated: 2026-06-03T00:00:00Z -->
