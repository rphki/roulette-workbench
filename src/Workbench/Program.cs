using System.Text;
using Workbench;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<RouletteOptions>(
    builder.Configuration.GetSection(RouletteOptions.SectionName));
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
        Scope: "Scan report only; Workbench writes generated FIX specs",
        Tools: ["Read", "Glob", "Grep"])
}));

app.MapGet("/api/services", async (ServiceManager manager, CancellationToken cancellationToken) =>
    Results.Ok(await manager.GetStatusAsync(cancellationToken)));
app.MapPost("/api/services/{id}/start", async (string id, ServiceManager manager) =>
    await manager.StartAsync(id) ? Results.Accepted() : Results.NotFound());
app.MapPost("/api/services/{id}/stop", async (string id, ServiceManager manager) =>
    await manager.StopAsync(id) ? Results.Ok() : Results.NotFound());
app.MapPost("/api/services/{id}/restart", async (string id, ServiceManager manager) =>
    await manager.RestartAsync(id) ? Results.Accepted() : Results.NotFound());
app.MapPost("/api/services/start-all", async (ServiceManager manager) =>
{
    await manager.StartAllAsync();
    return Results.Accepted();
});
app.MapPost("/api/services/stop-all", async (ServiceManager manager) =>
{
    await manager.StopAllAsync();
    return Results.Ok();
});
app.MapGet("/api/services/{id}/events", async (
    string id,
    HttpContext context,
    ServiceManager manager) =>
{
    string path;
    try
    {
        path = manager.GetLogPath(id);
    }
    catch (KeyNotFoundException)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await StreamFileAsync(context, path, () => false);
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
app.MapPost("/api/specs/{id}/approve", (string id, SpecManager manager) =>
{
    try
    {
        manager.Approve(id);
        return Results.Ok();
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException)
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
app.MapPost("/api/mrs/{id}/review", async (string id, MergeRequestManager manager) =>
    ToActionResult(await manager.ReviewAsync(id)));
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
app.MapPost("/api/scans/{kind}/triage", async (
    string kind,
    ScanManager manager) =>
{
    try
    {
        var result = await manager.TriageAsync(kind);
        return Results.Ok(new { id = result.Id, path = result.Path });
    }
    catch (ArgumentOutOfRangeException)
    {
        return Results.NotFound();
    }
});

var serviceManager = app.Services.GetRequiredService<ServiceManager>();
app.Lifetime.ApplicationStopping.Register(() =>
    serviceManager.StopAllAsync().GetAwaiter().GetResult());

app.MapFallbackToFile("index.html");
app.Run();

static IResult ToActionResult((bool Started, string Message) result)
{
    return result.Started
        ? Results.Accepted(value: new { message = result.Message })
        : Results.Conflict(new { error = result.Message });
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
    Func<bool> completed)
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";
    long position = 0;
    while (!context.RequestAborted.IsCancellationRequested)
    {
        if (File.Exists(path))
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            stream.Position = Math.Min(position, stream.Length);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(context.RequestAborted) is { } line)
            {
                var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(line));
                await context.Response.WriteAsync($"data: {payload}\n\n", context.RequestAborted);
            }

            position = stream.Position;
            await context.Response.Body.FlushAsync(context.RequestAborted);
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
