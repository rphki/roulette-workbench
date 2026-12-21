# FIX-07 · Repo paths without a local Mac folder

## Fehlermeldung

- Nach dem Klonen auf einem anderen Rechner findet die Workbench Roulette nicht. Tickets, Merge Requests, Dienste und Scans scheitern.
- Unter Windows ist der Pfad `/Users/me/...` kein gültiger Ordner. Die Workbench legt Worktrees unter einem falschen Pfad an oder bricht ab.

## Analyse

`src/Workbench/appsettings.json` setzt `Roulette:RepoPath` und `Roulette:WorktreesPath` auf absolute Pfade des Trainer-Rechners:

```json
"RepoPath": "/Users/me/workspace/roulette",
"WorktreesPath": "/Users/me/workspace/roulette-worktrees"
```

`README.md` nennt dieselben Pfade als „checked-in configuration“. `RouletteOptions` übernimmt die Werte unverändert. `MergeRequestManager`, `ServiceManager` und `ScanManager` verwenden sie direkt als Arbeitsverzeichnis.

Workbench und Roulette liegen im Kurs als Geschwister-Ordner nebeneinander: `<kurs>/workbench` und `<kurs>/roulette`.

## Lösung

- `appsettings.json` setzt relative Standardwerte: `RepoPath` = `../roulette`, `WorktreesPath` = `../roulette-worktrees`.
- Relative Pfade werden beim Start gegen das Workbench-Repo aufgelöst, den Ordner mit `Workbench.slnx`, unabhängig vom aktuellen Arbeitsverzeichnis. Danach gelten überall nur noch absolute, normalisierte Pfade.
- Ein absoluter Pfad in der Konfiguration bleibt erlaubt, ebenso die Umgebungsvariablen `Roulette__RepoPath` und `Roulette__WorktreesPath`.
- Fehlt `RepoPath` oder ist es kein Git-Repo, zeigt die Seite das mit dem aufgelösten Pfad an, statt bei der ersten Aktion zu scheitern.
- `README.md` beschreibt die Geschwister-Ordner und wie ein anderer Pfad gesetzt wird. Kein persönlicher Pfad im Repo.

## Acceptance

- `grep -r "/Users/" .` im Workbench-Repo findet nichts außerhalb von `runtime/`.
- Mit `workbench` und `roulette` als Geschwister-Ordnern startet die Workbench ohne Änderung der Konfiguration, unter macOS und Windows, aus dem Repo-Ordner und aus `src/Workbench` heraus.
- Ein Merge Request legt seinen Worktree unter `../roulette-worktrees/<id>` an.
- Mit `Roulette__RepoPath` auf einen anderen Ordner arbeitet die Workbench auf diesem Ordner.
- Ein falscher `RepoPath` erscheint als Hinweis auf der Seite mit dem aufgelösten Pfad.
- Build und Tests laufen grün.
