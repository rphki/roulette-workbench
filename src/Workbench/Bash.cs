namespace Workbench;

/// <summary>
/// The Bash that runs ci/check.sh. Looked up once per Workbench start.
/// </summary>
public static class Bash
{
    public const string MissingMessage =
        "Git Bash not found. Install Git for Windows: ci/check.sh needs its bin\\bash.exe. " +
        "The WSL Bash from System32 is not used.";

    private static readonly Lazy<string?> Located = new(Locate);

    /// <summary>Null when Windows has no suitable Bash.</summary>
    public static string? Path => Located.Value;

    private static string? Locate()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "bash";
        }

        // git.exe is in <Git>\cmd, <Git>\bin or <Git>\mingw64\bin, depending on the PATH setup.
        foreach (var git in ProcessRunner.FindOnPath("git.exe"))
        {
            var folder = Directory.GetParent(git)?.Parent;
            for (var level = 0; level < 2 && folder is not null; level++, folder = folder.Parent)
            {
                var candidate = System.IO.Path.Combine(folder.FullName, "bin", "bash.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // Package managers can put a git.exe shim elsewhere, so look at the default folders too.
        string[] installs =
        [
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git")
        ];
        return installs
            .Select(install => System.IO.Path.Combine(install, "bin", "bash.exe"))
            .FirstOrDefault(File.Exists);
    }
}
