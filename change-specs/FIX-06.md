# FIX-06 · Triage shows its run

## Bug report

- A click on “Triage Semgrep → FIX” or “Triage ZAP → FIX” does not change the page while Claude reads the report.
- The log is written under `runtime/scans/` but is not shown. A second click starts another run that writes to the same file.

## Analysis

`POST /api/scans/{kind}/triage` writes the `FIX` spec only when Claude has finished, and only then returns `{ id, path }`. The page shows the toast and the ticket list only after this response. Build, tests and the scan runs, in contrast, create a run immediately and stream `run.log` into the card.

## Solution

- Triage starts a run like a scan does and immediately responds with the run ID. A second click of the same kind while the run is `running` does not start another one.
- The card streams `runtime/scans/<id>/run.log`: the selected report, the Claude call, the output, and at the end the written spec.
- After `done`, the page shows success or failure and reloads the ticket list.

## Acceptance

- After the click, the run card appears with the status `running` and the first log lines before Claude has finished.
- At the end, the status is `succeeded` or `failed`, and a new Roulette `FIX-nn` appears in the list if the spec was written.
- A second click during the run does not start a second triage run of the same kind.
