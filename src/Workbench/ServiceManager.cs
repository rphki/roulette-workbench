using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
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
        ReattachRunningProcesses();
    }

    public IReadOnlyList<ServiceDefinition> Catalog => catalog;

    public async Task<IReadOnlyList<ServiceView>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var views = new List<ServiceView>();
        foreach (var item in catalog)
        {
            RefreshProcessEntry(item.Id);
            var running = IsServiceRunning(item.Id);
            var portBusy = item.Port is not null && IsPortInUse(item.Port.Value);
            var healthy = false;
            if (running && item.Port is null)
            {
                healthy = true;
            }
            else if ((running || portBusy) && item.Port is not null)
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

            var active = running || healthy || portBusy;
            views.Add(new ServiceView(
                item.Id,
                item.Name,
                item.Port,
                item.Order,
                healthy ? "healthy" : active ? "running" : "stopped",
                active,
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

        if (item.Port is not null && IsPortInUse(item.Port.Value))
        {
            var message =
                $"Could not start {item.Name}: localhost:{item.Port.Value} is already in use by another process.";
            WriteSystemLog(item.Id, message);
            throw new InvalidOperationException(message);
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
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = options.RepoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("trap '' INT HUP TERM; exec dotnet \"$@\"");
        startInfo.ArgumentList.Add("workbench-dotnet");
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
            managed.Write($"[workbench] Process exited{FormatExitCode(process)}.");
            managed.Flush();
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            processes[item.Id] = managed;
            WritePid(item.Id, process.Id);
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
        var item = catalog.FirstOrDefault(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return false;
        }

        processes.TryRemove(id, out var managed);
        var pid = managed?.Process.Id ?? ReadPid(id);
        try
        {
            if (managed is not null && !managed.Process.HasExited)
            {
                managed.Process.Kill(entireProcessTree: true);
                await managed.Process.WaitForExitAsync();
            }

            if (pid is not null)
            {
                await KillPidTreeAsync(pid.Value);
            }

            if (item.Port is not null && IsPortInUse(item.Port.Value))
            {
                await KillListenersOnPortAsync(item.Port.Value);
            }

            WriteSystemLog(id, "Stopped.");
            TryDeletePid(id);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not stop service {ServiceId}", id);
            return false;
        }
        finally
        {
            managed?.Dispose();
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
        foreach (var managed in processes.Values)
        {
            managed.Dispose();
        }

        processes.Clear();
        GC.SuppressFinalize(this);
    }

    private void ReattachRunningProcesses()
    {
        foreach (var item in catalog)
        {
            var pid = ReadPid(item.Id);
            if (pid is null)
            {
                continue;
            }

            try
            {
                var process = Process.GetProcessById(pid.Value);
                if (process.HasExited)
                {
                    TryDeletePid(item.Id);
                    continue;
                }

                var stream = new FileStream(GetLogPath(item.Id), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var managed = new ManagedProcess(process, stream);
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) =>
                {
                    managed.Write($"[workbench] Process exited{FormatExitCode(process)}.");
                    managed.Flush();
                };
                processes[item.Id] = managed;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                TryDeletePid(item.Id);
            }
        }
    }

    private void RefreshProcessEntry(string id)
    {
        if (!processes.TryGetValue(id, out var managed))
        {
            return;
        }

        if (!managed.Process.HasExited)
        {
            return;
        }

        if (processes.TryRemove(id, out var removed))
        {
            removed.Dispose();
        }

        if (ReadPid(id) is { } pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    TryDeletePid(id);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                TryDeletePid(id);
            }
        }
    }

    private bool IsServiceRunning(string id)
    {
        if (processes.TryGetValue(id, out var managed) && !managed.Process.HasExited)
        {
            return true;
        }

        var pid = ReadPid(id);
        if (pid is null)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid.Value);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            TryDeletePid(id);
            return false;
        }
    }

    private static async Task KillPidTreeAsync(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return;
            }

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // Process is already gone.
        }
    }

    private static async Task KillListenersOnPortAsync(int port)
    {
        var startInfo = new ProcessStartInfo("lsof")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-nP");
        startInfo.ArgumentList.Add($"-iTCP:{port}");
        startInfo.ArgumentList.Add("-sTCP:LISTEN");
        startInfo.ArgumentList.Add("-t");
        using var lookup = new Process { StartInfo = startInfo };
        lookup.Start();
        var output = await lookup.StandardOutput.ReadToEndAsync();
        await lookup.WaitForExitAsync();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(line, out var listenerPid))
            {
                await KillPidTreeAsync(listenerPid);
            }
        }
    }

    private static string FormatExitCode(Process process)
    {
        try
        {
            return $" with code {process.ExitCode}";
        }
        catch (InvalidOperationException)
        {
            // Reattached processes were not started by this Process instance.
            return string.Empty;
        }
    }

    private void WriteSystemLog(string id, string message)
    {
        var path = GetLogPath(id);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        writer.WriteLine($"[workbench] {message}");
    }

    private string GetPidPath(string id)
    {
        return Path.Combine(runtimePath, $"{id}.pid");
    }

    private void WritePid(string id, int pid)
    {
        File.WriteAllText(GetPidPath(id), pid.ToString());
    }

    private int? ReadPid(string id)
    {
        var path = GetPidPath(id);
        if (!File.Exists(path))
        {
            return null;
        }

        var raw = File.ReadAllText(path).Trim();
        return int.TryParse(raw, out var pid) ? pid : null;
    }

    private void TryDeletePid(string id)
    {
        var path = GetPidPath(id);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static bool IsPortInUse(int port)
    {
        return IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Any(endpoint => endpoint.Port == port);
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
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var offset = FindLineTailOffset(stream, 200);
            stream.Position = offset;
            using var reader = new StreamReader(stream);
            string? match = null;
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains("NPC bet", StringComparison.OrdinalIgnoreCase))
                {
                    match = line;
                }
            }

            return match;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static long FindLineTailOffset(FileStream stream, int lineCount)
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
