# FIX-08 · Services and pipeline start on Windows

## Fehlermeldung

- Unter Windows startet kein Dienst. Im Dienst-Log steht „Start failed“, weil `/bin/sh` nicht existiert.
- Stop und Restart lassen einen Dienst auf seinem Port weiterlaufen. `lsof` gibt es unter Windows nicht.
- Die Pipeline eines Merge Requests ruft `bash ci/check.sh`. Unter Windows findet sie keine Bash oder die WSL-Bash aus `C:\Windows\System32`, die Windows-Pfade und das Windows-`dotnet` nicht kennt.

## Analyse

`ServiceManager.StartAsync` startet jeden Dienst über eine Shell:

```csharp
var startInfo = new ProcessStartInfo("/bin/sh") { ... };
startInfo.ArgumentList.Add("-c");
startInfo.ArgumentList.Add("trap '' INT HUP TERM; exec dotnet \"$@\"");
```

Die Shell dient nur dazu, `INT`, `HUP` und `TERM` zu ignorieren. Ein `Ctrl+C` im Terminal der Workbench beendet so die Dienste nicht mit. Die Workbench findet laufende Dienste beim nächsten Start über ihre PID-Datei wieder.

`ServiceManager.KillListenersOnPortAsync` sucht Prozesse auf einem Port mit `lsof -nP -iTCP:<port> -sTCP:LISTEN -t`.

`MergeRequestManager` ruft `ProcessRunner.RunAsync("bash", ["ci/check.sh", ...])`. Unter Windows ist Bash nur mit Git for Windows vorhanden. Welche `bash.exe` gewinnt, hängt von der Reihenfolge in `PATH` ab. `ProcessRunner.FindExecutable` prüft nur den Namen ohne `.exe`.

## Lösung

- Unter Windows startet `ServiceManager` direkt `dotnet` mit denselben Argumenten. `CreateNoWindow` trennt den Dienst von der Konsole der Workbench, `Ctrl+C` erreicht ihn so nicht. Unter macOS und Linux bleibt der Start über `/bin/sh` mit `trap`.
- Unter Windows sucht `KillListenersOnPortAsync` den Prozess auf dem Port ohne `lsof`, etwa über `netstat -ano` oder `Get-NetTCPConnection`. Unter macOS und Linux bleibt `lsof`.
- `ProcessRunner.FindExecutable` berücksichtigt unter Windows die Endungen aus `PATHEXT`.
- Die Pipeline ermittelt die Bash einmal beim Start. Unter Windows nimmt sie zuerst die Bash von Git for Windows (`<Git>\bin\bash.exe`, gefunden über `git.exe` in `PATH`) und nie `C:\Windows\System32\bash.exe`. Fehlt eine passende Bash, zeigt die Pipeline das als roten Schritt mit klarer Meldung.
- `README.md` nennt Git for Windows als Voraussetzung unter Windows.

## Acceptance

- Unter Windows startet, stoppt und startet „Start all“ alle Dienste aus `services.json`. Jeder Dienst antwortet auf `GET /health`.
- Nach Stop ist der Port frei, auch wenn der Dienst vor einem Neustart der Workbench gestartet wurde.
- `Ctrl+C` im Terminal der Workbench beendet die Dienste nicht, unter Windows und macOS. Nach dem Neustart zeigt die Workbench sie als laufend.
- Die Pipeline eines Merge Requests läuft unter Windows mit Git Bash bis grün.
- Ohne Git Bash zeigt die Pipeline einen roten Schritt mit der Meldung, welche Bash fehlt.
- Unter macOS verhält sich alles wie vorher. Build und Tests laufen grün.
