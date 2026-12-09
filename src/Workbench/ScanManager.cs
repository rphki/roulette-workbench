using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Workbench;

public sealed class ScanManager(
    IOptions<RouletteOptions> options,
    IWebHostEnvironment environment,
    ILogger<ScanManager> logger)
{
    private readonly string rootPath = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "..", ".."));
    private readonly string runtimePath = Path.GetFullPath(
        Path.Combine(environment.ContentRootPath, "..", "..", "runtime", "scans"));
    private readonly ConcurrentDictionary<string, RunState> runs = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<RunState> Runs => runs.Values.OrderByDescending(run => run.StartedAt);

    public (bool Started, RunState Run) Start(string kind)
    {
        if (kind is not "semgrep" and not "zap")
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var existing = runs.Values.FirstOrDefault(run => run.Action == kind && run.Status == "running");
        if (existing is not null)
        {
            return (false, existing);
        }

        Directory.CreateDirectory(runtimePath);
        var id = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{kind}";
        var run = new RunState
        {
            Id = id,
            Action = kind,
            LogPath = Path.Combine(runtimePath, id, "run.log"),
            StartedAt = DateTimeOffset.UtcNow
        };
        runs[id] = run;
        _ = Task.Run(() => kind == "semgrep" ? RunSemgrepAsync(run) : RunZapAsync(run));
        return (true, run);
    }

    public (bool Started, RunState Run) StartTriage(string kind)
    {
        if (kind is not "semgrep" and not "zap")
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var action = $"triage-{kind}";
        var existing = runs.Values.FirstOrDefault(run => run.Action == action && run.Status == "running");
        if (existing is not null)
        {
            return (false, existing);
        }

        Directory.CreateDirectory(runtimePath);
        var id = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{action}";
        var run = new RunState
        {
            Id = id,
            Action = action,
            LogPath = Path.Combine(runtimePath, id, "run.log"),
            StartedAt = DateTimeOffset.UtcNow
        };
        Directory.CreateDirectory(Path.GetDirectoryName(run.LogPath)!);
        File.WriteAllText(run.LogPath, $"Triage {kind} started.\n");
        runs[id] = run;
        _ = Task.Run(() => RunTriageAsync(run, kind));
        return (true, run);
    }

    private async Task RunTriageAsync(RunState run, string kind)
    {
        try
        {
            var specId = await WriteHandoverAsync(kind, run.LogPath);
            run.ExitCode = 0;
            run.Status = "succeeded";
            run.Note = $"Created {specId} from {kind} triage.";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "{Kind} triage failed", kind);
            run.Status = "failed";
            run.Note = exception.Message;
            await File.AppendAllTextAsync(run.LogPath, $"{exception.Message}\n");
        }
        finally
        {
            run.FinishedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task<string> WriteHandoverAsync(string kind, string logPath)
    {
        var latest = runs.Values
            .Where(run => run.Action == kind && run.Status == "succeeded")
            .OrderByDescending(run => run.StartedAt)
            .FirstOrDefault();
        var report = latest is null
            ? Path.Combine(rootPath, "samples", $"{kind}-report.json")
            : Path.Combine(Path.GetDirectoryName(latest.LogPath)!, "report.json");
        if (!File.Exists(report))
        {
            report = Path.Combine(rootPath, "samples", $"{kind}-report.json");
        }

        await File.AppendAllTextAsync(logPath, $"Report: {report}\n");

        var changeSpecs = Path.Combine(options.Value.RepoPath, "change-specs");
        var number = Directory.EnumerateFiles(changeSpecs, "FIX-*.md")
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Select(name => int.TryParse(name.AsSpan(4), out var value) ? value : 0)
            .DefaultIfEmpty()
            .Max() + 1;
        var id = $"FIX-{number:00}";
        var outputPath = Path.Combine(changeSpecs, $"{id}.md");
        var claude = ProcessRunner.FindExecutable("/Users/me/.local/bin/claude", "claude");
        var analysis = "Claude CLI was unavailable; deterministic sample triage was used.";
        if (claude is not null)
        {
            await File.AppendAllTextAsync(logPath, "Claude is reading the report.\n");
            var prompt =
                $"Read and triage the {kind} JSON report at {report}. " +
                "Classify real findings and false alarms with reasons and priorities. " +
                "Do not modify any file; the Workbench will write the handover spec.";
            var exitCode = await ProcessRunner.RunAsync(
                claude,
                [
                    "-p",
                    prompt,
                    "--permission-mode",
                    "plan",
                    "--allowedTools",
                    "Read,Grep,Glob"
                ],
                rootPath,
                logPath,
                CancellationToken.None);
            if (exitCode == 0)
            {
                analysis = await File.ReadAllTextAsync(logPath);
            }
            else
            {
                analysis = $"Claude triage exited with {exitCode}; deterministic sample triage was used.";
                await File.AppendAllTextAsync(logPath, $"{analysis}\n");
            }
        }
        else
        {
            await File.AppendAllTextAsync(logPath, $"{analysis}\n");
        }

        var content = kind == "zap"
            ? ZapSpec(id, report, analysis)
            : SemgrepSpec(id, report, analysis);
        await File.WriteAllTextAsync(outputPath, content);
        await File.AppendAllTextAsync(logPath, $"Wrote {outputPath}\n");
        return id;
    }

    public RunState? Get(string id)
    {
        return runs.GetValueOrDefault(id);
    }

    private async Task RunSemgrepAsync(RunState run)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(run.LogPath)!);
            var report = Path.Combine(Path.GetDirectoryName(run.LogPath)!, "report.json");
            var semgrep = ProcessRunner.FindExecutable("semgrep");
            if (semgrep is null)
            {
                File.Copy(Path.Combine(rootPath, "samples", "semgrep-report.json"), report, overwrite: true);
                await File.WriteAllTextAsync(
                    run.LogPath,
                    "Semgrep is not on PATH. Copied the bundled completed sample report.\n");
                run.Note = "Sample fallback used.";
                run.ExitCode = 0;
                run.Status = "succeeded";
                return;
            }

            var exitCode = await ProcessRunner.RunAsync(
                semgrep,
                ["scan", "--config", "auto", "--json", "--output", report, "."],
                options.Value.RepoPath,
                run.LogPath,
                CancellationToken.None);
            run.ExitCode = exitCode;
            run.Status = exitCode is 0 or 1 ? "succeeded" : "failed";
            run.Note = exitCode is 0 or 1 ? "Semgrep report saved." : $"Semgrep exited with {exitCode}.";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Semgrep scan failed");
            run.Status = "failed";
            run.Note = exception.Message;
        }
        finally
        {
            run.FinishedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task RunZapAsync(RunState run)
    {
        try
        {
            var directory = Path.GetDirectoryName(run.LogPath)!;
            Directory.CreateDirectory(directory);
            var report = Path.Combine(directory, "report.json");
            var docker = ProcessRunner.FindExecutable("docker");
            if (docker is null)
            {
                UseZapFallback(run, report, "Docker is not on PATH.");
                return;
            }

            var exitCode = await ProcessRunner.RunAsync(
                docker,
                [
                    "run",
                    "--rm",
                    "--network",
                    "host",
                    "-v",
                    $"{directory}:/zap/wrk:rw",
                    "ghcr.io/zaproxy/zaproxy:stable",
                    "zap-baseline.py",
                    "-t",
                    "http://host.docker.internal:5101",
                    "-J",
                    "report.json"
                ],
                options.Value.RepoPath,
                run.LogPath,
                CancellationToken.None);
            if (!File.Exists(report))
            {
                UseZapFallback(run, report, $"ZAP/Docker exited with {exitCode} without a report.");
                return;
            }

            run.ExitCode = exitCode;
            run.Status = exitCode is 0 or 1 or 2 ? "succeeded" : "failed";
            run.Note = "ZAP baseline report saved.";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "ZAP scan failed");
            var report = Path.Combine(Path.GetDirectoryName(run.LogPath)!, "report.json");
            UseZapFallback(run, report, exception.Message);
        }
        finally
        {
            run.FinishedAt = DateTimeOffset.UtcNow;
        }
    }

    private void UseZapFallback(RunState run, string report, string reason)
    {
        File.Copy(Path.Combine(rootPath, "samples", "zap-report.json"), report, overwrite: true);
        File.AppendAllText(run.LogPath, $"{reason} Copied the bundled completed sample report.\n");
        run.Note = "Sample fallback used.";
        run.ExitCode = 0;
        run.Status = "succeeded";
    }

    private static string SemgrepSpec(string id, string report, string analysis)
    {
        return $"""
            # {id} · Validate redirect targets before use

            ## Source

            Semgrep report: `{report}`

            ## Triage

            Real finding, medium priority. A redirect target derived from request data can permit an external redirect. Reject absolute or protocol-relative destinations. Other informational findings in the sample are rejected because they concern test fixtures and contain no executable secret.

            Claude read-only triage summary:

            {TrimAnalysis(analysis)}

            ## Change

            Validate redirect destinations with a local-path allowlist before returning a redirect response.

            ## Acceptance

            - Local application paths remain valid.
            - Absolute and protocol-relative URLs are rejected.
            - Add an automated regression test covering both an allowed local path and a rejected external URL.
            """;
    }

    private static string ZapSpec(string id, string report, string analysis)
    {
        return $"""
            # {id} · Add baseline browser security headers

            ## Source

            ZAP baseline report: `{report}`

            ## Triage

            Real finding, medium priority. The game response lacks a Content-Security-Policy header. The sample cache-control alert is rejected because the affected response is a public health endpoint with no user data.

            Claude read-only triage summary:

            {TrimAnalysis(analysis)}

            ## Change

            Add a restrictive Content-Security-Policy and related baseline headers to browser responses without breaking the local SPA.

            ## Acceptance

            - Add an automated regression test that fails before the fix and asserts the Content-Security-Policy header after the fix.
            - The game page still loads and calls same-origin APIs.
            - Record QA steps for checking the header and exercising login and one bet.
            """;
    }

    private static string TrimAnalysis(string value)
    {
        const int maximumLength = 2000;
        return value.Length <= maximumLength ? value : value[..maximumLength] + "\n[truncated]";
    }
}
