using System.Text.Json.Serialization;

namespace Workbench;

public sealed class RouletteOptions
{
    public const string SectionName = "Roulette";

    public required string RepoPath { get; init; }
    public required string WorktreesPath { get; init; }
}

public sealed record ServiceDefinition(
    string Id,
    string Name,
    string Project,
    int? Port,
    int Order,
    string[]? Args,
    bool Page = false);

public sealed record ServiceView(
    string Id,
    string Name,
    int? Port,
    int Order,
    string State,
    bool Running,
    bool Healthy,
    string? Url,
    string? LastActivity,
    string? ActivityWhen = null,
    string? ActivityRound = null);

public sealed record PermissionProfile(
    string Id,
    string Label,
    bool MayChangeFiles,
    bool MayRunCommands,
    string Scope,
    string[] Tools);

public sealed class RunState
{
    public required string Id { get; init; }
    public required string Action { get; init; }
    public required string LogPath { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? ExitCode { get; set; }
    public string Status { get; set; } = "running";
    public string? Note { get; set; }
}

public sealed class PipelineStep
{
    public required string Name { get; init; }
    public string Status { get; set; } = "pending";
    public string? Detail { get; set; }
}

public sealed class MergeRequestState
{
    public required string Id { get; init; }
    public required string Branch { get; init; }
    public required string WorktreePath { get; init; }
    public required string SpecPath { get; init; }
    public string Status { get; set; } = "implementing";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? ImplementationNote { get; set; }
    public string? Review { get; set; }
    public string? UpdateNote { get; set; }
    public string? FailedLog { get; set; }
    public string? PendingFixId { get; set; }
    public string? FixSpec { get; set; }
    public List<string> FixIds { get; init; } = [];
    public List<PipelineStep> Pipeline { get; set; } = [];

    [JsonIgnore]
    public bool CanAct =>
        Status is not "merged" and not "rejected" &&
        Directory.Exists(WorktreePath);

    [JsonIgnore]
    public bool CanApprove =>
        CanAct &&
        Status == "ready" &&
        PendingFixId is null &&
        Pipeline.Count > 0 &&
        Pipeline.All(step => step.Status == "passed");

    [JsonIgnore]
    public bool CanWriteFixTicket =>
        CanAct &&
        Status == "failed" &&
        PendingFixId is null &&
        Pipeline.Any(step => step.Status == "failed");

    [JsonIgnore]
    public bool CanImplementFix =>
        CanAct &&
        Status == "fix-ticket" &&
        PendingFixId is not null;
}

public sealed record MergeRequestView(
    string Id,
    string Branch,
    string Status,
    DateTimeOffset CreatedAt,
    string? ImplementationNote,
    string? Review,
    string? UpdateNote,
    string? FailedLog,
    string? PendingFixId,
    string? FixSpec,
    IReadOnlyList<PipelineStep> Pipeline,
    bool CanAct,
    bool CanApprove,
    bool CanWriteFixTicket,
    bool CanImplementFix,
    string Diff,
    string Title,
    string Origin,
    string OriginLabel,
    int Round,
    IReadOnlyList<string> FixIds,
    int? ChangedFiles,
    string? Activity);

public sealed class WorkflowFile
{
    public required string ActiveVariant { get; set; }
    public required Dictionary<string, WorkflowVariant> Variants { get; init; }
}

public sealed record WorkflowVariant(
    string Label,
    bool ApproveSpecBeforeImplementation);

public sealed record SpecView(
    string Id,
    string Title,
    bool Approved,
    bool RequiresApproval,
    string Origin,
    string OriginLabel);

public sealed record SpecOriginInfo(string Kind, string Label);

public sealed record SpecDocument(string Id, string Title, string Content);

public sealed record SpecFlag(bool Approved, bool Done);

public sealed record SpecStatusResult(bool Committed, string Message);
