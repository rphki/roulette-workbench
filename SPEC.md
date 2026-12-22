# Workbench · Specification

## Goal

The workbench is a small local web app with two tabs:

- **Operations.** Start, stop, restart and watch the Roulette services and NPC instances: status, health, log.
- **Development.** Run work on the Roulette repo with one click: build and tests, implementation of change specs by Claude Code, merge requests, reviews, security scans and a simple pipeline.

The workbench is a playground for agentic CI/CD. It shows the steps of a pipeline with Claude Code in their simplest form, so that people can understand and change them. It is not a CI server.

The two repos show two ways of working:

- **Roulette is treated as product code.** Every change has a ticket, a branch, checks, a review and an approval.
- **The workbench is a tool.** It was built quickly with Claude Code, ticket by ticket, and changes are committed directly.

## Folder layout

```text
roulette/              the game, a monorepo
roulette-worktrees/    worktrees of merge requests, created by the workbench
workbench/             this app, its own Git repository
```

The workbench has its own repository because it creates branches and worktrees in the Roulette repo and merges them. The path to the Roulette repo is in `appsettings.json` under `Roulette:RepoPath`. It defaults to `../roulette`, a sibling folder of this repo, resolved against the Workbench repo folder. Absolute paths and the `Roulette__RepoPath` environment variable also work.

## Technology

- ASP.NET Core minimal API in C#. A `global.json` sets the same .NET SDK as in Roulette.
- One page, `wwwroot/index.html`, with plain JavaScript and no frontend framework.
- Live log through server-sent events.
- Port `http://localhost:5100`. The Roulette ports are in the Roulette `SPEC.md`.
- Start: `dotnet run --project src/Workbench --no-launch-profile -- --urls http://localhost:5100`.

## Limits

- The app binds only to `localhost`.
- A fixed catalog of actions. The browser picks an action and an ID from a list the app provides. The browser cannot send free commands or arguments. This also applies to services and NPC instances: they come only from the service catalog.
- The app creates branch names itself, with the pattern `mr/<id>`.
- Each run is stored in `runtime/runs/<time>-<action>/` with log, exit code and result. Git ignores `runtime/`.
- Claude runs headless (`claude -p`) with a fixed permission profile for each action. The options follow the current Claude Code documentation.

## Service catalog

`services.json` in the workbench repo lists what the “Operations” tab may start. Each entry has an ID, a display name, a project path relative to the Roulette repo, a port, a start order and fixed start arguments. An entry without a port is a worker.

```json
[
  { "id": "leaderboard", "name": "Leaderboard.Api", "project": "src/Leaderboard.Api", "port": 5102, "order": 1 },
  { "id": "game", "name": "Game.Api", "project": "src/Game.Api", "port": 5101, "order": 4 },
  { "id": "npc-cautious", "name": "NPCs cautious", "project": "src/Npc.Worker", "order": 5,
    "args": ["--Npc:GameUrl=http://localhost:5101", "--Npc:Name=cautious", "--Npc:Count=2", "--Npc:Strategy=cautious"] }
]
```

- The workbench hides entries whose project does not exist in the current Roulette state. This way, one catalog fits every Git state.
- Services always run from the main Roulette checkout, never from a worktree. The fixed ports allow only one instance per service.
- Start with `dotnet run --project <project> --no-launch-profile -- --urls http://localhost:<port>`, plus the fixed arguments of the entry. Entries that share a project, such as the NPC profiles, build it one after another first and then start with `--no-build` (FIX-08).
- Stop ends the whole process tree (`Process.Kill(entireProcessTree: true)`) for the selected service. Services are not auto-stopped when the Workbench process exits.
- `Ctrl+C` in the Workbench terminal does not end the services (FIX-08). On macOS and Linux, a shell with `trap` starts them. On Windows, they get their own hidden console.
- The Workbench persists service PIDs under `runtime/services/<id>.pid` and re-attaches to still-running processes on restart.
- Each process writes its log to `runtime/services/<id>.log`.
- Operations watches every service on one server-sent event stream: status snapshots and a short tail of new log lines (WB-05, FIX-03). It does not open a stream per service and does not replay whole historical files.
- A service with a port has three states: stopped, running (the process exists) and healthy (`GET /health` returns 200). The page shows `starting` or `stopping` as soon as the button is clicked, until the next snapshot catches up. For a worker, the workbench shows whether the process runs. Above the buttons it shows the hour and a round number for the latest bet: the time is muted, and `Round n` is the nth distinct round id seen for that table during that local hour (WB-12).

