using System.Text;
using Microsoft.Extensions.Options;
using Workbench;

var builder = WebApplication.CreateBuilder(args);
var repoRoot = RoulettePaths.FindRepoRoot();
var rouletteSection = builder.Configuration.GetSection(RouletteOptions.SectionName);
builder.Services.Configure<RouletteOptions>(rouletteSection);
builder.Services.PostConfigure<RouletteOptions>(options =>
{
    options.RepoPath = RoulettePaths.Resolve(
        repoRoot, options.RepoPath, RoulettePaths.DefaultRepoPath);
    options.WorktreesPath = RoulettePaths.Resolve(
        repoRoot, options.WorktreesPath, RoulettePaths.DefaultWorktreesPath);
});
builder.Services.AddHttpClient();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<RunManager>();
builder.Services.AddSingleton<ServiceManager>();
builder.Services.AddSingleton<WorkflowManager>();
builder.Services.AddSingleton<SpecManager>();
builder.Services.AddSingleton<MergeRequestManager>();
builder.Services.AddSingleton<ScanManager>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapHealthChecks("/health");

app.MapGet("/api/repo", (IOptions<RouletteOptions> options) =>
{
    var repoPath = options.Value.RepoPath;
    var isGitRepo = RoulettePaths.IsGitRepository(repoPath);
    return Results.Ok(new
    {
        repoPath,
        worktreesPath = options.Value.WorktreesPath,
        exists = Directory.Exists(repoPath),
        isGitRepo
    });
});

app.MapGet("/api/permissions", () => Results.Ok(new Dictionary<string, PermissionProfile>
{
    ["implement"] = new(
        "implement",
        "Worktree implementation",
        MayChangeFiles: true,
        MayRunCommands: true,
        Scope: "Only the merge request's Roulette worktree",
        Tools: ["Read", "Edit", "Write", "Glob", "Grep", "dotnet", "git status"]),
    ["review"] = new(
        "review",
        "Read-only review",
        MayChangeFiles: false,
        MayRunCommands: true,
        Scope: "Merge request worktree, guarded by before/after git status",
        Tools: ["Read", "Glob", "Grep", "git diff", "git status"]),
    ["triage"] = new(
        "triage",
        "Read-only scan triage",
        MayChangeFiles: false,
        MayRunCommands: false,
        Scope: "Scan report and Roulette code; Workbench writes generated FIX specs",
        Tools: ["Read", "Glob", "Grep"])
}));

app.MapGet("/api/services", async (ServiceManager manager, CancellationToken cancellationToken) =>
    Results.Ok(await manager.GetStatusAsync(cancellationToken)));
