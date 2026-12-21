using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text;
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
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, ManagedProcess> processes =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim sharedProjectGate = new(1, 1);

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
        LoadRoundClock();
    }

    public IReadOnlyList<ServiceDefinition> Catalog => catalog;

    public async Task<IReadOnlyList<ServiceView>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var views = await Task.WhenAll(catalog.Select(item => BuildViewAsync(item, cancellationToken)));
        return views;
    }

    public async Task WriteOperationsAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers.Connection = "keep-alive";

        var positions = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        string? previous = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var services = await GetStatusAsync(cancellationToken);
                var payload = JsonSerializer.Serialize(services, JsonOptions);
                if (!string.Equals(payload, previous, StringComparison.Ordinal))
                {
                    previous = payload;
                    await WriteEventAsync(response, "snapshot", payload, cancellationToken);
                }

                foreach (var item in catalog)
                {
                    foreach (var update in ReadLogUpdates(item.Id, positions))
                    {
                        if (update.Reset)
                        {
                            var reset = JsonSerializer.Serialize(new { id = item.Id }, JsonOptions);
                            await WriteEventAsync(response, "log-reset", reset, cancellationToken);
                        }

                        if (update.Line is not null)
                        {
                            var line = JsonSerializer.Serialize(
                                new { id = item.Id, line = update.Line },
                                JsonOptions);
                            await WriteEventAsync(response, "log", line, cancellationToken);
                        }
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The browser closed the Operations stream.
        }
    }

    public async Task<bool> StartAsync(string id)
    {
        var item = catalog.FirstOrDefault(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return false;
        }

        if (catalog.Count(entry => entry.Project == item.Project) == 1)
        {
            return Start(item, build: true);
        }

        // Entries that share a project must not build it at the same time. Windows locks the files.
        await sharedProjectGate.WaitAsync();
        try
        {
            if (IsServiceRunning(item.Id))
            {
                return true;
            }

            var logPath = GetLogPath(item.Id);
            // Clear the log instead of deleting it: Windows refuses that while the page reads it.
            await using (new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
            }

            var exitCode = await ProcessRunner.RunAsync(
                "dotnet",
                ["build", item.Project, "--nologo", "-v", "quiet"],
                options.RepoPath,
                logPath,
                CancellationToken.None);
            return exitCode == 0 && Start(item, build: false);
        }
        finally
        {
            sharedProjectGate.Release();
        }
    }

    private bool Start(ServiceDefinition item, bool build)
    {
        if (processes.TryGetValue(item.Id, out var existing) && !existing.Process.HasExited)
        {
            return true;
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
            "--no-launch-profile"
        };
        if (!build)
        {
            arguments.Add("--no-build");
        }

        arguments.Add("--");
        if (item.Port is not null)
        {
            arguments.Add("--urls");
            arguments.Add($"http://localhost:{item.Port}");
        }

        arguments.AddRange(item.Args ?? []);
        var logPath = GetLogPath(item.Id);
        var stream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        // Ctrl+C in the Workbench terminal must not end the services. On Windows, CreateNoWindow
        // gives the service its own console. Elsewhere, a shell ignores the signals.
        var startInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "dotnet" : "/bin/sh")
        {
            WorkingDirectory = options.RepoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (!OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("trap '' INT HUP TERM; exec dotnet \"$@\"");
            startInfo.ArgumentList.Add("workbench-dotnet");
        }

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
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not start service {ServiceId}", item.Id);
            managed.Write($"[workbench] Start failed: {exception.Message}");
            managed.Dispose();
            return false;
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
        sharedProjectGate.Dispose();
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
        var listeners = OperatingSystem.IsWindows()
            ? ParseNetstat(await ReadOutputAsync("netstat", ["-ano"]), port)
            : ParsePids(await ReadOutputAsync("lsof", ["-nP", $"-iTCP:{port}", "-sTCP:LISTEN", "-t"]));
        foreach (var listenerPid in listeners.Distinct())
        {
            await KillPidTreeAsync(listenerPid);
        }
    }

    private static async Task<string> ReadOutputAsync(string fileName, string[] arguments)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var lookup = new Process { StartInfo = startInfo };
        lookup.Start();
        var output = await lookup.StandardOutput.ReadToEndAsync();
        await lookup.WaitForExitAsync();
        return output;
    }

    private static IEnumerable<int> ParsePids(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => int.TryParse(line, out var pid) ? pid : 0)
            .Where(pid => pid > 0);

    // Columns: protocol, local address, foreign address, state, PID. Windows translates the state,
    // so a listener is recognized by its foreign port 0.
    private static IEnumerable<int> ParseNetstat(string output, int port) =>
        output.Split('\n')
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(columns => columns.Length == 5
                && columns[0] == "TCP"
                && columns[1].EndsWith($":{port}", StringComparison.Ordinal)
                && columns[2].EndsWith(":0", StringComparison.Ordinal))
            .Select(columns => int.TryParse(columns[4], out var pid) ? pid : 0)
            .Where(pid => pid > 0);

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
        return int.TryParse(raw, out var pid) && IsDotnetProcess(pid) ? pid : null;
    }

    // The system can give the PID of a stopped service to another program. Never adopt or stop that one.
    private static bool IsDotnetProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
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

    private async Task<ServiceView> BuildViewAsync(
        ServiceDefinition item,
        CancellationToken cancellationToken)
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
            healthy = await ProbeHealthAsync(item.Port.Value, cancellationToken);
        }

        var active = running || healthy || portBusy;
        var activity = DescribeRound(item.Id);
        return new ServiceView(
            item.Id,
            item.Name,
            item.Port,
            item.Order,
            healthy ? "healthy" : active ? "running" : "stopped",
            active,
            healthy,
            item.Page && item.Port is not null ? $"http://localhost:{item.Port}" : null,
            ReadLastBetLine(item.Id),
            activity.When,
            activity.Round);
    }

    private async Task<bool> ProbeHealthAsync(int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var response = await clients.CreateClient().GetAsync(
                $"http://localhost:{port}/health",
                timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private static async Task WriteEventAsync(
        HttpResponse response,
        string name,
        string data,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync($"event: {name}\ndata: {data}\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private List<LogUpdate> ReadLogUpdates(string id, Dictionary<string, long> positions)
    {
        var updates = new List<LogUpdate>();
        var path = GetLogPath(id);
        var position = positions.GetValueOrDefault(id, -1);
        if (!File.Exists(path))
        {
            if (position >= 0)
            {
                positions[id] = -1;
                updates.Add(new LogUpdate(true, null));
            }

            return updates;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (position < 0)
            {
                position = FindLineTailOffset(stream, 150);
            }
            else if (stream.Length < position)
            {
                updates.Add(new LogUpdate(true, null));
                position = FindLineTailOffset(stream, 150);
            }

            if (stream.Length > position)
            {
                stream.Position = position;
                var unread = (int)Math.Min(stream.Length - position, 64 * 1024);
                var chunkBytes = new byte[unread];
                var read = stream.Read(chunkBytes, 0, unread);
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

                    if (length > 0)
                    {
                        updates.Add(new LogUpdate(false, Encoding.UTF8.GetString(chunkBytes, start, length)));
                    }

                    start = index + 1;
                    consumed = start;
                }

                position += consumed;
            }

            positions[id] = position;
        }
        catch (IOException)
        {
            // The log is being replaced. The next pass reads the new file.
        }

        return updates;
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

    private string? ReadLastBetLine(string id)
    {
        return ReadLastBet(id)?.Line;
    }

    private RoundLabel DescribeRound(string id)
    {
        var bet = ReadLastBet(id);
        if (bet is null)
        {
            return default;
        }

        return ObserveRound(bet.Value.Table, bet.Value.RoundId, DateTimeOffset.Now);
    }

    private BetSight? ReadLastBet(string id)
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
            BetSight? match = null;
            while (reader.ReadLine() is { } line)
            {
                var table = Token(line, "Table");
                var roundId = Token(line, "RoundId");
                if (table is null || roundId is null ||
                    !line.Contains("NPC bet", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                match = new BetSight(line, table, roundId);
            }

            return match;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private RoundLabel ObserveRound(string table, string roundId, DateTimeOffset seenAt)
    {
        lock (roundClockGate)
        {
            if (!roundClocks.TryGetValue(table, out var clock))
            {
                clock = new TableRoundClock();
                roundClocks[table] = clock;
            }

            if (clock.Rounds.TryGetValue(roundId, out var existing))
            {
                return new RoundLabel(FormatHour(clock.Hour), $"Round {existing}");
            }

            var hour = new DateTimeOffset(
                seenAt.Year,
                seenAt.Month,
                seenAt.Day,
                seenAt.Hour,
                0,
                0,
                seenAt.Offset);
            if (clock.Rounds.Count == 0 || clock.Hour != hour)
            {
                clock.Hour = hour;
                clock.Next = 1;
                clock.Rounds.Clear();
            }

            var number = clock.Next++;
            clock.Rounds[roundId] = number;
            SaveRoundClock();
            return new RoundLabel(FormatHour(clock.Hour), $"Round {number}");
        }
    }

    private void LoadRoundClock()
    {
        if (!File.Exists(RoundClockPath))
        {
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, TableRoundClock>>(
                File.ReadAllText(RoundClockPath),
                JsonOptions);
            if (stored is null)
            {
                return;
            }

            foreach (var (table, clock) in stored)
            {
                clock.Rounds = new Dictionary<string, int>(
                    clock.Rounds ?? new Dictionary<string, int>(),
                    StringComparer.Ordinal);
                roundClocks[table] = clock;
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            logger.LogWarning(exception, "Could not read the round clock");
        }
    }

    private void SaveRoundClock()
    {
        var json = JsonSerializer.Serialize(roundClocks, JsonOptions);
        File.WriteAllText(RoundClockPath, json);
    }

    private static string FormatHour(DateTimeOffset hour)
    {
        return hour.ToString("MMM d HH", CultureInfo.InvariantCulture) + ":00";
    }

    private static string? Token(string line, string key)
    {
        var marker = key + "=";
        var start = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = line.IndexOf(' ', start);
        return end < 0 ? line[start..] : line[start..end];
    }

    private string RoundClockPath => Path.Combine(runtimePath, "round-clock.json");

    private readonly object roundClockGate = new();

    private readonly Dictionary<string, TableRoundClock> roundClocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct BetSight(string Line, string Table, string RoundId);

    private readonly record struct RoundLabel(string? When, string? Round);

    private sealed class TableRoundClock
    {
        public DateTimeOffset Hour { get; set; }

        public int Next { get; set; } = 1;

        public Dictionary<string, int> Rounds { get; set; } = new(StringComparer.Ordinal);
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

    private readonly record struct LogUpdate(bool Reset, string? Line);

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
