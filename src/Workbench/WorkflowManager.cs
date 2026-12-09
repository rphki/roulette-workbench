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
    private readonly string specDirectory = Path.Combine(options.Value.RepoPath, "change-specs");
    private readonly string approvalDirectory = Path.GetFullPath(
        Path.Combine(environment.ContentRootPath, "..", "..", "runtime", "spec-approvals"));

    public IReadOnlyList<SpecView> List()
    {
        var requiresApproval = workflow.Active.ApproveSpecBeforeImplementation;
        return Directory.EnumerateFiles(specDirectory, "*.md")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                var id = Path.GetFileNameWithoutExtension(path);
                var title = File.ReadLines(path).FirstOrDefault()?.TrimStart('#', ' ') ?? id;
                return new SpecView(id, title, Path.GetFileName(path), IsApproved(id), requiresApproval);
            })
            .ToArray();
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
        return File.Exists(Path.Combine(approvalDirectory, $"{id}.approved"));
    }

    public void Approve(string id)
    {
        _ = GetPath(id);
        Directory.CreateDirectory(approvalDirectory);
        File.WriteAllText(
            Path.Combine(approvalDirectory, $"{id}.approved"),
            DateTimeOffset.UtcNow.ToString("O"));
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
