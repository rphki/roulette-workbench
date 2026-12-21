# FIX-05 · A finished merge request leaves the list

## Bug report

- After a successful Approve, the row stays. Review, Update from main and Reject can still be clicked.
- Update from main on this row sets the status to `conflict`, although the worktree and the branch are already removed.
- The message is “Claude could not resolve every merge conflict.” The log says that the working directory no longer exists.

## Analysis

Approve merges `mr/<id>` into `main`, sets the status to `merged`, and deletes the worktree and the branch. The file `runtime/mrs/<id>.json` and the entry in memory stay. The page lists every stored state and disables only Approve while the pipeline is not green.

A later Update from main starts `git merge main` in the deleted worktree. The start fails with exit code 127. Every exit code other than 0 counts as a conflict and is passed to Claude. Claude starts in the same missing directory and also fails, and `conflict` overwrites the state `merged`.

## Solution

- Approve and Reject remove the merge request from memory and delete `runtime/mrs/<id>.json` with its log folder, together with the worktree and the branch.
- A stored state `merged` or `rejected` is not loaded again at startup.
- Review, Update from main and Reject are disabled when the status is already `merged` or `rejected`, or when the worktree is missing. The API applies the same check.
- Update from main calls Claude only when the merge leaves unmerged files. A missing directory, or any other failure before a conflict, sets `failed` and names the log.

## Acceptance

- After Approve, the change is on `main`, the worktree and branch are gone, and the row disappears without reloading the whole app.
- After Reject, the same applies to the row, without a merge into `main`.
- A click on Update from main for a worktree that is already removed does not set `conflict` and does not start Claude.
- A real merge conflict with unmerged files still goes to Claude.
