# FIX-04 · Development lists Roulette tickets

## Fehlermeldung

- Der Tab Development zeigt die Tickets aus `workbench/change-specs/` (`WB-*`, `FIX-*`).
- Angezeigt werden sollen die Tickets aus dem Roulette-Repo (`CS-*` und dort liegende `FIX-*`).

## Analyse

`SpecManager` löst `change-specs/` relativ zum Workbench-Content-Root auf
(`src/Workbench/../..`). Das ist das Workbench-Repo. `Roulette:RepoPath` wird
für Build, Test, Services und Merge Requests benutzt, nicht für die Spec-Liste.
Implementieren und Spec-Freigabe lesen dieselbe Datei, deshalb würde ein reiner
Anzeige-Filter die falschen Tickets trotzdem umsetzen. Scan-Triage schreibt
`FIX-nn.md` in denselben Workbench-Ordner, also ebenfalls unsichtbar, sobald
die Liste auf Roulette zeigt.

## Lösung

- Die Development-Liste, das Öffnen einer Spec und „Implement“ lesen
  `<Roulette:RepoPath>/change-specs/*.md`.
- Spec-Freigaben bleiben unter `workbench/runtime/spec-approvals/`.
- Triage nummeriert und schreibt `FIX-nn.md` in den Roulette-Ordner, damit das
  neue Ticket in derselben Liste erscheint und implementiert werden kann.
- `workbench/change-specs/` bleibt der Ort für Tickets an der Workbench selbst.

## Acceptance

- Development zeigt die Markdown-Dateien aus dem Roulette-`change-specs/`-Ordner,
  darunter die `CS-*`-Tickets, und keine `WB-*`-Dateien.
- „Implement“ kopiert die Roulette-Spec in den Worktree.
- Ein neues Triage-`FIX-nn` landet in Roulette `change-specs/` und taucht in
  der Liste auf.
- Workbench-Tickets unter `workbench/change-specs/` bleiben dort.
