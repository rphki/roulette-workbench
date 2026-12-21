# FIX-07 · Repo paths without a local Mac folder

## Bug report

- After cloning on another machine, the Workbench does not find Roulette. Tickets, merge requests, services and scans fail.
- On Windows, the path `/Users/me/...` is not a valid folder. The Workbench creates worktrees under a wrong path or stops with an error.

## Analysis

`src/Workbench/appsettings.json` sets `Roulette:RepoPath` and `Roulette:WorktreesPath` to absolute paths on the machine of the developer:

```json
"RepoPath": "/Users/me/workspace/roulette",
"WorktreesPath": "/Users/me/workspace/roulette-worktrees"
```

`README.md` names the same paths as the “checked-in configuration”. `RouletteOptions` takes the values unchanged. `MergeRequestManager`, `ServiceManager` and `ScanManager` use them directly as the working directory.

Workbench and Roulette are sibling folders: `<workspace>/workbench` and `<workspace>/roulette`.

## Solution

- `appsettings.json` sets relative defaults: `RepoPath` = `../roulette`, `WorktreesPath` = `../roulette-worktrees`.
- Relative paths are resolved at startup against the Workbench repo, the folder with `Workbench.slnx`, independent of the current working directory. After that, only absolute, normalized paths are used everywhere.
- An absolute path in the configuration is still allowed, and so are the environment variables `Roulette__RepoPath` and `Roulette__WorktreesPath`.
- If `RepoPath` is missing or is not a Git repo, the page shows this with the resolved path instead of failing on the first action.
- `README.md` describes the sibling folders and how to set another path. The repo contains no personal path.

## Acceptance

- Outside `runtime/` and this spec, `grep -r "/Users/" .` finds nothing in the Workbench repo.
- With `workbench` and `roulette` as sibling folders, the Workbench starts without a configuration change, on macOS and Windows, from the repo folder and from `src/Workbench`.
- A merge request creates its worktree under `../roulette-worktrees/<id>`.
- With `Roulette__RepoPath` set to another folder, the Workbench works on that folder.
- A wrong `RepoPath` appears as a notice on the page with the resolved path.
- Build and tests pass.
