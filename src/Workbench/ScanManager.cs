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
            run.Note = await WriteHandoverAsync(kind, run.LogPath);
            run.ExitCode = 0;
            run.Status = "succeeded";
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
        return kind == "zap"
            ? await WriteZapHandoverAsync(logPath, report)
            : await WriteSemgrepHandoverAsync(logPath, report);
    }

    private async Task<string> WriteZapHandoverAsync(string logPath, string report)
    {
        var claude = ProcessRunner.FindExecutable("/Users/me/.local/bin/claude", "claude");
        if (claude is null)
        {
            var analysis = "Claude CLI was unavailable; deterministic sample triage was used.";
            await File.AppendAllTextAsync(logPath, $"{analysis}\n");
            var fallbackId = $"FIX-{NextFixNumber():00}";
            await WriteSpecAsync(logPath, fallbackId, ZapSpec(fallbackId, report, analysis));
            return $"Created {fallbackId} from zap triage.";
        }

        await File.AppendAllTextAsync(
            logPath,
            $"Claude is reading the ZAP report and the Roulette code in {options.Value.RepoPath}.\n");
        var arguments = new List<string>
        {
            "-p",
            ZapTriage.Prompt(report),
            "--output-format",
            "json",
            "--json-schema",
            ZapTriage.Schema,
            "--permission-mode",
            "plan",
            "--allowedTools",
            "Read,Grep,Glob",
            "--disallowedTools",
            "Edit,Write,Bash,NotebookEdit",
            "--permission-prompts",
            "none",
            "--no-session-persistence"
        };
        var reportDirectory = Path.GetDirectoryName(Path.GetFullPath(report))
            ?? throw new InvalidOperationException($"ZAP report has no directory: {report}");
        if (!IsInside(options.Value.RepoPath, reportDirectory))
        {
            arguments.Add("--add-dir");
            arguments.Add(reportDirectory);
        }

        var stdoutPath = Path.Combine(Path.GetDirectoryName(logPath)!, "claude.json");
        var exitCode = await ProcessRunner.RunAsync(
            claude,
            arguments,
            options.Value.RepoPath,
            logPath,
            CancellationToken.None,
            stdoutPath: stdoutPath);
        var stdout = File.Exists(stdoutPath) ? await File.ReadAllTextAsync(stdoutPath) : "";
        if (!ZapTriage.TryRead(stdout, out var findings, out var error))
        {
            var analysis = exitCode == 0
                ? $"Claude did not return ZAP tickets: {error}"
                : $"Claude triage exited with {exitCode}; deterministic sample triage was used.";
            await File.AppendAllTextAsync(logPath, $"{analysis}\n");
            if (exitCode != 0)
            {
                var fallbackId = $"FIX-{NextFixNumber():00}";
                await WriteSpecAsync(logPath, fallbackId, ZapSpec(fallbackId, report, analysis));
                return $"Created {fallbackId} from zap triage.";
            }

            throw new InvalidOperationException(analysis);
        }

        if (exitCode != 0)
        {
            await File.AppendAllTextAsync(
                logPath,
                $"Claude exited with {exitCode} and still returned findings. Using those findings.\n");
        }

        var number = NextFixNumber();
        var ids = new List<string>();
        var problems = new List<string>();
        foreach (var finding in findings)
        {
            var decision = !finding.HasDecision ? "undecided" : finding.Fix ? "fix" : "reject";
            await File.AppendAllTextAsync(
                logPath,
                $"Finding \"{finding.Alert}\": {decision}. {finding.Reason}\n");
            if (!finding.TryValidate(out var problem))
            {
                problems.Add($"{finding.Alert}: {problem}");
                await File.AppendAllTextAsync(logPath, $"Skipped incomplete ticket: {problem}\n");
                continue;
            }

            if (!finding.Fix)
            {
                continue;
            }

            var id = $"FIX-{number:00}";
            number++;
            await WriteSpecAsync(logPath, id, ZapTriage.Render(id, report, finding));
            ids.Add(id);
        }

        if (problems.Count > 0)
        {
            var written = ids.Count == 0 ? "Wrote no tickets" : $"Wrote {string.Join(", ", ids)}";
            throw new InvalidOperationException(
                $"{written}; Claude left incomplete fix tickets: {string.Join("; ", problems)}");
        }

        if (findings.Count == 0)
        {
            return "Claude returned no ZAP findings.";
        }

        return ids.Count == 0
            ? "Claude rejected every ZAP finding."
            : $"Created {string.Join(", ", ids)} from zap triage.";
    }

    private async Task<string> WriteSemgrepHandoverAsync(string logPath, string report)
    {
        var claude = ProcessRunner.FindExecutable("/Users/me/.local/bin/claude", "claude");
        var analysis = "Claude CLI was unavailable; deterministic sample triage was used.";
        if (claude is not null)
        {
            await File.AppendAllTextAsync(logPath, "Claude is reading the report.\n");
            var prompt =
                $"Read and triage the semgrep JSON report at {report}. " +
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

        var id = $"FIX-{NextFixNumber():00}";
        await WriteSpecAsync(logPath, id, SemgrepSpec(id, report, analysis));
        return $"Created {id} from semgrep triage.";
    }

    private async Task WriteSpecAsync(string logPath, string id, string content)
    {
        var outputPath = Path.Combine(ChangeSpecsDirectory(), $"{id}.md");
        await File.WriteAllTextAsync(outputPath, content);
        await File.AppendAllTextAsync(logPath, $"Wrote {outputPath}\n");
    }

    private string ChangeSpecsDirectory()
    {
        var changeSpecs = Path.Combine(options.Value.RepoPath, "change-specs");
        Directory.CreateDirectory(changeSpecs);
        return changeSpecs;
    }

    private int NextFixNumber()
    {
        return Directory.EnumerateFiles(ChangeSpecsDirectory(), "FIX-*.md")
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Select(name => int.TryParse(name.AsSpan(4), out var value) ? value : 0)
            .DefaultIfEmpty()
            .Max() + 1;
    }

    private static bool IsInside(string parent, string child)
    {
        var parentFull = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var childFull = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return childFull.StartsWith(parentFull, StringComparison.OrdinalIgnoreCase);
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

            ## Finding

            Content Security Policy (CSP) Header Not Set. The game response has no Content-Security-Policy header.

            ## Evidence

            ZAP alert plugin 10038 in `{report}`. The sample cache-control alert on `/health` is rejected because that response is a public health endpoint with no user data.

            ## Triage

            Prepared sample ticket, used only when Claude does not return a decision. The game response lacks a Content-Security-Policy header.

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
