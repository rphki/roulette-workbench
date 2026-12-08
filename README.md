# Workbench

A small local web app for operating and changing the Roulette repo. Operations starts and watches services. Development runs build, tests and change-spec work.

Behavior and acceptance are in `SPEC.md`. Layout is in `ARCHITECTURE.md`.

## Prerequisites

.NET 10 SDK, same pin as Roulette. Git. Claude Code for headless runs later. Set `Roulette:RepoPath` in `appsettings.json` to the Roulette repo path.

## Run

From this repo root:

```text
dotnet restore
dotnet run --project src/Workbench --no-launch-profile -- --urls http://localhost:5100
```

Open `http://localhost:5100`. Stop with `Ctrl+C`.
