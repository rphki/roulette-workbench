using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Workbench;

public sealed class WorkflowManager(IWebHostEnvironment environment)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string rootPath = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "..", ".."));
    private readonly object gate = new();

    public WorkflowFile Get()
    {
        lock (gate)
        {
            return JsonSerializer.Deserialize<WorkflowFile>(
                File.ReadAllText(Path.Combine(rootPath, "workflow.json")),
                JsonOptions) ?? throw new InvalidOperationException("workflow.json is invalid.");
        }
    }

    public WorkflowVariant Active
    {
        get
        {
            var workflow = Get();
            return workflow.Variants[workflow.ActiveVariant];
        }
    }

    public bool SetVariant(string variant)
    {
        lock (gate)
        {
            var workflow = Get();
            if (!workflow.Variants.ContainsKey(variant))
            {
                return false;
            }

            workflow.ActiveVariant = variant;
            File.WriteAllText(
                Path.Combine(rootPath, "workflow.json"),
                JsonSerializer.Serialize(workflow, JsonOptions));
            return true;
        }
    }
}

public sealed class SpecManager(
    IOptions<RouletteOptions> options,
    IWebHostEnvironment environment,
    WorkflowManager workflow)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string repoPath = options.Value.RepoPath;
    private readonly string specDirectory = Path.Combine(options.Value.RepoPath, "change-specs");
    private readonly string statusLogDirectory = Path.GetFullPath(
        Path.Combine(environment.ContentRootPath, "..", "..", "runtime", "status"));
    private readonly object gate = new();

    public IReadOnlyList<SpecView> List()
    {
        var requiresApproval = workflow.Active.ApproveSpecBeforeImplementation;
        var status = Read();
        return Directory.EnumerateFiles(specDirectory, "*.md")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                var id = Path.GetFileNameWithoutExtension(path);
                status.TryGetValue(id, out var flag);
                return (path, id, flag);
            })
            .Where(item => item.flag is not { Done: true })
            .Select(item =>
            {
                var origin = Origin(item.path);
                return new SpecView(
                    item.id,
                    Title(item.path, item.id),
                    item.flag?.Approved == true,
                    requiresApproval,
                    origin.Kind,
                    origin.Label);
            })
            .ToArray();
    }

    public SpecDocument ReadDocument(string id)
    {
        var path = GetPath(id);
        return new SpecDocument(id, Title(path, id), File.ReadAllText(path));
    }

    public string GetPath(string id)
    {
        ValidateId(id);
        var path = Path.Combine(specDirectory, $"{id}.md");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Change spec does not exist.", path);
        }

        return path;
    }

    public bool IsApproved(string id)
    {
        ValidateId(id);
        return Read().TryGetValue(id, out var flag) && flag.Approved;
    }

    public Task<SpecStatusResult> ApproveAsync(string id)
    {
        _ = GetPath(id);
        var changed = Update(id, flag => flag with { Approved = true });
        return changed
            ? CommitAsync($"Approve spec {id}")
            : Task.FromResult(new SpecStatusResult(true, $"{id} is already approved."));
    }

    public Task<SpecStatusResult> MarkDoneAsync(string id)
    {
        _ = GetPath(id);
        var changed = Update(id, flag => flag with { Approved = true, Done = true });
        return changed
            ? CommitAsync($"Mark {id} done")
            : Task.FromResult(new SpecStatusResult(true, $"{id} is already done."));
    }

    public async Task<SpecStatusResult> DeleteAsync(string id)
    {
        var path = GetPath(id);
        var statusRemoved = RemoveStatus(id);
        var tracked = await IsTrackedAsync(id);
        File.Delete(path);
        if (!tracked && !statusRemoved)
        {
            return new SpecStatusResult(true, $"Deleted {id}.");
        }

        var paths = new List<string>();
        if (statusRemoved)
        {
            paths.Add("change-specs/status.json");
        }

        if (tracked)
        {
            paths.Add($"change-specs/{id}.md");
        }

        return await CommitAsync($"Discard spec {id}", paths);
    }

    public async Task<bool> IsTrackedAsync(string id)
    {
        ValidateId(id);
        Directory.CreateDirectory(statusLogDirectory);
        var logPath = Path.Combine(statusLogDirectory, $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-ls.files.log");
        var exitCode = await ProcessRunner.RunAsync(
            "git",
            ["ls-files", "--error-unmatch", "--", $"change-specs/{id}.md"],
            repoPath,
            logPath,
            CancellationToken.None);
        return exitCode == 0;
    }

    public async Task RemoveUntrackedAsync(string id)
    {
        var path = GetPath(id);
        if (await IsTrackedAsync(id))
        {
            return;
        }

        File.Delete(path);
    }

    // Triage and fix tickets carry a "## Source" section written by the Workbench.
    // Any other spec counts as written by hand.
    public static SpecOriginInfo Origin(string path)
    {
        var lines = File.ReadLines(path).Take(40).ToArray();
        var index = Array.FindIndex(lines, line => line.Trim() == "## Source");
        var source = index < 0
            ? string.Empty
            : lines.Skip(index + 1).FirstOrDefault(line => line.Trim().Length > 0) ?? string.Empty;
        if (source.StartsWith("ZAP", StringComparison.Ordinal))
        {
            return new SpecOriginInfo("triage", "Triage · ZAP");
        }

        if (source.StartsWith("Semgrep", StringComparison.Ordinal))
        {
            return new SpecOriginInfo("triage", "Triage · Semgrep");
        }

        if (source.Contains("ci/check.sh", StringComparison.Ordinal))
        {
            return new SpecOriginInfo("fix", "Fix ticket from a red step");
        }

        return new SpecOriginInfo("hand", "written by hand");
    }

    public static string Title(string path, string id)
    {
        return File.ReadLines(path).FirstOrDefault()?.TrimStart('#', ' ') ?? id;
    }

    private bool Update(string id, Func<SpecFlag, SpecFlag> change)
    {
        lock (gate)
        {
            var status = Read();
            var current = status.TryGetValue(id, out var existing)
                ? existing
                : new SpecFlag(false, false);
            var next = change(current);
            if (next == current)
            {
                return false;
            }

            status[id] = next;
            Write(status);
            return true;
        }
    }

    private Dictionary<string, SpecFlag> Read()
    {
        var path = StatusPath();
        if (!File.Exists(path))
        {
            return new Dictionary<string, SpecFlag>(StringComparer.OrdinalIgnoreCase);
        }

        var status = JsonSerializer.Deserialize<Dictionary<string, SpecFlag>>(
            File.ReadAllText(path),
            JsonOptions) ?? new Dictionary<string, SpecFlag>();
        return new Dictionary<string, SpecFlag>(status, StringComparer.OrdinalIgnoreCase);
    }

    private void Write(Dictionary<string, SpecFlag> status)
    {
        var ordered = status
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        File.WriteAllText(StatusPath(), JsonSerializer.Serialize(ordered, JsonOptions) + "\n");
    }

    private string StatusPath() => Path.Combine(specDirectory, "status.json");

    private bool RemoveStatus(string id)
    {
        lock (gate)
        {
            var status = Read();
            if (status.TryGetValue(id, out var flag) && flag.Done)
            {
                throw new InvalidOperationException($"{id} is finished and stays in change-specs.");
            }

            if (!status.Remove(id))
            {
                return false;
            }

            Write(status);
            return true;
        }
    }

    private Task<SpecStatusResult> CommitAsync(string message) =>
        CommitAsync(message, ["change-specs/status.json"]);

    private async Task<SpecStatusResult> CommitAsync(string message, IReadOnlyList<string> paths)
    {
        Directory.CreateDirectory(statusLogDirectory);
        var logPath = Path.Combine(statusLogDirectory, $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}.log");
        var addArguments = new List<string> { "add", "-A", "--" };
        addArguments.AddRange(paths);
        var add = await ProcessRunner.RunAsync(
            "git",
            addArguments,
            repoPath,
            logPath,
            CancellationToken.None);
        if (add != 0)
        {
            return new SpecStatusResult(false, "The change was saved, but git add failed. See the status log.");
        }

        var staged = await ProcessRunner.RunAsync(
            "git",
            ["diff", "--cached", "--quiet", "--", .. paths],
            repoPath,
            logPath,
            CancellationToken.None);
        if (staged == 0)
        {
            return new SpecStatusResult(true, message);
        }

        var commitArguments = new List<string> { "commit", "-m", message, "--" };
        commitArguments.AddRange(paths);
        var commit = await ProcessRunner.RunAsync(
            "git",
            commitArguments,
            repoPath,
            logPath,
            CancellationToken.None);
        return commit == 0
            ? new SpecStatusResult(true, message)
            : new SpecStatusResult(false, "The change was saved, but the commit failed. See the status log.");
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) ||
            id.Length > 80 ||
            id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new ArgumentException("Invalid ID.", nameof(id));
        }
    }
}
