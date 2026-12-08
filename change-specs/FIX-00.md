# FIX-00 · Smoke-test the merge-request flow

## Purpose

This tiny, non-product ticket verifies branch, worktree, pipeline, review, and reject behavior without depending on a course CS ticket.

## Change

Add a short `WORKBENCH-SMOKE.md` note at the Roulette repository root stating that the file exists only to exercise the local Workbench flow.

## Acceptance

- The implementation creates only `WORKBENCH-SMOKE.md` plus the copied `changes/FIX-00.md`.
- Build and tests still pass.
- The merge request can be reviewed and rejected without changing Roulette `main`.
