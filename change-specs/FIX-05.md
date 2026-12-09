# FIX-05 · A finished merge request leaves the list

## Fehlermeldung

- Nach erfolgreichem Approve bleibt die Zeile stehen. Review, Update from main und Reject sind weiter klickbar.
- Update from main auf dieser Zeile setzt den Status auf `conflict`, obwohl der Worktree und der Branch schon entfernt sind.
- Die Meldung lautet „Claude could not resolve every merge conflict.“ Im Log steht, dass das Arbeitsverzeichnis nicht mehr existiert.

## Analyse

Approve mergt `mr/<id>` nach `main`, setzt den Status auf `merged` und löscht Worktree und Branch. Die Datei `runtime/mrs/<id>.json` und der Eintrag im Speicher bleiben. Die Seite listet jeden gespeicherten Stand und sperrt nur Approve, solange die Pipeline nicht grün ist.

Ein späteres Update from main startet `git merge main` in dem gelöschten Worktree. Der Start scheitert mit Exit-Code 127. Jeder Exit-Code ungleich 0 gilt als Konflikt und wird an Claude übergeben. Claude startet im selben fehlenden Verzeichnis, scheitert ebenfalls, und der Stand `merged` wird mit `conflict` überschrieben.

## Lösung

- Approve und Reject entfernen den Merge Request aus dem Speicher und löschen `runtime/mrs/<id>.json` samt Log-Ordner, zusammen mit Worktree und Branch.
- Ein gespeicherter Stand `merged` oder `rejected` wird beim Start nicht wieder geladen.
- Review, Update from main und Reject sind gesperrt, wenn der Status schon `merged` oder `rejected` ist oder der Worktree fehlt. Dieselbe Prüfung gilt in der API.
- Update from main ruft Claude nur, wenn der Merge ungemergte Dateien hinterlässt. Ein fehlendes Verzeichnis oder ein anderer Abbruch vor einem Konflikt setzt `failed` und nennt das Log.

## Acceptance

- Nach Approve ist die Änderung auf `main`, Worktree und Branch sind weg, und die Zeile verschwindet ohne Neuladen der ganzen App.
- Nach Reject gilt dasselbe für die Zeile, ohne Merge nach `main`.
- Ein Klick auf Update from main für einen schon entfernten Worktree setzt keinen `conflict` und startet Claude nicht.
- Ein echter Merge-Konflikt mit ungemergten Dateien geht weiter an Claude.
