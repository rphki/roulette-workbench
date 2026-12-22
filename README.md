# Roulette Workbench

**A playground for trying out agentic CI/CD with C# and Claude Code. Part 2 of 2.**

What happens when an AI agent becomes part of a delivery pipeline? Which steps can it do, how do we check its work, and where does a person decide? This project lets you try that on your own machine, with a small app you can break without worry.

It consists of two repos:

| Repo | What it is | What you can explore |
| --- | --- | --- |
| [roulette](https://github.com/rphki/roulette) | the sample app: a play-money game made of small .NET services | how a C# app with a backend and microservices is built |
| **roulette-workbench** (this repo) | a local web app that runs the game and changes it | operating services, and a pipeline with Claude Code in it |

The game is small enough to understand and complex enough to have real problems: several services, a database, logins, bookings that must not happen twice.

This is a starting point, not a product. Take it, change it, and use it as a base for your own experiments. You should know the basics of Git and the terminal. You do not need experience with Claude Code.

## The two tabs

### Operations: run the game

Start, stop and restart each service and the computer players. See their health and follow their logs live.

![The Operations tab: six cards with status, buttons and live log, one for each service and group of computer players](docs/operations.png)

### Development: change the game

Every change is a ticket: a short Markdown file that says what to change and how to check it. The tab shows one card per open ticket and takes it from the text to the merge.

![The Development tab: a ticket with all checks passed, waiting for a person to merge it](docs/development.png)

## How the pipeline works

```mermaid
flowchart LR
    idea[You write a ticket] --> approve{{You approve it}}
    scan[Semgrep or ZAP scan] --> triage[Claude triages the findings]
    triage -->|one ticket per finding to fix| approve
    approve --> implement[Claude implements it on a branch]
    implement --> checks[Checks: build, test, Semgrep, Claude review]
    checks -->|green| merge{{You read the diff and merge}}
    checks -->|red| fix[Claude writes a fix ticket]
    fix -->|you start the fix| implement
```

**The checks are a plain shell script.** It is [`ci/check.sh`](https://github.com/rphki/roulette/blob/main/ci/check.sh) in the roulette repo. The Workbench runs its steps one by one and stops at the first red one. A CI system such as GitHub Actions, Azure Pipelines or Jenkins can call the same script. Once you understand it here, you can carry the idea over to your own system.

**Claude Code runs headless.** The scripts and the Workbench start it with `claude -p`: one prompt in, one result out, no chat. Each step has its own permissions:

| Step | What Claude may do | Who decides what happens next |
| --- | --- | --- |
| Triage a scan | read the report and the code | you: each accepted finding is only a ticket |
| Implement a ticket | edit files, run `dotnet` and `ci/check.sh` | the checks |
| Review the change | read the code and the Git history | the script: a blocking finding makes the step red |
| Write a fix ticket | read the log, the code and the Git history | you: read the ticket, then start the fix |
| Resolve a merge conflict | edit files, run `dotnet` | the checks |

**A person merges.** The merge button works only when every check is green, and no setting turns the approval off.

To see how a step is built, start with [`ci/review.sh`](https://github.com/rphki/roulette/blob/main/ci/review.sh): a complete headless Claude run in about 30 lines. The other calls are in [`MergeRequestManager.cs`](src/Workbench/MergeRequestManager.cs) and [`ScanManager.cs`](src/Workbench/ScanManager.cs).

## Things to try

Do the [setup](#set-it-up) first. The experiments go from simple to the full loop.

**1. Run the game.** Click “Start all” in Operations, open the game and play a round. Watch the logs while the computer players bet.

**2. Stop a service.** Stop `Leaderboard.Api` and look at the game. It keeps running and shows “Leaderboard unavailable”. Start the service again. The game reports the finished rounds it could not deliver.

**3. Let Claude make a change.** Write a small ticket as `change-specs/CS-29.md` in the roulette repo:

```text
# CS-29 · Limit the leaderboard

## Change

The leaderboard on the page shows only the ten best players.

## Acceptance

With twelve players, the page shows ten. `dotnet test` passes.
```

Approve it in Development, click “Implement” and wait for the checks. Then read the diff and decide: “Approve merge” or “Reject”.

**4. Turn a check red.** Before you merge a ticket, break something in its worktree. In `roulette-worktrees/CS-29/src/Game.Api/Betting/BettingRules.cs`, change `stake * 35` to `stake * 36`. Click “Run checks”: the test step fails. Click “Write fix ticket” and read what Claude found. “Implement fix” repairs it and runs the checks again.

**5. From a scan to a fix.** Click “Run Semgrep” or “Run ZAP baseline”. Semgrep reads the code, ZAP tests the running game from the outside. Then click the triage button. Claude decides for each finding whether it needs a fix, and gives a reason in the log. Take one of the new `FIX` tickets to the merge, and scan again.

**6. Change the pipeline itself.** Add a formatting step to `ci/check.sh` in the roulette repo: a function `step_format` that runs `dotnet format --verify-no-changes`, and the name `format` in `STEPS` and in the last `case` line. Commit it on `main`. The next ticket shows the new step, without any change in the Workbench.

More ideas:

- Change the review prompt in `ci/review.sh`. Does Claude find more, or only complain more?
- Switch the workflow from `strict` to `lean`. What do you lose without the approval of the ticket?
- Give Claude fewer permissions for a step. What stops working?
- Point the Workbench at a .NET project of your own.

## Set it up

You need:

| Tool | Needed for |
| --- | --- |
| Git and the .NET 10 SDK | everything. This is enough for Operations. |
| [Claude Code](https://code.claude.com/docs), signed in | implementing, reviewing, triage |
| `jq` and `semgrep` | the full checks |
| Docker | the ZAP scan, optional |

Without Semgrep or Docker, the scans use the sample reports in [`samples/`](samples/).

**Windows:** install [Git for Windows](https://git-scm.com/download/win). The checks run in its Bash, not in the WSL Bash. Claude Code must be installed as `claude.exe`, as its native installer does.

**.NET 10, not 11.** `global.json` accepts any 10.0 SDK. A newer major version such as .NET 11 does not work, but it can be installed next to .NET 10.

- **Any system:** the installer from [dotnet.microsoft.com](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- **Windows:** `winget install Microsoft.DotNet.SDK.10`
- **macOS with Homebrew:** `brew install dotnet@10`. Plain `brew install dotnet` installs .NET 11. Homebrew does not put `dotnet@10` on the `PATH`, so add this line to `~/.zshrc`:

  ```text
  export PATH="$(brew --prefix dotnet@10)/bin:$PATH"
  ```

Clone both repos side by side, in a folder outside other projects. Claude Code also loads a `CLAUDE.md` from parent folders, and its rules would apply here too:

```text
git clone https://github.com/rphki/roulette.git
git clone https://github.com/rphki/roulette-workbench.git
```

```text
your-folder/
  roulette/              the game
  roulette-workbench/    this app
  roulette-worktrees/    created by the Workbench
```

Start the Workbench:

```text
cd roulette-workbench
dotnet run --project src/Workbench --no-launch-profile -- --urls http://localhost:5100
```

Open `http://localhost:5100`. Click “Start all” in Operations, then open the game at `http://localhost:5101`.

## Good to know

- **It uses your Claude account.** Every implementation, review, triage and fix ticket is a real Claude Code run and counts toward your usage. Operations, the “Build” and “Tests” buttons and the scans run without Claude.
- **It is made for your own machine.** The Workbench listens only on `localhost`. Do not put it or the game on a server.
- **There is no sandbox.** Claude is told to stay in its worktree when it implements a ticket, but nothing enforces that. How would you lock it down? That is an experiment of its own.
- **It never pushes.** It commits and merges on `main` of your local roulette clone. If you want to keep your changes, fork the repo first.
- **Why two repos?** The Workbench creates branches in the roulette repo and merges them. In a shared repo it would change its own code while it runs.

## Configuration

- **Another Roulette folder:** set `Roulette:RepoPath` and `Roulette:WorktreesPath` in `src/Workbench/appsettings.json`, or the environment variables `Roulette__RepoPath` and `Roulette__WorktreesPath`. Relative paths start at this repo folder. If the path is wrong, the page shows a notice.
- **Workflow:** [`workflow.json`](workflow.json) selects `strict` (approve spec and merge) or `lean` (approve merge only).
- **Services:** [`services.json`](services.json) lists what Operations may start.

## Find your way in the code

- [`SPEC.md`](SPEC.md): what the Workbench does, in detail
- [`ARCHITECTURE.md`](ARCHITECTURE.md): how it is built
- [`AGENTS.md`](AGENTS.md): rules for Claude Code and other coding agents in this repo. `CLAUDE.md` imports it.
- [`change-specs/`](change-specs/): the tickets that built this app step by step. `WB` tickets are features, `FIX` tickets are bug fixes. You do not need to read them to use the Workbench.

`ci/smoke.sh` tests the Workbench itself: it starts and stops all services, takes a ticket to the merge and lets a triage write one, with a stand-in for Claude Code and Semgrep. On GitHub, the `checks` workflow runs build, formatting and this smoke test on Linux and Windows. It starts on demand (`gh workflow run checks.yml`) or when a release is published, never on a push.

## Use it as your own

This is a playground I prepared for you to take and use. Clone or fork it and change whatever you like in your own copy. I do not take code contributions here. If you find a bug, you are welcome to open an issue.

## Author

Raphael Kirchner · [rphki.com](https://rphki.com)

## License

[MIT](LICENSE)
