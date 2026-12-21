# FIX-03 · Operations status stays on the open page

## Bug report

- Start and Stop succeed, but the open Operations tab keeps the old status.
- The new status appears only after the tab is closed and the Workbench is opened again.
- A service that becomes healthy stays on `running`.
- The log pane can still move while the status badge does not.

## Analysis

Each service opens its own SSE connection to `/api/services/<id>/events` and keeps it
for the life of the tab. The catalog has six services, and all six projects exist.
Browsers allow about six HTTP/1.1 connections per host. `http://localhost:5100` is
HTTP/1.1, so those six log streams fill the pool.

Status is not part of the log stream. The badge and the buttons change only when
`GET /api/services` returns. That request, the three-second poll, and the one-shot
reload after a click wait behind the full pool and do not run. A log line still
appears because its stream already owns a socket. Closing the tab frees the
sockets. The new tab fetches status once, before it opens the six streams, and
then freezes again.

`running` becomes `healthy` only in a later status snapshot, after `/health`
returns 200. The same blocked fetch hides that transition. The click also waits
up to 800 ms and then asks once, so the page has no in-between state of its own.

## Solution

- One SSE stream, `GET /api/operations/events`, carries status snapshots and log
  lines for every service. The per-service event endpoint is removed.
- The server probes `/health` in parallel with a one-second timeout and pushes a
  snapshot when the status changes, including `running` to `healthy`.
- Log tails stay short. New bytes are multiplexed onto the same connection, with
  a reset when a log file is replaced.
- The page keeps a single EventSource. It does not poll service status.
- Start, Stop, Restart, Start all, and Stop all paint `starting` or `stopping`
  immediately and keep that until the snapshot catches up.
- Service fetches use `cache: 'no-store'`.

## Acceptance

- With all six services on screen, Start and Stop change the badge and the
  buttons on the open tab, without reloading.
- `running` changes to `healthy` on the open tab once `/health` returns 200.
- New log lines still appear live, from a short tail, on that same connection.
- Operations holds one event stream to the Workbench, not one per service.
- A failed start shows the error and returns the card to the server status.
