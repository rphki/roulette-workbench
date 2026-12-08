using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Workbench;

public sealed class RunManager(
    IOptions<RouletteOptions> options,
    IWebHostEnvironment environment,
    ILogger<RunManager> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly ConcurrentDictionary<string, RunState> active = new(StringComparer.OrdinalIgnoreCase);
    private readonly string runtimePath = Path.Combine(environment.ContentRootPath, "..", "..", "runtime");

    public IEnumerable<RunState> Active => active.Values;

    public RunState? Get(string runId)
    {
        return active.Values.FirstOrDefault(run => run.Id == runId) ??
            LoadRun(runId);
    }

    public (bool Started, RunState Run) StartDotnet(string action)
    {
        var existing = active.Values.FirstOrDefault(
            run => run.Action.Equals(action, StringComparison.OrdinalIgnoreCase) && run.Status == "running");
        if (existing is not null)
        {
            return (false, existing);
        }

        var verb = action switch
        {
            "build" => "build",
            "test" => "test",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var run = Create(action);
        if (!active.TryAdd(run.Id, run))
        {
            throw new InvalidOperationException("Could not register run.");
        }

        _ = ExecuteAsync(run, "dotnet", [verb], options.Value.RepoPath, CancellationToken.None);
        return (true, run);
    }

    public RunState Create(string action)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        var id = $"{stamp}-{action}";
        var directory = Path.Combine(runtimePath, "runs", id);
        Directory.CreateDirectory(directory);
        return new RunState
        {
            Id = id,
            Action = action,
            LogPath = Path.Combine(directory, "run.log"),
            StartedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task ExecuteAsync(
        RunState run,
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        string? successNote = null)
    {
        active.TryAdd(run.Id, run);
        try
        {
            run.ExitCode = await ProcessRunner.RunAsync(
                fileName,
                arguments,
                workingDirectory,
                run.LogPath,
                cancellationToken);
            run.Status = run.ExitCode == 0 ? "succeeded" : "failed";
            run.Note = run.ExitCode == 0 ? successNote : $"Command exited with {run.ExitCode}.";
        }
        catch (OperationCanceledException)
        {
            run.Status = "cancelled";
            run.Note = "Run was cancelled.";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Run {RunId} failed", run.Id);
            run.Status = "failed";
            run.Note = exception.Message;
        }
        finally
        {
            run.FinishedAt = DateTimeOffset.UtcNow;
            await SaveAsync(run);
        }
    }

    private async Task SaveAsync(RunState run)
    {
        var resultPath = Path.Combine(Path.GetDirectoryName(run.LogPath)!, "result.json");
        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(run, JsonOptions));
    }

    private RunState? LoadRun(string id)
    {
        var resultPath = Path.Combine(runtimePath, "runs", id, "result.json");
        if (!File.Exists(resultPath))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RunState>(File.ReadAllText(resultPath), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
