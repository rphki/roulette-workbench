# Workbench

A small local web app for operating and changing the Roulette repo. Operations starts and watches services. Development runs build, tests and change-spec work.

Behavior and acceptance are in `SPEC.md`. Layout is in `ARCHITECTURE.md`.

## Prerequisites

.NET 10 SDK, same pin as Roulette, and Git. Claude Code is used from `PATH`
or `~/.local/bin/claude`. The merge-request checks need `ci/check.sh` in the
Roulette repo, plus `jq` for its Claude review step. Semgrep and Docker/ZAP are
optional because completed sample reports are bundled for local flow testing.
The Workbench expects the Roulette repo and this repo as sibling folders:

```text
workspace/
  roulette/
  roulette-worktrees/   created by the Workbench
  workbench/            this app
```

The checked-in `appsettings.json` uses relative paths (`../roulette` and
`../roulette-worktrees`) that resolve against this repo folder, so no config
change is needed for that layout. To point at a different checkout, set
`Roulette:RepoPath` and `Roulette:WorktreesPath` in `appsettings.json`, or the
`Roulette__RepoPath` and `Roulette__WorktreesPath` environment variables. Both
accept absolute paths. If the configured path is missing or not a Git repo, the
page shows the resolved path.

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

Start Game.Api from Operations before a real ZAP baseline scan. Use `FIX-00` to
smoke-test implementation, pipeline, review, and rejection without a CS ticket.

## Checks on GitHub

The `checks` workflow builds and checks the repo on Linux and Windows. It never
runs on a push. Start it in the Actions tab with "Run workflow" or with
`gh workflow run checks.yml`. It also runs when a release is published.
