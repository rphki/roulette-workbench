# Workbench

A small local web app for operating and changing the Roulette repo. Operations starts and watches services. Development runs build, tests and change-spec work.

Behavior and acceptance are in `SPEC.md`. Layout is in `ARCHITECTURE.md`.

## Prerequisites

.NET 10 SDK, same pin as Roulette, and Git. Claude Code is used from `PATH`
or `~/.local/bin/claude`. The merge-request checks need `ci/check.sh` in the
Roulette repo, plus `jq` for its Claude review step. Semgrep and Docker/ZAP are
optional because completed sample reports are bundled for local flow testing.
Set `Roulette:RepoPath` in `appsettings.json` to the Roulette repo path.

The Workbench does not use `ci/mr.sh` from the Roulette repo. That script is a
separate way to run merge requests from the terminal. The Workbench has its own
implementation in `src/Workbench/MergeRequestManager.cs` and shares only the
checks in `ci/check.sh`.

## Run

From this repo root:

```text
dotnet restore
dotnet run --project src/Workbench --no-launch-profile -- --urls http://localhost:5100
```

Open `http://localhost:5100`. Stop with `Ctrl+C`.

The checked-in configuration points to:

- Roulette: `/Users/me/workspace/roulette`
- worktrees: `/Users/me/workspace/roulette-worktrees`

Start Game.Api from Operations before a real ZAP baseline scan. Use `FIX-00` to
smoke-test implementation, pipeline, review, and rejection without a CS ticket.
