using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Workbench;

public sealed class ServiceManager : IAsyncDisposable
{
    private readonly RouletteOptions options;
    private readonly IHttpClientFactory clients;
    private readonly ILogger<ServiceManager> logger;
    private readonly string runtimePath;
    private readonly IReadOnlyList<ServiceDefinition> catalog;
    private readonly ConcurrentDictionary<string, ManagedProcess> processes =
        new(StringComparer.OrdinalIgnoreCase);

    public ServiceManager(
        IOptions<RouletteOptions> options,
        IHttpClientFactory clients,
        IWebHostEnvironment environment,
        ILogger<ServiceManager> logger)
    {
        this.options = options.Value;
        this.clients = clients;
        this.logger = logger;
        runtimePath = Path.Combine(environment.ContentRootPath, "..", "..", "runtime", "services");
        Directory.CreateDirectory(runtimePath);
        var catalogPath = Path.Combine(environment.ContentRootPath, "..", "..", "services.json");
        var all = JsonSerializer.Deserialize<List<ServiceDefinition>>(
            File.ReadAllText(catalogPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        catalog = all
            .Where(item =>
            {
                var projectDirectory = Path.Combine(this.options.RepoPath, item.Project);
                return Directory.Exists(projectDirectory) &&
                    Directory.EnumerateFiles(projectDirectory, "*.csproj").Any();
            })
            .OrderBy(item => item.Order)
            .ToArray();
    }

    public IReadOnlyList<ServiceDefinition> Catalog => catalog;

    public async Task<IReadOnlyList<ServiceView>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var views = new List<ServiceView>();
        foreach (var item in catalog)
        {
            var running = processes.TryGetValue(item.Id, out var managed) && !managed.Process.HasExited;
            var healthy = running && item.Port is null;
            if (running && item.Port is not null)
            {
                try
                {
                    using var response = await clients.CreateClient().GetAsync(
                        $"http://localhost:{item.Port}/health",
                        cancellationToken);
                    healthy = response.IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    healthy = false;
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    healthy = false;
                }
            }

            views.Add(new ServiceView(
                item.Id,
                item.Name,
                item.Port,
                item.Order,
                healthy ? "healthy" : running ? "running" : "stopped",
                running,
                healthy,
                item.Port is null ? null : $"http://localhost:{item.Port}",
                ReadLastActivity(item.Id)));
        }

        return views;
    }

    public Task<bool> StartAsync(string id)
    {
        var item = catalog.FirstOrDefault(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return Task.FromResult(false);
        }

        if (processes.TryGetValue(item.Id, out var existing) && !existing.Process.HasExited)
        {
            return Task.FromResult(true);
        }

        if (existing is not null)
        {
            existing.Dispose();
            processes.TryRemove(item.Id, out _);
        }

        var arguments = new List<string>
        {
            "run",
            "--project",
            item.Project,
            "--no-launch-profile",
            "--"
        };
        if (item.Port is not null)
        {
            arguments.Add("--urls");
            arguments.Add($"http://localhost:{item.Port}");
        }

        arguments.AddRange(item.Args ?? []);
        var logPath = GetLogPath(item.Id);
        var stream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = options.RepoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var managed = new ManagedProcess(process, stream);
        process.OutputDataReceived += (_, eventArgs) => managed.Write(eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => managed.Write(eventArgs.Data);
        process.Exited += (_, _) =>
        {
            managed.Write($"[workbench] Process exited with code {process.ExitCode}.");
            managed.Flush();
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            processes[item.Id] = managed;
            managed.Write($"[workbench] Started PID {process.Id}.");
            return Task.FromResult(true);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not start service {ServiceId}", item.Id);
            managed.Write($"[workbench] Start failed: {exception.Message}");
            managed.Dispose();
            return Task.FromResult(false);
        }
    }

    public async Task<bool> StopAsync(string id)
    {
        if (!processes.TryRemove(id, out var managed))
        {
            return catalog.Any(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        try
        {
            if (!managed.Process.HasExited)
            {
                managed.Process.Kill(entireProcessTree: true);
                await managed.Process.WaitForExitAsync();
            }

            managed.Write("[workbench] Stopped.");
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not stop service {ServiceId}", id);
            return false;
        }
        finally
        {
            managed.Dispose();
        }
    }

    public async Task<bool> RestartAsync(string id)
    {
        await StopAsync(id);
        return await StartAsync(id);
    }

    public async Task StartAllAsync()
    {
        foreach (var item in catalog)
        {
            await StartAsync(item.Id);
            if (item.Port is not null)
            {
                await WaitForHealthAsync(item.Port.Value);
            }
        }
    }

    public async Task StopAllAsync()
    {
        foreach (var item in catalog.OrderByDescending(entry => entry.Order))
        {
            await StopAsync(item.Id);
        }
    }

    public string GetLogPath(string id)
    {
        if (!catalog.Any(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new KeyNotFoundException(id);
        }

        return Path.Combine(runtimePath, $"{id}.log");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync();
        GC.SuppressFinalize(this);
    }

    private async Task WaitForHealthAsync(int port)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                using var response = await clients.CreateClient().GetAsync(
                    $"http://localhost:{port}/health");
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Service is still starting.
            }

            await Task.Delay(500);
        }
    }

    private string? ReadLastActivity(string id)
    {
        var path = GetLogPath(id);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return File.ReadLines(path)
                .Reverse()
                .FirstOrDefault(line => line.Contains("NPC bet", StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private sealed class ManagedProcess(Process process, FileStream stream) : IDisposable
    {
        private readonly StreamWriter writer = new(stream) { AutoFlush = true };
        private bool disposed;

        public Process Process { get; } = process;

        public void Write(string? line)
        {
            if (line is null || disposed)
            {
                return;
            }

            lock (writer)
            {
                writer.WriteLine(line);
            }
        }

        public void Flush()
        {
            if (disposed)
            {
                return;
            }

            lock (writer)
            {
                writer.Flush();
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            writer.Dispose();
            Process.Dispose();
        }
    }
}
