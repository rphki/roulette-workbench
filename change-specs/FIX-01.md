# FIX-01 · Services stop unexpectedly after start

## Bug report

When services are started from the Workbench, their logs show these patterns
immediately or shortly afterwards:

- `[workbench] Process exited with code 0.`
- `[workbench] Process exited with code 137.`
- `[workbench] Stopped.`
- For `Game.Api` also:
  `Failed to bind to address http://127.0.0.1:5101: address already in use.`
- The last visible application log line before the stop was, for example:
  `PlayerId=npc-bold-2 Decision=duplicate LedgerEntryId=stake:...`

## Analysis

Three causes combine:

1. Service processes run in the same signal context as the Workbench. When the
   Workbench ends through an IDE stop, Ctrl+C or a restart, the child processes
   shut down cleanly and write exit code `0`.
2. The Workbench also calls `StopAllAsync` during its own shutdown and ends known
   processes with `Kill(entireProcessTree: true)`. This produces exit code `137`
   and the line `[workbench] Stopped.`.
3. Log files are replaced on a new start while old writers can still write at
   earlier positions. This causes NUL gaps and mixed output. The SSE reader does
   not detect truncation reliably and therefore shows outdated states.

## Solution

The Workbench separates the lifetime of the services from its own process and
improves log and status handling:

- Services keep running after `Start` until `Stop`, `Stop all` or `Restart` is
  triggered explicitly.
- The Workbench no longer runs `StopAll` automatically when it shuts down.
- Each service has a PID file in `runtime/services/<id>.pid`. When the Workbench
  starts, it reattaches to running processes through their PID files.
- Before each start, the Workbench checks whether the port is already in use. If
  another process than the known service holds it, the start is rejected with a
  clear error message.
- Each service has only one active log writer. Old handles are closed cleanly on
  replace or restart.
- SSE streaming detects a file reset or truncation and sends a `reset` event, so
  that the UI clears its log buffer.

## Acceptance

- After `Start` or `Start all`, started services stay active even when the
  Workbench is closed and opened again.
- `Stop`, `Stop all` and `Restart` end only the service processes they address.
- If the port is in use, no second process starts. The cause is in the service
  log and in the API error.
- The service status correctly shows running processes that were reattached
  through their PID.
- After a new start, the log view no longer shows old, mixed lines.
