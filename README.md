# Roulette Workbench

A local web app that takes a change from a written spec to a merged branch, with Claude Code doing the implementation and a person making the decisions. It works on the [roulette](https://github.com/rphki/roulette) repo, a play-money game built with .NET 10.

![The Development tab: a ticket with all checks passed, waiting for a person to merge it](docs/development.png)

## What it does

**Development** shows one card per open ticket with five stations:

```text
Spec ──► Approve spec ──► Implement ──► Checks ──► Merge
           a person       Claude Code    scripts     a person
```

- **Implement.** Claude Code works on a branch `mr/<id>` in its own Git worktree.
- **Checks.** Build, tests, Semgrep and a read-only Claude review. The first red step stops the rest. Claude can write a fix ticket for it, and you decide whether to use it.
- **Merge.** Always needs a person. No setting turns this off.
- **Security scans.** Semgrep checks the code and OWASP ZAP checks the running game. Claude triages the findings and gives a reason for each. Accepted findings become tickets.

**Operations** starts, stops and watches the game services and the computer players, with live status and logs.

Claude Code runs with a fixed permission profile for each action. The browser can only pick actions from a fixed list and cannot send free commands.

## Why two repos

The Workbench creates branches and worktrees in the Roulette repo and merges them. In a shared repo it would change its own code while it runs. The two repos keep the tool and the product apart.

## Set it up

You need:

| Tool | Needed for |
| --- | --- |
| Git and the .NET 10 SDK | everything |
| [Claude Code](https://code.claude.com/docs), signed in | implementing, reviewing, triage. It uses your own Claude account. |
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

The Workbench commits and merges on `main` of your local Roulette clone. It never pushes.

## Try a change

1. Write a small spec as `change-specs/CS-29.md` in the Roulette repo. The other tickets there show the format.
2. Open Development and approve the spec.
3. Click “Implement” and follow the log.
4. Read the diff, then approve or reject it.

## Configuration

- **Another Roulette folder:** set `Roulette:RepoPath` and `Roulette:WorktreesPath` in `src/Workbench/appsettings.json`, or the environment variables `Roulette__RepoPath` and `Roulette__WorktreesPath`. Relative paths start at this repo folder. If the path is wrong, the page shows a notice.
- **Workflow:** [`workflow.json`](workflow.json) selects `strict` (approve spec and merge) or `lean` (approve merge only).
- **Services:** [`services.json`](services.json) lists what Operations may start.

## More detail

- [`SPEC.md`](SPEC.md): behavior and limits
- [`ARCHITECTURE.md`](ARCHITECTURE.md): structure
- [`AGENTS.md`](AGENTS.md): rules for coding agents
- [`change-specs/`](change-specs/): the tickets that built this app

`ci/smoke.sh` starts and stops all services and takes a ticket from the spec to the merge and lets a triage write one, with a stand-in for Claude Code and Semgrep. On GitHub, the `checks` workflow runs build, formatting and this smoke test on Linux and Windows. It starts on demand (`gh workflow run checks.yml`) or when a release is published, never on a push.

## License

[MIT](LICENSE)
