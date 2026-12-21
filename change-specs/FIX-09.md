# FIX-09 · A second scan click shows the running scan

## Fehlermeldung

- Ein Klick auf „Run ZAP baseline“, während ein ZAP-Lauf noch läuft, zeigt nur den Toast „409 Conflict“ als Fehler.
- Dasselbe gilt für „Run Semgrep“ während eines Semgrep-Laufs.
- Der laufende Scan erscheint nicht in der Lauf-Karte. Es sieht aus, als sei der Scan gescheitert.

## Analyse

`ScanManager.Start` gibt einen schon laufenden Lauf derselben Art zurück, statt einen zweiten zu starten. `POST /api/scans/{kind}` antwortet dann mit `409` und dem `RunState` dieses Laufs, ohne Feld `error`.

`startScan` in `wwwroot/index.html` ruft `request(...)` auf. `request` wirft bei jedem Status außer `2xx` einen Fehler mit `data?.error || data?.message` oder sonst `"409 Conflict"`. Die Seite zeigt also nur diesen Text.

`triage(kind)` löst denselben Fall schon richtig: Bei `409` mit `run.id` ruft es `watchRun(run, ...)` auf und zeigt „This triage is already running.“

## Lösung

- `startScan` behandelt `409` mit `run.id` wie `triage`: `watchRun(run)` für den laufenden Lauf und ein Hinweis-Toast „This scan is already running.“, nicht als Fehler.
- Andere Fehler zeigt die Seite weiter als Fehler-Toast.
- Server und API bleiben unverändert.

## Acceptance

- Ein zweiter Klick auf „Run ZAP baseline“ während eines ZAP-Laufs startet keinen zweiten Lauf. Die Lauf-Karte zeigt den laufenden Lauf mit seinem Log, der Toast meldet „This scan is already running.“
- Dasselbe gilt für „Run Semgrep“.
- Nach dem Ende des Laufs startet ein Klick einen neuen Lauf wie bisher.
- Build und Tests laufen grün.
