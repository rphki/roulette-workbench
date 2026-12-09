# FIX-01 · Services stop unexpectedly after start

## Fehlermeldung

Beim Start aus der Workbench erscheinen in den Service-Logs sofort oder kurz darauf
folgende Muster:

- `[workbench] Process exited with code 0.`
- `[workbench] Process exited with code 137.`
- `[workbench] Stopped.`
- Für `Game.Api` zusätzlich:
  `Failed to bind to address http://127.0.0.1:5101: address already in use.`
- Letzte sichtbare Fachlogzeile vor dem Stop war z. B.:
  `PlayerId=npc-bold-2 Decision=duplicate LedgerEntryId=stake:...`

## Analyse

Das Verhalten entsteht aus drei kombinierten Ursachen:

1. Service-Prozesse laufen im gleichen Signal-Kontext wie die Workbench.
   Wenn die Workbench durch IDE-Stop, Ctrl+C oder Neustart endet, fahren die
   Child-Prozesse geordnet herunter und schreiben Exit-Code `0`.
2. Zusätzlich ruft die Workbench beim eigenen Shutdown `StopAllAsync` auf und
   beendet bekannte Prozesse per `Kill(entireProcessTree: true)`. Das erzeugt
   Exit-Code `137` und die Zeile `[workbench] Stopped.`.
3. Logdateien werden bei neuen Starts ersetzt, während alte Writer noch an
   früheren Positionen schreiben können. Dadurch entstehen NUL-Lücken und
   vermischte Ausgabe. Der SSE-Reader erkennt Truncate nicht robust und zeigt
   dadurch veraltete Zustände.

## Lösung

Die Workbench entkoppelt Service-Lifetime vom eigenen Prozess und verbessert das
Log-/Status-Handling:

- Services laufen nach `Start` weiter, bis `Stop`, `Stop all` oder `Restart`
  explizit ausgelöst wird.
- Kein automatisches `StopAll` mehr beim Workbench-Shutdown.
- Für jeden Service wird eine PID-Datei in `runtime/services/<id>.pid` geführt.
  Beim Workbench-Start werden laufende Prozesse aus PID-Dateien wieder
  angebunden.
- Vor jedem Start wird geprüft, ob der Port schon belegt ist. Falls belegt und
  nicht der bekannte Service-Prozess, wird der Start mit klarer Fehlermeldung
  abgelehnt.
- Pro Service existiert nur ein aktiver Log-Writer. Beim Ersetzen/Neustarten
  werden alte Handles sauber geschlossen.
- SSE-Streaming erkennt Datei-Reset/Truncate und sendet ein `reset`-Event, damit
  die UI den Log-Buffer zurücksetzt.

## Acceptance

- Nach `Start`/`Start all` bleiben gestartete Services aktiv, auch wenn die
  Workbench beendet und neu geöffnet wird.
- `Stop`, `Stop all` und `Restart` beenden nur die jeweils adressierten
  Service-Prozesse.
- Bei belegtem Port wird kein zweiter Prozess gestartet; die Ursache steht im
  Service-Log und als API-Fehler.
- Service-Status zeigt laufende, via PID wieder angebundene Prozesse korrekt.
- Loganzeige zeigt bei neuem Start keine alten vermischten Zeilen mehr.
