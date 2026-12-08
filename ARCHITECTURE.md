# Architecture · Workbench base

Throwaway local tool for work on the Roulette repo. Behavior and acceptance are in `SPEC.md`. Roulette ports are in the Roulette `SPEC.md`.

## Layout next to this repo

```text
roulette/              the game, its own Git repository
roulette-worktrees/    worktrees of merge requests, created by this app
workbench/             this app, its own Git repository
```

This repo does not reference Roulette as a project. It starts Roulette processes with `dotnet run` and runs Git in the path from `Roulette:RepoPath`.

## Project

| Path | Role |
| --- | --- |
| `src/Workbench` | ASP.NET Core minimal API and static page |
| `wwwroot/index.html` | One page, plain JavaScript, no frontend framework |
| `services.json` | Catalog of processes the Operations tab may start |
| `change-specs/` | Specs this app implements |
| `runtime/` | Local runs, service logs and merge-request state. Git ignores it. |

## Port

| App | Port |
| --- | --- |
| Workbench | 5100 |

## Process model

- Entries in `services.json` name a project path relative to the Roulette repo, an optional port, start order and fixed args.
- Start with `dotnet run --project <project> --no-launch-profile -- --urls http://localhost:<port>`, plus the entry args.
- Stop kills the whole process tree. When this app exits, it stops every process it started.
- A service with a port is healthy when `GET /health` returns 200.