## Change specs and merge requests

- The Workbench does not call `ci/mr.sh` in the Roulette repo. That script is a second, separate way to run a merge request from the terminal. The Workbench runs branch, worktree, implementation, merge, and reject in `MergeRequestManager.cs`. From the Roulette repo it uses only `ci/check.sh` for the checks.
- Development lists open Markdown specs in the Roulette repo’s `change-specs/` (`Roulette:RepoPath`). A ticket is open when `change-specs/status.json` has no `done: true` entry for its id (WB-13). Roulette tickets keep their number (`CS-02`). Specs created by triage are named `FIX-01`, `FIX-02` and so on and are written into that same Roulette folder (FIX-04). Tickets for the workbench itself stay in this repo’s `change-specs/` and are not listed there. The ticket title opens that spec rendered as Markdown: headings, lists, emphasis, links, tables, and fenced code (WB-15). HTML in the file is shown as text. Merge-request notes, diffs, and logs stay plain text.
- `approved` and `done` are committed in that status file on Roulette `main`. Approve sets `approved`. Done, including after a merge request is approved, sets both. Hand-finished work uses the same file, as described in the Roulette `AGENTS.md`. The trash icon deletes an open ticket (WB-16). An untracked file disappears without a commit. A tracked file, or a status entry already on `main`, is removed in one commit. Delete waits until an open merge request for that ticket is rejected.
- When a spec is implemented, the branch commits the original `change-specs/<id>.md` (WB-16). The Workbench removes that file from the main checkout when it was untracked, so the merge does not collide with it. Reject copies it back, untracked, before it removes the worktree. Approve merges it onto `main` at that same path. Triage still only writes the file. Specs already merged under `changes/` stay there.
- A merge request is a branch `mr/<id>` with a worktree, a description, a diff against `main` and a status. While it is open, the workbench keeps the status in `runtime/mrs/<id>.json`.
- “Approve” runs `git merge --no-ff mr/<id>` in the main Roulette checkout and then removes the worktree, the branch, and that runtime record. The row leaves the list (FIX-05).
- “Reject” copies an untracked spec back into the main checkout, then removes the worktree, the branch, and the runtime record without a merge. The merge-request row leaves the list and the ticket returns (FIX-05, WB-16).

## Behavior in detail

The numbers in brackets name the ticket in `change-specs/` that added a behavior.

- Operations controls the four APIs and two independent NPC profiles from
  `services.json`. Missing projects are hidden. Status distinguishes stopped,
  running, and healthy. One Operations SSE stream carries those snapshots and
  the log tails in `runtime/services/`.
- Development runs one concurrent build or test action of each type and streams
  its stored run log. Semgrep and ZAP scans save JSON reports and fall back to
  completed reports under `samples/` when the external tool cannot produce one.
- Scan triage invokes Claude with a visible read-only profile when available.
  The Workbench, not Claude, writes `FIX-nn.md` into the Roulette repo’s
  `change-specs/`. Development lists that folder, not the workbench’s own
  `WB-*` and `FIX-*` tickets (FIX-04). Done tickets stay in the folder and
  drop off the Development list (WB-13). A triage click starts one run of that
  kind and streams its log in the same card as build and scans. New tickets
  appear when the run finishes (FIX-06).
- ZAP triage (WB-14) and Semgrep triage (WB-17) ask Claude to read the latest
  report and the Roulette code and to accept or reject each finding with a
  reason. The Workbench writes one `FIX-nn.md` per finding Claude wants fixed.
  The ticket text is Claude’s: what is wrong, the evidence, the change, and
  acceptance criteria that name a regression test. Rejected findings stay in
  the run log. If the Claude CLI is missing or exits without a decision, that
  triage writes its prepared sample spec instead.
- The source line of a ticket names the scan run, for example
  `20261222-032750367-semgrep`, or “bundled sample report”. The report itself
  stays in `runtime/scans/<run>/` and is not part of any repo.
- Tickets contain no local paths, because they are committed to the Roulette
  repo (FIX-10). Paths inside the repo become relative, the home folder
  becomes `~`. Roulette does not know where the Workbench is.
