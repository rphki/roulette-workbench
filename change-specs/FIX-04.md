# FIX-04 · Development lists Roulette tickets

## Bug report

- The Development tab shows the tickets from `workbench/change-specs/` (`WB-*`, `FIX-*`).
- It should show the tickets from the Roulette repo (`CS-*` and the `FIX-*` stored there).

## Analysis

`SpecManager` resolves `change-specs/` relative to the Workbench content root
(`src/Workbench/../..`). That is the Workbench repo. `Roulette:RepoPath` is used
for build, tests, services and merge requests, but not for the spec list.
Implementation and spec approval read the same file, so a filter in the display
alone would still implement the wrong tickets. Scan triage writes `FIX-nn.md` to
the same Workbench folder, so those tickets would also be invisible as soon as
the list points to Roulette.

## Solution

- The Development list, opening a spec and “Implement” read
  `<Roulette:RepoPath>/change-specs/*.md`.
- Spec approvals stay under `workbench/runtime/spec-approvals/`.
- Triage numbers and writes `FIX-nn.md` in the Roulette folder, so that the new
  ticket appears in the same list and can be implemented.
- `workbench/change-specs/` stays the place for tickets on the Workbench itself.

## Acceptance

- Development shows the Markdown files from the Roulette `change-specs/` folder,
  including the `CS-*` tickets, and no `WB-*` files.
- “Implement” copies the Roulette spec into the worktree.
- A new triage `FIX-nn` is written to the Roulette `change-specs/` folder and
  appears in the list.
- Workbench tickets under `workbench/change-specs/` stay there.
