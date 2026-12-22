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
    private readonly ConcurrentDictionary<string, string> busy = new(StringComparer.OrdinalIgnoreCase);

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

        if (!busy.TryAdd(id, "implement"))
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

        var specFile = SpecFile(state);
        var origin = specFile is null
            ? new SpecOriginInfo("hand", "written by hand")
            : SpecManager.Origin(specFile);
        busy.TryGetValue(state.Id, out var activity);
        return new MergeRequestView(
            state.Id,
            state.Branch,
            state.Status,
            state.CreatedAt,
            state.ImplementationNote,
            state.Review,
            state.UpdateNote,
            state.FailedLog,
            state.PendingFixId,
            state.FixSpec,
            state.Pipeline,
            state.CanAct,
            state.CanApprove,
            state.CanWriteFixTicket,
            state.CanImplementFix,
            await GetDiffAsync(state),
            specFile is null ? state.Id : SpecManager.Title(specFile, state.Id),
            origin.Kind,
            origin.Label,
            1 + state.FixIds.Count + (state.PendingFixId is null ? 0 : 1),
            state.FixIds,
            await CountChangedFilesAsync(state),
            activity);
    }

    public SpecDocument ReadSpec(string id)
    {
        if (!states.TryGetValue(id, out var state) || SpecFile(state) is not { } path)
        {
            throw new KeyNotFoundException(id);
        }

        return new SpecDocument(state.Id, SpecManager.Title(path, state.Id), File.ReadAllText(path));
    }

    // The whole log of the first red step. The step name comes from the stored pipeline, not the browser.
    public string ReadFailedStepLog(string id)
    {
        if (!states.TryGetValue(id, out var state) ||
            state.Pipeline.FirstOrDefault(step => step.Status == "failed") is not { } failed)
        {
            throw new KeyNotFoundException(id);
        }

        var path = Path.Combine(runtimePath, state.Id, $"check-{failed.Name}.log");
        return File.Exists(path) ? File.ReadAllText(path) : state.FailedLog ?? string.Empty;
    }

    // The main checkout loses an untracked spec on Implement, so the worktree copy comes first.
    private static string? SpecFile(MergeRequestState state)
    {
        var inWorktree = Path.Combine(state.WorktreePath, "change-specs", $"{state.Id}.md");
        if (File.Exists(inWorktree))
        {
            return inWorktree;
        }

        return File.Exists(state.SpecPath) ? state.SpecPath : null;
    }

    // Counts changed files on the branch without the change specs themselves.
    private async Task<int?> CountChangedFilesAsync(MergeRequestState state)
    {
        if (!Directory.Exists(state.WorktreePath))
        {
            return null;
        }

        var names = await GitTextAsync(
            state,
            ["diff", "--name-only", "main...HEAD", "--", ".", ":(exclude)bin", ":(exclude)obj", ":(exclude)change-specs"]);
        return names.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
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

    public Task<(bool Started, string Message)> RunChecksAsync(string id) =>
        StartAsync(id, "checks", "Checks started.", state => state.PendingFixId is null
            ? null
            : "Implement or reject the fix ticket first.", RunPipelineAsync);

    public Task<(bool Started, string Message)> WriteFixTicketAsync(string id) =>
        StartAsync(id, "fix-ticket", "Claude is writing the fix ticket.", state => state.CanWriteFixTicket
            ? null
            : "A fix ticket needs a red step and no open fix ticket.", WriteFixTicketCoreAsync);

    public Task<(bool Started, string Message)> ImplementFixAsync(string id) =>
        StartAsync(id, "implement-fix", "Claude is implementing the fix.", state => state.CanImplementFix
            ? null
            : "There is no fix ticket to implement.", ImplementFixCoreAsync);

    private async Task<(bool Started, string Message)> StartAsync(
        string id,
        string activity,
        string startedMessage,
        Func<MergeRequestState, string?> refuse,
        Func<MergeRequestState, Task> work)
    {
        if (!states.TryGetValue(id, out var state))
        {
            return (false, "Merge request not found.");
        }

        var reason = ClosedReason(state) ?? refuse(state);
        if (reason is not null)
        {
            return (false, reason);
        }

        if (!busy.TryAdd(id, activity))
        {
            return (false, "Merge request is busy.");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await work(state);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Action failed for {MergeRequestId}", state.Id);
                state.Status = "failed";
                state.UpdateNote = exception.Message;
                await SaveAsync(state);
            }
            finally
            {
                busy.TryRemove(id, out _);
            }
        });
        await Task.CompletedTask;
        return (true, startedMessage);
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

        if (!busy.TryAdd(id, "update"))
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

        if (!busy.TryAdd(id, "approve"))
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
            foreach (var fixId in state.FixIds)
            {
                await specs.MarkDoneAsync(fixId);
            }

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

        if (!busy.TryAdd(id, "reject"))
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

            var claudeExit = await RunClaudeImplementAsync(state, $"change-specs/{state.Id}.md", setupLog);
            if (claudeExit != 0)
            {
                state.Status = "failed";
                state.ImplementationNote = claudeExit == 127
                    ? "Claude CLI was not found. Nothing was committed."
                    : $"Claude exited with {claudeExit}. Nothing was committed. See implement.log.";
                await SaveAsync(state);
                return;
            }

            state.ImplementationNote = "Claude implementation completed.";
            if (!await CommitAsync(state, $"Implement {state.Id}", setupLog))
            {
                state.Status = "failed";
                state.ImplementationNote += " Git commit failed.";
                await SaveAsync(state);
                return;
            }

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
        state.Status = "pipeline";
        state.Review = null;
        state.FailedLog = null;
        state.Pipeline = await ReadStepsAsync(state);
        await SaveAsync(state);

        foreach (var step in state.Pipeline)
        {
            // ReadStepsAsync returns one failed step when the checks cannot run at all.
            if (step.Status == "failed" || Bash.Path is not { } bash)
            {
                break;
            }

            step.Status = "running";
            await SaveAsync(state);
            var log = GetOperationLog(state, $"check-{step.Name}");
            File.Delete(log);
            var before = await GitTextAsync(state, ["status", "--porcelain"]);
            var exitCode = await ProcessRunner.RunAsync(
                bash,
                ["ci/check.sh", step.Name],
                state.WorktreePath,
                log,
                CancellationToken.None);
            var output = File.Exists(log) ? await File.ReadAllTextAsync(log) : string.Empty;
            if (step.Name == "review")
            {
                state.Review = output;
            }

            step.Status = exitCode == 0 ? "passed" : "failed";
            step.Detail = exitCode == 0 ? $"{step.Name} passed." : $"ci/check.sh {step.Name} exited with {exitCode}.";
            var after = await GitTextAsync(state, ["status", "--porcelain"]);
            if (step.Status == "passed" && !string.Equals(before, after, StringComparison.Ordinal))
            {
                step.Status = "failed";
                step.Detail = $"{step.Name} changed files in the worktree.";
            }

            if (step.Status == "failed")
            {
                state.FailedLog = Tail(output, 60);
                break;
            }
        }

        foreach (var step in state.Pipeline.SkipWhile(item => item.Status != "failed").Skip(1))
        {
            step.Status = "blocked";
            step.Detail = "Blocked by a red step.";
        }

        state.Status = state.Pipeline.All(step => step.Status == "passed") ? "ready" : "failed";
        await SaveAsync(state);
    }

    private async Task<List<PipelineStep>> ReadStepsAsync(MergeRequestState state)
    {
        var script = Path.Combine(state.WorktreePath, "ci", "check.sh");
        if (!File.Exists(script))
        {
            return [new PipelineStep { Name = "check", Status = "failed", Detail = "ci/check.sh not found in the game repo." }];
        }

        if (Bash.Path is not { } bash)
        {
            return [new PipelineStep { Name = "check", Status = "failed", Detail = Bash.MissingMessage }];
        }

        var log = GetOperationLog(state, "check-steps");
        File.Delete(log);
        var exitCode = await ProcessRunner.RunAsync(
            bash,
            ["ci/check.sh", "steps"],
            state.WorktreePath,
            log,
            CancellationToken.None);
        var names = File.Exists(log)
            ? File.ReadAllLines(log).Skip(1).SelectMany(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray()
            : [];
        if (exitCode != 0 || names.Length == 0)
        {
            return [new PipelineStep { Name = "check", Status = "failed", Detail = "ci/check.sh steps returned no steps." }];
        }

        return names.Select(name => new PipelineStep { Name = name }).ToList();
    }

    private async Task WriteFixTicketCoreAsync(MergeRequestState state)
    {
        var failed = state.Pipeline.First(step => step.Status == "failed");
        var log = GetOperationLog(state, "fix-ticket");
        var stdout = Path.Combine(Path.GetDirectoryName(log)!, "fix-ticket.json");
        var prompt =
            $"The step '{failed.Name}' of our checks failed on this branch. " +
            "Read the log below and the code. Write one change spec that fixes the cause. " +
            "Do not change files.\n\nLog of the red step:\n" + (state.FailedLog ?? string.Empty);
        var exitCode = await ProcessRunner.RunAsync(
            ClaudePath(),
            [
                "-p",
                prompt,
                "--permission-mode",
                "dontAsk",
                "--allowedTools",
                "Read,Grep,Glob,Bash(git diff *),Bash(git log *)",
                "--settings",
                "{\"disableAllHooks\": true}",
                "--output-format",
                "json",
                "--json-schema",
                FixSchema
            ],
            state.WorktreePath,
            log,
            CancellationToken.None,
            stdoutPath: stdout);
        if (exitCode != 0 || !TryReadFix(stdout, out var fix))
        {
            state.UpdateNote = "Claude could not write a fix ticket. See fix-ticket.log.";
            await SaveAsync(state);
            return;
        }

        var id = $"FIX-{NextFixNumber(state):00}";
        var text = $"""
            # {id} · {fix.Title}

            ## Source

            Step `{failed.Name}` of `ci/check.sh` failed on merge request `{state.Id}`.

            ## What is wrong

            {fix.Wrong}

            ## Change

            {fix.Change}

            ## Acceptance

            {fix.Acceptance}

            """;
        text = LocalPaths.Remove(text, state.WorktreePath, options.RepoPath);
        var directory = Path.Combine(state.WorktreePath, "change-specs");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, $"{id}.md"), text);
        state.PendingFixId = id;
        state.FixSpec = text;
        state.Status = "fix-ticket";
        state.UpdateNote = $"{id} written. Read it, then implement or reject.";
        await SaveAsync(state);
    }

    private async Task ImplementFixCoreAsync(MergeRequestState state)
    {
        var id = state.PendingFixId!;
        var log = GetOperationLog(state, "implement-fix");
        state.Status = "implementing";
        await SaveAsync(state);
        var exitCode = await RunClaudeImplementAsync(state, $"change-specs/{id}.md", log);
        if (exitCode != 0 || !await CommitAsync(state, $"Fix {id}", log))
        {
            state.Status = "fix-ticket";
            state.UpdateNote = $"Implementing {id} failed. See implement-fix.log.";
            await SaveAsync(state);
            return;
        }

        state.FixIds.Add(id);
        state.PendingFixId = null;
        state.FixSpec = null;
        state.UpdateNote = $"{id} implemented. Checks run again.";
        await RunPipelineAsync(state);
    }

    private Task<int> RunClaudeImplementAsync(MergeRequestState state, string specPath, string log)
    {
        var prompt =
            $"Implement the change spec at {specPath} in this Roulette repository. " +
            "Follow AGENTS.md and existing architecture. Run ci/check.sh fast before you finish. " +
            "You may only edit files inside this worktree. " +
            "Do not edit change-specs/status.json. The workbench marks the spec done on main when this merge request is approved.";
        return ProcessRunner.RunAsync(
            ClaudePath(),
            [
                "-p",
                prompt,
                "--permission-mode",
                "acceptEdits",
                "--allowedTools",
                "Read,Edit,Write,Glob,Grep,Bash(dotnet:*),Bash(git status:*),Bash(ci/check.sh:*)"
            ],
            state.WorktreePath,
            log,
            CancellationToken.None);
    }

    // The pipeline runs every check after this commit, so the local pre-commit hook is skipped here.
    private async Task<bool> CommitAsync(MergeRequestState state, string message, string log)
    {
        await ProcessRunner.RunAsync("git", ["add", "-A"], state.WorktreePath, log, CancellationToken.None);
        var exitCode = await ProcessRunner.RunAsync(
            "git",
            ["commit", "--no-verify", "-m", message],
            state.WorktreePath,
            log,
            CancellationToken.None);
        return exitCode == 0;
    }

    private const string FixSchema =
        "{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"wrong\":{\"type\":\"string\"},\"change\":{\"type\":\"string\"},\"acceptance\":{\"type\":\"string\"}},\"required\":[\"title\",\"wrong\",\"change\",\"acceptance\"]}";

    private sealed record FixTicket(string Title, string Wrong, string Change, string Acceptance);

    private static bool TryReadFix(string stdoutPath, out FixTicket fix)
    {
        fix = new FixTicket("", "", "", "");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(stdoutPath));
            if (!document.RootElement.TryGetProperty("structured_output", out var output))
            {
                return false;
            }

            string Read(string name) => output.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
            fix = new FixTicket(Read("title"), Read("wrong"), Read("change"), Read("acceptance"));
            return fix.Title.Length > 0 && fix.Change.Length > 0;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return false;
        }
    }

    private int NextFixNumber(MergeRequestState state)
    {
        var folders = new List<string> { Path.Combine(options.RepoPath, "change-specs") };
        if (Directory.Exists(options.WorktreesPath))
        {
            folders.AddRange(Directory.EnumerateDirectories(options.WorktreesPath)
                .Select(path => Path.Combine(path, "change-specs")));
        }

        return folders
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "FIX-*.md"))
            .Select(Path.GetFileNameWithoutExtension)
            .Select(name => int.TryParse(name.AsSpan(4), out var value) ? value : 0)
            .DefaultIfEmpty()
            .Max() + 1;
    }

    private static string ClaudePath() => ProcessRunner.FindClaude() ?? "claude";

    private static string Tail(string text, int lines)
    {
        var all = text.Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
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

                var resolveExit = await ProcessRunner.RunAsync(
                    ClaudePath(),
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

                await CommitAsync(state, $"Merge main into {state.Branch}", log);
            }

            state.UpdateNote = "Updated from main. Checks run again.";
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
