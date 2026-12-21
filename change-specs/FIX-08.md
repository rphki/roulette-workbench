# FIX-08 · Services and pipeline start on Windows

## Bug report

- On Windows, no service starts. The service log says “Start failed” because `/bin/sh` does not exist.
- Stop and Restart leave a service running on its port. `lsof` does not exist on Windows.
- The pipeline of a merge request calls `bash ci/check.sh`. On Windows it finds no Bash, or the WSL Bash from `C:\Windows\System32`, which does not know Windows paths or the Windows `dotnet`.

## Analysis

`ServiceManager.StartAsync` starts every service through a shell:

```csharp
var startInfo = new ProcessStartInfo("/bin/sh") { ... };
startInfo.ArgumentList.Add("-c");
startInfo.ArgumentList.Add("trap '' INT HUP TERM; exec dotnet \"$@\"");
```

The only purpose of the shell is to ignore `INT`, `HUP` and `TERM`. This way, `Ctrl+C` in the Workbench terminal does not end the services. On its next start, the Workbench finds running services again through their PID files.

`ServiceManager.KillListenersOnPortAsync` finds processes on a port with `lsof -nP -iTCP:<port> -sTCP:LISTEN -t`.

`MergeRequestManager` calls `ProcessRunner.RunAsync("bash", ["ci/check.sh", ...])`. On Windows, Bash is available only with Git for Windows. Which `bash.exe` wins depends on the order in `PATH`. `ProcessRunner.FindExecutable` checks only the name without `.exe`.

## Solution

- On Windows, `ServiceManager` starts `dotnet` directly with the same arguments. `CreateNoWindow` separates the service from the Workbench console, so `Ctrl+C` does not reach it. On macOS and Linux, services still start through `/bin/sh` with `trap`.
- On Windows, `KillListenersOnPortAsync` finds the process on the port without `lsof`, for example with `netstat -ano` or `Get-NetTCPConnection`. macOS and Linux keep `lsof`.
- On Windows, `ProcessRunner.FindExecutable` takes the extensions from `PATHEXT` into account.
- The pipeline determines the Bash once at startup. On Windows it first takes the Bash from Git for Windows (`<Git>\bin\bash.exe`, found through `git.exe` in `PATH`) and never `C:\Windows\System32\bash.exe`. If no suitable Bash exists, the pipeline shows this as a red step with a clear message.
- `README.md` names Git for Windows as a prerequisite on Windows.

## Acceptance

- On Windows, all services from `services.json` can be started, stopped, and started with “Start all”. Each service responds to `GET /health`.
- After Stop, the port is free, even if the service was started before a restart of the Workbench.
- `Ctrl+C` in the Workbench terminal does not end the services, on Windows and macOS. After the restart, the Workbench shows them as running.
- The pipeline of a merge request runs to green on Windows with Git Bash.
- Without Git Bash, the pipeline shows a red step with a message that says which Bash is missing.
- On macOS, everything behaves as before. Build and tests pass.
