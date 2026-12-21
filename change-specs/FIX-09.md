# FIX-09 · A second scan click shows the running scan

## Bug report

- A click on “Run ZAP baseline” while a ZAP run is still active shows only the toast “409 Conflict” as an error.
- The same happens with “Run Semgrep” during a Semgrep run.
- The running scan does not appear in the run card. It looks as if the scan had failed.

## Analysis

`ScanManager.Start` returns an already running run of the same kind instead of starting a second one. `POST /api/scans/{kind}` then responds with `409` and the `RunState` of this run, without an `error` field.

`startScan` in `wwwroot/index.html` calls `request(...)`. For every status other than `2xx`, `request` throws an error with `data?.error || data?.message`, or otherwise `"409 Conflict"`. The page therefore shows only this text.

`triage(kind)` already handles the same case correctly: on `409` with `run.id`, it calls `watchRun(run, ...)` and shows “This triage is already running.”

## Solution

- `startScan` handles `409` with `run.id` like `triage` does: `watchRun(run)` for the running run and an information toast “This scan is already running.”, not an error.
- The page still shows other errors as an error toast.
- Server and API stay unchanged.

## Acceptance

- A second click on “Run ZAP baseline” during a ZAP run does not start a second run. The run card shows the running run with its log, and the toast says “This scan is already running.”
- The same applies to “Run Semgrep”.
- After the run has ended, a click starts a new run as before.
- Build and tests pass.
