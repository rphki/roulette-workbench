# FIX-06 · Triage shows its run

## Fehlermeldung

- Ein Klick auf „Triage Semgrep → FIX“ oder „Triage ZAP → FIX“ verändert die Seite nicht, solange Claude den Report liest.
- Das Log entsteht unter `runtime/scans/`, wird aber nicht angezeigt. Ein zweiter Klick startet einen weiteren Lauf in dieselbe Datei.

## Analyse

`POST /api/scans/{kind}/triage` schreibt die `FIX`-Spec erst, wenn Claude beendet ist, und gibt erst dann `{ id, path }` zurück. Die Seite zeigt Toast und Ticketliste nur nach dieser Antwort. Build, Tests und die Scan-Läufe legen dagegen sofort einen Run an und streamen `run.log` in die Karte.

## Lösung

- Triage startet wie ein Scan einen Run und antwortet sofort mit der Run-ID. Ein zweiter Klick derselben Art, während der Lauf `running` ist, startet keinen weiteren.
- Die Karte streamt `runtime/scans/<id>/run.log`: gewählter Report, Claude-Aufruf, Ausgabe, und am Ende die geschriebene Spec.
- Nach `done` zeigt die Seite Erfolg oder Fehler und lädt die Ticketliste neu.

## Acceptance

- Nach dem Klick erscheint die Lauf-Karte mit Status `running` und den ersten Logzeilen, bevor Claude fertig ist.
- Am Ende steht der Status `succeeded` oder `failed`, und ein neues Roulette-`FIX-nn` erscheint in der Liste, wenn die Spec geschrieben wurde.
- Ein zweiter Klick während des Laufs startet keinen zweiten Triage-Lauf derselben Art.
