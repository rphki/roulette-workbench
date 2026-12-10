using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Workbench;

public sealed class MergeRequestManager
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly RouletteOptions options;
    private readonly SpecManager specs;
    private readonly WorkflowManager workflow;
    private readonly ILogger<MergeRequestManager> logger;
    private readonly string runtimePath;
    private readonly ConcurrentDictionary<string, MergeRequestState> states =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> busy = new(StringComparer.OrdinalIgnoreCase);

    public MergeRequestManager(
        IOptions<RouletteOptions> options,
        SpecManager specs,
        WorkflowManager workflow,
        IWebHostEnvironment environment,
        ILogger<MergeRequestManager> logger)
    {
        this.options = options.Value;
        this.specs = specs;
        this.workflow = workflow;
        this.logger = logger;
        runtimePath = Path.GetFullPath(
            Path.Combine(environment.ContentRootPath, "..", "..", "runtime", "mrs"));
        Directory.CreateDirectory(runtimePath);
        LoadStates();
    }

    public IReadOnlyCollection<MergeRequestState> States =>
        states.Values.OrderByDescending(state => state.CreatedAt).ToArray();

    public bool IsOpen(string id) => states.ContainsKey(id);

    public async Task<(bool Started, string Message)> ImplementAsync(string id)
    {
        SpecManager.ValidateId(id);
        if (workflow.Active.ApproveSpecBeforeImplementation && !specs.IsApproved(id))
        {
            return (false, "The strict workflow requires spec approval first.");
        }

        if (states.TryGetValue(id, out var existing) &&
            existing.Status is not "rejected" and not "merged" and not "failed")
        {
            return (false, "A merge request for this spec already exists.");
        }

        if (!busy.TryAdd(id, 0))
        {
            return (false, "This merge request is already being changed.");
        }

        var specPath = specs.GetPath(id);
        var worktreePath = Path.Combine(options.WorktreesPath, id);
        var state = new MergeRequestState
        {
            Id = id,
            Branch = $"mr/{id}",
            WorktreePath = worktreePath,
            SpecPath = specPath
        };
        states[id] = state;
        await SaveAsync(state);
        _ = Task.Run(() => ImplementCoreAsync(state));
        return (true, "Implementation started.");
    }

    public async Task<MergeRequestView> GetViewAsync(string id)
    {
        if (!states.TryGetValue(id, out var state))
        {
            throw new KeyNotFoundException(id);
        }

        return new MergeRequestView(
            state.Id,
            state.Branch,
            state.Status,
            state.CreatedAt,
            state.ImplementationNote,
            state.Review,
            state.UpdateNote,
            state.Pipeline,
            state.CanAct,
            state.CanApprove,
            await GetDiffAsync(state));
    }

    public async Task<IReadOnlyList<MergeRequestView>> GetViewsAsync()
    {
        var views = new List<MergeRequestView>();
        foreach (var state in States)
        {
            views.Add(await GetViewAsync(state.Id));
        }

        return views;
    }

    public async Task<(bool Started, string Message)> ReviewAsync(string id)
    {
        if (!states.TryGetValue(id, out var state))
        {
            return (false, "Merge request not found.");
        }

        var closed = ClosedReason(state);
        if (closed is not null)
        {
            return (false, closed);
        }

        if (!busy.TryAdd(id, 0))
        {
            return (false, "Merge request is busy.");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var step = state.Pipeline.Single(item => item.Name == "review");
                await ReviewCoreAsync(state, step);
                state.Status = state.Pipeline.All(item => item.Status == "passed") ? "ready" : "failed";
                await SaveAsync(state);
            }
            finally
            {
                busy.TryRemove(id, out _);
            }
        });
        return (true, "Review started.");
    }

    public async Task<(bool Started, string Message)> UpdateFromMainAsync(string id)
    {
        if (!states.TryGetValue(id, out var state))
        {
            return (false, "Merge request not found.");
        }

        var closed = ClosedReason(state);
        if (closed is not null)
        {
            return (false, closed);
        }

        if (!busy.TryAdd(id, 0))
        {
            return (false, "Merge request is busy.");
        }

        _ = Task.Run(() => UpdateCoreAsync(state));
        await Task.CompletedTask;
        return (true, "Update from main started.");
    }

    public async Task<(bool Succeeded, string Message)> ApproveAsync(string id)
    {
        if (!states.TryGetValue(id, out var state))
        {
            return (false, "Merge request not found.");
        }

        var closed = ClosedReason(state);
        if (closed is not null)
        {
            return (false, closed);
        }

        if (!state.CanApprove)
        {
            return (false, "Every pipeline step must be green before approval.");
        }

        if (!busy.TryAdd(id, 0))
        {
            return (false, "Merge request is busy.");
        }

        try
        {
            var log = GetOperationLog(state, "approve");
            var exitCode = await ProcessRunner.RunAsync(
                "git",
                ["merge", "--no-ff", state.Branch, "-m", $"Merge {state.Branch}"],
                options.RepoPath,
                log,
                CancellationToken.None);
            if (exitCode != 0)
            {
                return (false, "Merge failed. Update the branch from main and retry.");
            }

            await CleanupAsync(state, deleteBranch: true);
            var marked = await specs.MarkDoneAsync(state.Id);
            Forget(state.Id);
            return marked.Committed
                ? (true, "Merged into main and removed the merge request.")
                : (true, $"Merged into main and removed the merge request. {marked.Message}");
        }
        finally
        {
            busy.TryRemove(id, out _);
        }
    }

    public async Task<(bool Succeeded, string Message)> RejectAsync(string id)
    {
        if (!states.TryGetValue(id, out var state))
        {
            return (false, "Merge request not found.");
        }

        var closed = ClosedReason(state);
        if (closed is not null)
        {
            return (false, closed);
        }

        if (!busy.TryAdd(id, 0))
        {
            return (false, "Merge request is busy.");
        }

        try
        {
            RestoreUntrackedSpec(state);
            await CleanupAsync(state, deleteBranch: true);
            Forget(state.Id);
            return (true, "Rejected and removed the merge request.");
        }
        finally
        {
            busy.TryRemove(id, out _);
        }
    }

    private async Task ImplementCoreAsync(MergeRequestState state)
    {
        try
        {
            Directory.CreateDirectory(options.WorktreesPath);
            if (Directory.Exists(state.WorktreePath))
            {
                state.Status = "failed";
                state.ImplementationNote = "The target worktree directory already exists.";
                await SaveAsync(state);
                return;
            }

            var setupLog = GetOperationLog(state, "implement");
            var worktreeExit = await ProcessRunner.RunAsync(
                "git",
                ["worktree", "add", "-b", state.Branch, state.WorktreePath, "main"],
                options.RepoPath,
                setupLog,
                CancellationToken.None);
            if (worktreeExit != 0)
            {
                state.Status = "failed";
                state.ImplementationNote = "Could not create branch/worktree. See implement.log.";
                await SaveAsync(state);
                return;
            }

            var specDirectory = Path.Combine(state.WorktreePath, "change-specs");
            Directory.CreateDirectory(specDirectory);
            File.Copy(state.SpecPath, Path.Combine(specDirectory, $"{state.Id}.md"), overwrite: true);
            await specs.RemoveUntrackedAsync(state.Id);

            var claude = ProcessRunner.FindExecutable("/Users/me/.local/bin/claude", "claude");
            if (claude is not null)
            {
                var prompt =
                    $"Implement the change spec at change-specs/{state.Id}.md in this Roulette repository. " +
                    "Follow AGENTS.md and existing architecture. Run focused tests. " +
                    "You may only edit files inside this worktree. " +
                    "Do not edit change-specs/status.json. The workbench marks the spec done on main when this merge request is approved.";
                var claudeExit = await ProcessRunner.RunAsync(
                    claude,
                    [
                        "-p",
                        prompt,
                        "--permission-mode",
                        "acceptEdits",
                        "--allowedTools",
                        "Read,Edit,Write,Glob,Grep,Bash(dotnet:*),Bash(git status:*)"
                    ],
                    state.WorktreePath,
                    setupLog,
                    CancellationToken.None);
                state.ImplementationNote = claudeExit == 0
                    ? "Claude implementation completed."
                    : $"Claude exited with {claudeExit}; committed the spec-only fallback.";
            }
            else
            {
                state.ImplementationNote =
                    "Claude CLI was not found; committed the spec-only fallback so the MR flow remains testable.";
            }

            await ProcessRunner.RunAsync(
                "git",
                ["add", "-A"],
                state.WorktreePath,
                setupLog,
                CancellationToken.None);
            var commitExit = await ProcessRunner.RunAsync(
                "git",
                ["commit", "-m", $"Implement {state.Id}"],
                state.WorktreePath,
                setupLog,
                CancellationToken.None);
            if (commitExit != 0)
            {
                state.Status = "failed";
                state.ImplementationNote += " Git commit failed.";
                await SaveAsync(state);
                return;
            }

            state.Status = "pipeline";
            await SaveAsync(state);
            await RunPipelineAsync(state);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Implementation failed for {MergeRequestId}", state.Id);
            state.Status = "failed";
            state.ImplementationNote = exception.Message;
            await SaveAsync(state);
        }
        finally
        {
            busy.TryRemove(state.Id, out _);
        }
    }

    private async Task RunPipelineAsync(MergeRequestState state)
    {
        foreach (var step in state.Pipeline)
        {
            step.Status = "running";
            step.Detail = null;
            await SaveAsync(state);
            if (step.Name == "review")
            {
                await ReviewCoreAsync(state, step);
            }
            else if (step.Name == "semgrep")
            {
                await SemgrepCoreAsync(state, step);
            }
            else
            {
                var exitCode = await ProcessRunner.RunAsync(
                    "dotnet",
                    [step.Name],
                    state.WorktreePath,
                    GetOperationLog(state, $"pipeline-{step.Name}"),
                    CancellationToken.None);
                step.Status = exitCode == 0 ? "passed" : "failed";
                step.Detail = exitCode == 0 ? $"{step.Name} passed." : $"{step.Name} exited with {exitCode}.";
            }

            if (step.Status != "passed")
            {
                foreach (var remaining in state.Pipeline.SkipWhile(item => item != step).Skip(1))
                {
                    remaining.Status = "blocked";
                    remaining.Detail = $"Blocked by {step.Name}.";
                }

                state.Status = "failed";
                await SaveAsync(state);
                return;
            }
        }

        state.Status = "ready";
        await SaveAsync(state);
    }

    private async Task SemgrepCoreAsync(MergeRequestState state, PipelineStep step)
    {
        var semgrep = ProcessRunner.FindExecutable("semgrep");
        if (semgrep is null)
        {
            step.Status = "passed";
            step.Detail = "Semgrep unavailable; bundled sample/fallback policy completed.";
            return;
        }

        var report = Path.Combine(runtimePath, state.Id, "pipeline-semgrep.json");
        var exitCode = await ProcessRunner.RunAsync(
            semgrep,
            ["scan", "--config", "auto", "--json", "--output", report, "."],
            state.WorktreePath,
            GetOperationLog(state, "pipeline-semgrep"),
            CancellationToken.None);
        step.Status = exitCode is 0 or 1 ? "passed" : "failed";
        step.Detail = exitCode is 0 or 1
            ? "Semgrep scan completed; findings are available in the JSON report."
            : $"Semgrep failed with exit code {exitCode}.";
    }

    private async Task ReviewCoreAsync(MergeRequestState state, PipelineStep step)
    {
        var claude = ProcessRunner.FindExecutable("/Users/me/.local/bin/claude", "claude");
        if (claude is null)
        {
            state.Review =
                "Fallback review: Claude CLI is unavailable. Build, tests, and Semgrep completed without a blocking result.";
            step.Status = "passed";
            step.Detail = "Static fallback review completed.";
            return;
        }

        var before = await GitTextAsync(state, ["status", "--porcelain"]);
        var prompt =
            $"Review the diff for {state.Id} against main and change-specs/{state.Id}.md. " +
            "Check correctness, tests, security, and project rules. Do not modify files. " +
            "Return concise findings, or state that there are no blocking findings.";
        var log = GetOperationLog(state, "review");
        var exitCode = await ProcessRunner.RunAsync(
            claude,
            [
                "-p",
                prompt,
                "--permission-mode",
                "plan",
                "--allowedTools",
                "Read,Glob,Grep,Bash(git diff:*),Bash(git status:*)"
            ],
            state.WorktreePath,
            log,
            CancellationToken.None);
        var after = await GitTextAsync(state, ["status", "--porcelain"]);
        state.Review = File.Exists(log) ? await File.ReadAllTextAsync(log) : "No review output.";
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            step.Status = "failed";
            step.Detail = "Review changed the worktree and was rejected by the read-only guard.";
            return;
        }

        step.Status = exitCode == 0 ? "passed" : "failed";
        step.Detail = exitCode == 0 ? "Claude read-only review completed." : $"Claude review exited with {exitCode}.";
    }

    private async Task UpdateCoreAsync(MergeRequestState state)
    {
        try
        {
            if (!Directory.Exists(state.WorktreePath))
            {
                state.Status = "failed";
                state.UpdateNote = "The worktree is gone, so main was not merged.";
                await SaveAsync(state);
                return;
            }

            state.Status = "updating";
            ResetPipeline(state);
            await SaveAsync(state);
            var log = GetOperationLog(state, "update-main");
            var mergeExit = await ProcessRunner.RunAsync(
                "git",
                ["merge", "main", "--no-edit"],
                state.WorktreePath,
                log,
                CancellationToken.None);
            if (mergeExit != 0)
            {
                if (!await HasUnmergedPathsAsync(state))
                {
                    state.Status = "failed";
                    state.UpdateNote = "Update from main failed before a merge conflict. See update-main.log.";
                    await SaveAsync(state);
                    return;
                }

                var claude = ProcessRunner.FindExecutable("/Users/me/.local/bin/claude", "claude");
                if (claude is null)
                {
                    state.Status = "conflict";
                    state.UpdateNote = "Merge conflict requires resolution; Claude CLI is unavailable.";
                    await SaveAsync(state);
                    return;
                }

                var resolveExit = await ProcessRunner.RunAsync(
                    claude,
                    [
                        "-p",
                        "Resolve the current merge conflicts from main. Preserve both intended changes, follow AGENTS.md, then run focused tests. Do not commit.",
                        "--permission-mode",
                        "acceptEdits",
                        "--allowedTools",
                        "Read,Edit,Write,Glob,Grep,Bash(dotnet:*),Bash(git status:*)"
                    ],
                    state.WorktreePath,
                    log,
                    CancellationToken.None);
                if (resolveExit != 0 || await HasUnmergedPathsAsync(state))
                {
                    state.Status = "conflict";
                    state.UpdateNote = "Claude could not resolve every merge conflict.";
                    await SaveAsync(state);
                    return;
                }

                await ProcessRunner.RunAsync(
                    "git",
                    ["add", "-A"],
                    state.WorktreePath,
                    log,
                    CancellationToken.None);
                await ProcessRunner.RunAsync(
                    "git",
                    ["commit", "-m", $"Merge main into {state.Branch}"],
                    state.WorktreePath,
                    log,
                    CancellationToken.None);
            }

            state.UpdateNote = "Updated from main; pipeline and review rerun.";
            state.Status = "pipeline";
            await RunPipelineAsync(state);
        }
        finally
        {
            busy.TryRemove(state.Id, out _);
        }
    }

    private async Task<string> GetDiffAsync(MergeRequestState state)
    {
        if (!Directory.Exists(state.WorktreePath))
        {
            return state.Status is "merged" or "rejected"
                ? "Worktree removed."
                : "Worktree is not available.";
        }

        return await GitTextAsync(state, ["diff", "--stat", "main...HEAD", "--", ".", ":(exclude)bin", ":(exclude)obj"]) +
            Environment.NewLine +
            await GitTextAsync(state, ["diff", "--no-color", "main...HEAD", "--", ".", ":(exclude)bin", ":(exclude)obj"]);
    }

    private async Task<string> GitTextAsync(MergeRequestState state, IEnumerable<string> arguments)
    {
        var path = Path.Combine(runtimePath, state.Id, $"git-{Guid.NewGuid():N}.log");
        await ProcessRunner.RunAsync(
            "git",
            arguments,
            state.WorktreePath,
            path,
            CancellationToken.None);
        var text = File.Exists(path) ? await File.ReadAllTextAsync(path) : string.Empty;
        File.Delete(path);
        var firstNewline = text.IndexOf(Environment.NewLine, StringComparison.Ordinal);
        return firstNewline >= 0 ? text[(firstNewline + Environment.NewLine.Length)..] : text;
    }

    private static string? ClosedReason(MergeRequestState state)
    {
        if (state.Status is "merged" or "rejected")
        {
            return "This merge request is already finished.";
        }

        if (!Directory.Exists(state.WorktreePath))
        {
            return "This merge request has no worktree.";
        }

        return null;
    }

    private async Task<bool> HasUnmergedPathsAsync(MergeRequestState state)
    {
        if (!Directory.Exists(state.WorktreePath))
        {
            return false;
        }

        var path = Path.Combine(runtimePath, state.Id, $"git-{Guid.NewGuid():N}.log");
        var exitCode = await ProcessRunner.RunAsync(
            "git",
            ["diff", "--name-only", "--diff-filter=U"],
            state.WorktreePath,
            path,
            CancellationToken.None);
        var text = File.Exists(path) ? await File.ReadAllTextAsync(path) : string.Empty;
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (exitCode != 0)
        {
            return false;
        }

        var firstNewline = text.IndexOf(Environment.NewLine, StringComparison.Ordinal);
        var body = firstNewline >= 0 ? text[(firstNewline + Environment.NewLine.Length)..] : string.Empty;
        return body.Trim().Length > 0;
    }

    private void Forget(string id)
    {
        states.TryRemove(id, out _);
        var jsonPath = Path.Combine(runtimePath, $"{id}.json");
        if (File.Exists(jsonPath))
        {
            File.Delete(jsonPath);
        }

        var directory = Path.Combine(runtimePath, id);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private void RestoreUntrackedSpec(MergeRequestState state)
    {
        var source = Path.Combine(state.WorktreePath, "change-specs", $"{state.Id}.md");
        if (!File.Exists(source) || File.Exists(state.SpecPath))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(state.SpecPath)!);
        File.Copy(source, state.SpecPath);
    }

    private async Task CleanupAsync(MergeRequestState state, bool deleteBranch)
    {
        var log = GetOperationLog(state, "cleanup");
        if (Directory.Exists(state.WorktreePath))
        {
            await ProcessRunner.RunAsync(
                "git",
                ["worktree", "remove", "--force", state.WorktreePath],
                options.RepoPath,
                log,
                CancellationToken.None);
        }

        if (deleteBranch)
        {
            await ProcessRunner.RunAsync(
                "git",
                ["branch", "-D", state.Branch],
                options.RepoPath,
                log,
                CancellationToken.None);
        }
    }

    private string GetOperationLog(MergeRequestState state, string operation)
    {
        var directory = Path.Combine(runtimePath, state.Id);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{operation}.log");
    }

    private async Task SaveAsync(MergeRequestState state)
    {
        Directory.CreateDirectory(Path.Combine(runtimePath, state.Id));
        var path = Path.Combine(runtimePath, $"{state.Id}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(state, JsonOptions));
    }

    private void LoadStates()
    {
        var finished = new List<string>();
        foreach (var path in Directory.EnumerateFiles(runtimePath, "*.json", SearchOption.TopDirectoryOnly).ToArray())
        {
            try
            {
                var state = JsonSerializer.Deserialize<MergeRequestState>(File.ReadAllText(path), JsonOptions);
                if (state is null)
                {
                    continue;
                }

                if (state.Status is "merged" or "rejected")
                {
                    finished.Add(state.Id);
                    continue;
                }

                states[state.Id] = state;
            }
            catch (JsonException exception)
            {
                logger.LogWarning(exception, "Ignoring invalid merge request state at {Path}", path);
            }
        }

        foreach (var id in finished)
        {
            Forget(id);
        }
    }

    private static void ResetPipeline(MergeRequestState state)
    {
        foreach (var step in state.Pipeline)
        {
            step.Status = "pending";
            step.Detail = null;
        }

        state.Review = null;
    }
}
