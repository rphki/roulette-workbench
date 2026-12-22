# FIX-10 · Tickets contain no local paths

## Bug report

- Triage writes the full path of the scan report into the ticket, for example `/Users/me/workspace/workbench/runtime/scans/…/report.json`.
- The ticket is committed to the Roulette repo. The path publishes a user name and points to nothing on any other machine.

## Analysis

The Workbench knows where Roulette is. Roulette does not know where the Workbench is, and it should stay that way. A relative link does not help either: `runtime/` is not in Git, and the name of the Workbench folder is not fixed.

Claude gets the report by full path and may repeat this path, or the path of a source file, in its text.

## Solution

- The source line names the scan run instead of the file: ``Semgrep report: `20261222-032750367-semgrep` ``. A report from `samples/` is called “bundled sample report”.
- Before the Workbench saves a ticket, it makes paths inside Roulette, the worktree and the Workbench relative. It shortens the home folder to `~`. This also applies to fix tickets for a red step.

## Acceptance

- A ticket from triage names the scan run and contains no absolute path, even when Claude repeats one.
- The page still shows “Triage · ZAP” and “Triage · Semgrep” for these tickets.
- `ci/smoke.sh` checks the ticket on Linux, macOS and Windows.
