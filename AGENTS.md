# Agent instructions · Workbench

Read `SPEC.md` for behavior and acceptance. Read `ARCHITECTURE.md` before changing how this app talks to the Roulette repo or starts processes.

## Stack

- .NET 10 SDK from `global.json` (`rollForward`: `latestFeature`)
- ASP.NET Core minimal API, one page in `wwwroot`, no frontend framework
- Same SDK pin as Roulette. Do not raise it to .NET 11

## Commands

```text
dotnet --version
dotnet restore
dotnet test
dotnet format --verify-no-changes
```

Start from this repo root:

```text
dotnet run --project src/Workbench --no-launch-profile -- --urls http://localhost:5100
```

## Change specs

- Tickets for this app are `change-specs/WB-<nn>.md` and `change-specs/FIX-<nn>.md`.
- Roulette tickets (`CS-*`) belong in the Roulette repo under `change-specs/`, not here.

## Boundaries

- Bind only to `localhost`.
- The browser picks an action and an ID from lists this app provides. It cannot send free commands or arguments.
- Branch names are `mr/<id>`. The app creates them.
- Worktrees live in the sibling folder `roulette-worktrees/`, not inside this repo.
- Services always start from the main Roulette checkout, never from a worktree.
- Set `Roulette:RepoPath` in `appsettings.json` to the Roulette repo path.
- Do not commit files under `runtime/`.

## After a change

```text
dotnet test
dotnet format --verify-no-changes
```