- Implement creates `mr/<id>` and a sibling worktree, commits the original
  `change-specs/<id>.md` on that branch, invokes Claude with the worktree
  implementation profile, and runs the checks (WB-16, WB-18). If Claude fails,
  the merge request is failed and nothing is committed.
- The checks come from the Roulette repo (WB-18). The pipeline asks
  `bash ci/check.sh steps` for its steps and runs `bash ci/check.sh <step>` for
  each, in order, in the worktree. Exit code 0 is green. The first red step
  blocks the rest. On Windows, Bash is the one from Git for Windows, never the
  WSL Bash (FIX-08). A missing Bash, `ci/check.sh` or tool is red. “Run checks” runs
  them again. On a red step, “Fix ticket” lets Claude read the log and write
  `change-specs/FIX-nn.md` into the branch; “Implement fix” implements it in
  the same worktree, commits, and runs the checks again. Approval marks those
  fix tickets done too. The trash icon deletes an open ticket. An untracked
  ticket goes away without a commit. Reject puts that untracked spec back.
- Merge requests show their diff and pipeline. They support parallel worktrees,
  run checks again, fix tickets, update from main with Claude conflict resolution, rejection,
  and `--no-ff` approval. Approval is disabled unless every pipeline step passed
  and the worktree still exists. Checks, fix, update, and reject are disabled when
  the worktree is gone. Only a merge that leaves unmerged files is a conflict.
  Approve and reject drop the row (FIX-05).
- `workflow.json` supplies `lean` and `strict` variants. Strict pauses for spec
  approval before implementation. Merge always needs a person: the variants
  set only the spec approval, and no setting turns off merge approval.
  Spec approvals are committed in `change-specs/status.json` on Roulette
  `main`.
- Development shows one card per open ticket (WB-19). The open spec and its
  merge request `mr/<id>` are the same card, so Implement does not move the
  work to another list. The card stays until the merge request is approved or
  rejected. Five fixed stations run across the card: Spec, Approve spec,
  Implement, Checks, Merge. Approve spec and Merge carry a person icon. In the
  lean workflow Approve spec is dashed with “not required in lean”. Each
  station is done (green, check), running (blue), waiting for a person
  (yellow), failed (red, cross), or not reached yet (grey). Spec says where
  the ticket came from (“Triage · ZAP”, “Triage · Semgrep”, “written by
  hand”). Implement says how many files the branch changed, without
  `change-specs/`, and the latest fix ticket (“+ fix FIX-04”). Checks lists
  the steps in the order `ci/check.sh steps` returns them, with passed,
  failed, running, pending, or skipped. The page has no fixed step names. A
  status line under the stations says the current state in plain words. One
  primary button offers the next step: Approve spec, Implement, Write fix
  ticket, Implement fix, Update from main, Approve merge, or Run checks after
  a step that stopped when the Workbench restarted. Small buttons on the right
  open the spec, the diff, the fix ticket, and the full log of the red step,
  and run checks, update from main, reject, mark done, or delete. Reject and
  delete ask for confirmation first. A red step shows the end of its log on
  the card, and a step that changed files says so. After a fix ticket the
  header shows “round n”, where round 1 is the first implementation.
- A line at the top of Development and a count on the Development tab list
  every ticket that waits for a person: approve spec, merge, fix after a red
  step, implement a written fix ticket, resolve a conflict with main, or look
  at a failed implementation or a stopped step. A ticket that is only ready to
  implement is not counted. The page polls every three seconds, on both tabs.
- Triage shows the label “read-only” on the scan card and on the Spec station
  of a triage ticket. Implement shows “worktree profile”. The full permission
  profile cards sit in a collapsed section at the bottom of Development.
- For the card the API adds: `origin` and `originLabel` on specs and merge
  requests (read from the spec’s `## Source` section), `title`, `round`,
  `fixIds`, `changedFiles`, and `activity` (the background action that is
  running) on merge requests, plus `GET /api/mrs/{id}/spec` for a spec that
  has moved into the worktree and `GET /api/mrs/{id}/log` for the whole log of
  the first red step.

The Claude CLI is resolved from `PATH`, then at `~/.local/bin/claude`. The
review step is `ci/review.sh` in the Roulette repo. The pipeline fails a step
that changes files in the worktree.

ZAP runs the stable container against `http://host.docker.internal:5101`.
Game.Api must already be running for a real baseline scan.
