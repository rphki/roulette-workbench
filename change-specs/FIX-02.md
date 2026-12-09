# FIX-02 · Make Operations UI usable

## Fehlermeldung

- NPC cards show `stopped` while the log pane keeps scrolling.
- Stop on APIs appears to do nothing.
- The Operations tab freezes; the browser console stays empty.
- Status and log disagree (e.g. `healthy` while the log ends with exit 134).

## Analyse

WB-05 requires the last log lines plus live updates. The implementation streams each
`runtime/services/<id>.log` from byte 0 forever over SSE. Multi-megabyte NPC logs
are replayed as if live. Every three seconds the UI rebuilds the whole service grid
with `innerHTML`, which drops DOM nodes and blocks the page. Stop only kills the
in-memory process handle and skips work when that handle looks exited, so orphans
on the port can survive and the Stop button can be disabled while a port is still
busy.

## Lösung

- Service SSE starts at a tail of the last lines, then streams only new bytes.
- Operations refreshes status in place and keeps the log `<pre>` elements.
- Stop always terminates the PID from `runtime/services/<id>.pid` with
  `Kill(entireProcessTree: true)`, writes `[workbench] Stopped.`, and clears the
  PID file. Stop stays available when the service is tracked as running or its
  port is still in use.
- Status polling must not read entire multi-megabyte logs for worker activity.

## Acceptance

- Opening Operations with large existing NPC logs stays responsive.
- Stopped services do not look “live” from historical replay.
- Start / Stop / Restart remain clickable under normal polling.
- After Stop, the service port is free and status is `stopped`.
- New log lines still appear live for a running service; the pane shows a short tail.