app.MapPost("/api/services/{id}/start", async (string id, ServiceManager manager) =>
{
    try
    {
        return await manager.StartAsync(id) ? Results.Accepted() : Results.NotFound();
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
});
app.MapPost("/api/services/{id}/stop", async (string id, ServiceManager manager) =>
    await manager.StopAsync(id) ? Results.Ok() : Results.NotFound());
app.MapPost("/api/services/{id}/restart", async (string id, ServiceManager manager) =>
{
    try
    {
        return await manager.RestartAsync(id) ? Results.Accepted() : Results.NotFound();
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
});
app.MapPost("/api/services/start-all", async (ServiceManager manager) =>
{
    try
    {
        await manager.StartAllAsync();
        return Results.Accepted();
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
});
app.MapPost("/api/services/stop-all", async (ServiceManager manager) =>
{
    await manager.StopAllAsync();
    return Results.Ok();
});
app.MapGet("/api/operations/events", async (
    HttpContext context,
    ServiceManager manager) =>
{
    await manager.WriteOperationsAsync(context.Response, context.RequestAborted);
});

app.MapPost("/api/actions/{action}", (
    string action,
    RunManager manager) =>
{
    if (action is not "build" and not "test")
    {
        return Results.NotFound();
    }

    var result = manager.StartDotnet(action);
    return result.Started
        ? Results.Accepted($"/api/runs/{result.Run.Id}", result.Run)
        : Results.Conflict(result.Run);
});
app.MapGet("/api/runs/{id}", (
    string id,
    RunManager runs,
    ScanManager scans) =>
{
    var run = runs.Get(id) ?? scans.Get(id);
    return run is null ? Results.NotFound() : Results.Ok(run);
});
app.MapGet("/api/runs/{id}/events", async (
    string id,
    HttpContext context,
    RunManager runs,
    ScanManager scans) =>
{
    var run = runs.Get(id) ?? scans.Get(id);
    if (run is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await StreamFileAsync(context, run.LogPath, () => run.Status != "running");
});

app.MapGet("/api/specs", (SpecManager manager) => Results.Ok(manager.List()));
app.MapGet("/api/specs/{id}", (string id, SpecManager manager) =>
{
    try
    {
        return Results.Ok(manager.ReadDocument(id));
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});
app.MapPost("/api/specs/{id}/approve", async (string id, SpecManager manager) =>
{
    try
    {
        return SpecStatus(await manager.ApproveAsync(id));
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});
app.MapPost("/api/specs/{id}/done", async (string id, SpecManager manager) =>
{
    try
    {
        return SpecStatus(await manager.MarkDoneAsync(id));
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});
app.MapPost("/api/specs/{id}/delete", async (string id, SpecManager specs, MergeRequestManager mergeRequests) =>
{
    if (mergeRequests.IsOpen(id))
    {
        return Results.Conflict(new { error = "Reject the merge request before deleting this ticket." });
    }

    try
    {
        return SpecStatus(await specs.DeleteAsync(id));
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});
app.MapPost("/api/specs/{id}/implement", async (
    string id,
    MergeRequestManager manager) =>
{
    try
    {
        var result = await manager.ImplementAsync(id);
        return result.Started
            ? Results.Accepted(value: new { message = result.Message })
            : Results.Conflict(new { error = result.Message });
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});

app.MapGet("/api/mrs", async (MergeRequestManager manager) =>
    Results.Ok(await manager.GetViewsAsync()));
app.MapGet("/api/mrs/{id}", async (string id, MergeRequestManager manager) =>
{
    try
    {
        return Results.Ok(await manager.GetViewAsync(id));
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
});
app.MapGet("/api/mrs/{id}/spec", (string id, MergeRequestManager manager) =>
{
    try
    {
        return Results.Ok(manager.ReadSpec(id));
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
});
app.MapGet("/api/mrs/{id}/log", (string id, MergeRequestManager manager) =>
{
    try
    {
        return Results.Ok(new { log = manager.ReadFailedStepLog(id) });
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
});
app.MapPost("/api/mrs/{id}/checks", async (string id, MergeRequestManager manager) =>
    ToActionResult(await manager.RunChecksAsync(id)));
app.MapPost("/api/mrs/{id}/fix-ticket", async (string id, MergeRequestManager manager) =>
    ToActionResult(await manager.WriteFixTicketAsync(id)));
app.MapPost("/api/mrs/{id}/implement-fix", async (string id, MergeRequestManager manager) =>
    ToActionResult(await manager.ImplementFixAsync(id)));
app.MapPost("/api/mrs/{id}/update", async (string id, MergeRequestManager manager) =>
    ToActionResult(await manager.UpdateFromMainAsync(id)));
app.MapPost("/api/mrs/{id}/approve", async (string id, MergeRequestManager manager) =>
    ToCompletionResult(await manager.ApproveAsync(id)));
app.MapPost("/api/mrs/{id}/reject", async (string id, MergeRequestManager manager) =>
    ToCompletionResult(await manager.RejectAsync(id)));

app.MapGet("/api/workflow", (WorkflowManager manager) => Results.Ok(manager.Get()));
app.MapPut("/api/workflow/{variant}", (string variant, WorkflowManager manager) =>
    manager.SetVariant(variant) ? Results.Ok(manager.Get()) : Results.BadRequest());

app.MapPost("/api/scans/{kind}", (
    string kind,
    ScanManager manager) =>
{
    try
    {
        var result = manager.Start(kind);
        return result.Started
            ? Results.Accepted($"/api/runs/{result.Run.Id}", result.Run)
            : Results.Conflict(result.Run);
    }
    catch (ArgumentOutOfRangeException)
    {
        return Results.NotFound();
    }
});
app.MapPost("/api/scans/{kind}/triage", (
    string kind,
    ScanManager manager) =>
{
    try
    {
        var result = manager.StartTriage(kind);
        return result.Started
            ? Results.Accepted($"/api/runs/{result.Run.Id}", result.Run)
            : Results.Conflict(result.Run);
    }
    catch (ArgumentOutOfRangeException)
    {
        return Results.NotFound();
    }
});

app.MapFallbackToFile("index.html");
app.Run();

static IResult ToActionResult((bool Started, string Message) result)
{
    return result.Started
        ? Results.Accepted(value: new { message = result.Message })
        : Results.Conflict(new { error = result.Message });
}

static IResult SpecStatus(SpecStatusResult result)
{
    return result.Committed
        ? Results.Ok(new { message = result.Message })
        : Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status500InternalServerError);
}

static IResult ToCompletionResult((bool Succeeded, string Message) result)
{
    return result.Succeeded
        ? Results.Ok(new { message = result.Message })
        : Results.Conflict(new { error = result.Message });
}

static async Task StreamFileAsync(
    HttpContext context,
    string path,
    Func<bool> completed,
    int? initialTailLines = null)
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";
    long position = 0;
    var initialized = false;
    while (!context.RequestAborted.IsCancellationRequested)
    {
        if (File.Exists(path))
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            if (!initialized)
            {
                position = initialTailLines is { } lines
                    ? FindLineTailOffset(stream, lines)
                    : 0;
                initialized = true;
                await context.Response.WriteAsync("event: reset\ndata: reset\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
            else if (stream.Length < position)
            {
                position = initialTailLines is { } lines
                    ? FindLineTailOffset(stream, lines)
                    : 0;
                await context.Response.WriteAsync("event: reset\ndata: reset\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            if (stream.Length > position)
            {
                stream.Position = position;
                var unread = stream.Length - position;
                var chunkBytes = new byte[unread];
                var read = await stream.ReadAsync(chunkBytes.AsMemory(0, chunkBytes.Length), context.RequestAborted);
                if (read > 0)
                {
                    long consumed = 0;
                    var start = 0;
                    for (var index = 0; index < read; index++)
                    {
                        if (chunkBytes[index] != (byte)'\n')
                        {
                            continue;
                        }

                        var length = index - start;
                        if (length > 0 && chunkBytes[index - 1] == (byte)'\r')
                        {
                            length--;
                        }

                        var line = Encoding.UTF8.GetString(chunkBytes, start, length);
                        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(line));
                        await context.Response.WriteAsync($"data: {payload}\n\n", context.RequestAborted);
                        start = index + 1;
                        consumed = start;
                    }

                    position += consumed;
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
            }
        }

        if (completed() && (!File.Exists(path) || position >= new FileInfo(path).Length))
        {
            await context.Response.WriteAsync("event: done\ndata: done\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            break;
        }

        await Task.Delay(250, context.RequestAborted);
    }
}

static long FindLineTailOffset(FileStream stream, int lineCount)
{
    if (lineCount <= 0 || stream.Length == 0)
    {
        return 0;
    }

    const int chunkSize = 8192;
    var buffer = new byte[chunkSize];
    var remaining = lineCount;
    var pos = stream.Length;
    while (pos > 0 && remaining > 0)
    {
        var readSize = (int)Math.Min(chunkSize, pos);
        pos -= readSize;
        stream.Position = pos;
        var read = stream.Read(buffer, 0, readSize);
        for (var index = read - 1; index >= 0; index--)
        {
            if (buffer[index] != (byte)'\n')
            {
                continue;
            }

            remaining--;
            if (remaining == 0)
            {
                return pos + index + 1;
            }
        }
    }

    return 0;
}
