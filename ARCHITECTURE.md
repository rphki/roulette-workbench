# Architecture · Workbench

Local web app that runs the Roulette services and takes changes to the Roulette repo through a pipeline. Behavior and acceptance are in `SPEC.md`. Roulette ports are in the Roulette `SPEC.md`.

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
| `change-specs/` | Specs for this app (`WB-*`, `FIX-*`). Development does not list them. |
| `runtime/` | Local runs, service logs and merge-request state. Git ignores it. |

## Port

| App | Port |
| --- | --- |
| Workbench | 5100 |

## Process model

- Entries in `services.json` name a project path relative to the Roulette repo, an optional port, start order and fixed args.
- Start with `dotnet run --project <project> --no-launch-profile -- --urls http://localhost:<port>`, plus the entry args.
- Stop kills the whole process tree for that service, including via PID file and port listeners when needed.
- Services keep running when the Workbench exits; the next Workbench run re-attaches via `runtime/services/<id>.pid`.
- Operations uses one SSE connection for status snapshots and log tails. Health checks run in parallel with a one-second timeout.
- A service with a port is healthy when `GET /health` returns 200.

## Components

| Component | Responsibility |
| --- | --- |
| `Program.cs` | Localhost-only API, static UI, SSE endpoints and fixed action routing |
| `ServiceManager` | Catalog filtering, process lifetime, health and service logs |
| `RunManager` | Serialized build/test runs and durable run results |
| `MergeRequestManager` | Worktrees, Claude actions, pipeline, diff and merge/reject |
| `ScanManager` | Semgrep/ZAP execution, report fallback, and FIX handover specs written into the Roulette `change-specs/` folder. Semgrep and ZAP triage each write one spec per finding Claude chooses to fix. |
| `WorkflowManager` | Loads and selects strict/lean approval policy |
| `SpecManager` | Lists open Roulette specs. Commits `change-specs/status.json` on Roulette `main` when a spec is approved or marked done, and commits a tracked spec removal when a ticket is deleted. |

The browser can submit only IDs already exposed by the app and fixed action
names. Process arguments are assembled server-side. Runtime state is under the
ignored `runtime/` tree:

```text
runtime/
  runs/<timestamp>-<action>/
  services/<id>.log
  scans/<timestamp>-<scanner>/
  mrs/<id>.json
  mrs/<id>/
```

## Merge-request lifecycle

Implementation creates `mr/<id>` from `main` and a worktree under the configured
sibling directory. Claude runs with that directory as its working directory.
The original `change-specs/<id>.md` and the implementation are committed on the branch before the sequential
pipeline. Its steps come from `ci/check.sh steps` in the Roulette worktree, and each step is
`bash ci/check.sh <step>` (WB-18). A step that changes the worktree's Git status fails.
Fix tickets are written by Claude into the branch's `change-specs/` and implemented in the
same worktree. Workbench commits use `--no-verify`, because the pipeline runs every check after them.

Update merges `main` into the branch. Only a merge that leaves unmerged files is
handed to Claude in the same worktree. A missing worktree or any other failure
before a conflict is a failed update, not a conflict (FIX-05). The pipeline is
reset and rerun after a successful update. Approval is accepted only when all
steps passed, no fix ticket is open, and the worktree still exists, and merges with `--no-ff` in
the main checkout. Approve and Reject then remove the worktree, the branch, and
the runtime record, so the row leaves the list.
