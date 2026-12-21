using System.Diagnostics;

namespace Workbench;

public static class ProcessRunner
{
    public static async Task<int> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        string logPath,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string?>? environment = null,
        string? stdoutPath = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await using var log = new FileStream(
            logPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite);
        await using var writer = new StreamWriter(log) { AutoFlush = true };
        StreamWriter? stdoutWriter = null;
        if (stdoutPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(stdoutPath))!);
            stdoutWriter = new StreamWriter(
                new FileStream(stdoutPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            };
        }

        await writer.WriteLineAsync($"$ {fileName} {string.Join(' ', arguments)}");

        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var item in environment)
            {
                startInfo.Environment[item.Key] = item.Value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                lock (writer)
                {
                    writer.WriteLine(eventArgs.Data);
                    stdoutWriter?.WriteLine(eventArgs.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                lock (writer)
                {
                    writer.WriteLine(eventArgs.Data);
                }
            }
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellationToken);
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw;
        }
        catch (Exception exception)
        {
            await writer.WriteLineAsync($"Unable to start command: {exception.Message}");
            return 127;
        }
        finally
        {
            lock (writer)
            {
                stdoutWriter?.Dispose();
            }
        }
    }

    /// <summary>
    /// Returns the first candidate that exists, as an absolute path or on PATH. On Windows, a name
    /// without an extension is tried with the extensions from PATHEXT.
    /// </summary>
    public static string? FindExecutable(params string[] candidates)
    {
        foreach (var candidate in candidates.SelectMany(WithExtensions))
        {
            if (Path.IsPathRooted(candidate))
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                continue;
            }

            if (FindOnPath(candidate).FirstOrDefault() is { } match)
            {
                return match;
            }
        }

        return null;
    }

    public static IEnumerable<string> FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Path.Combine(path, fileName))
            .Where(File.Exists);

    /// <summary>
    /// The Claude CLI. On Windows only claude.exe counts: claude.cmd would run through cmd.exe,
    /// which breaks prompts with line breaks and quotes.
    /// </summary>
    public static string? FindClaude()
    {
        var name = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        return FindExecutable(
            name,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", name));
    }

    private static IEnumerable<string> WithExtensions(string candidate)
    {
        if (!OperatingSystem.IsWindows() || Path.HasExtension(candidate))
        {
            return [candidate];
        }

        return (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(extension => candidate + extension);
    }
}
