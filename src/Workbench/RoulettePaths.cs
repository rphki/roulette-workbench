namespace Workbench;

/// <summary>
/// Resolves Roulette repository paths so the checked-in configuration works on
/// any machine. Relative values are resolved against the Workbench repository
/// root (the folder that contains Workbench.slnx), independent of the current
/// working directory.
/// </summary>
public static class RoulettePaths
{
    public const string DefaultRepoPath = "../roulette";
    public const string DefaultWorktreesPath = "../roulette-worktrees";

    /// <summary>
    /// Finds the Workbench repository root by walking up from the current
    /// working directory until it finds Workbench.slnx. Falls back to the
    /// current directory when the marker file is not found.
    /// </summary>
    public static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Workbench.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return Directory.GetCurrentDirectory();
    }

    /// <summary>
    /// Resolves one configured path against the repository root. Empty values
    /// fall back to the default, absolute values are kept, and relative values
    /// are combined with the repository root. The result is always absolute
    /// and normalized.
    /// </summary>
    public static string Resolve(string repoRoot, string? configured, string defaultValue)
    {
        var value = string.IsNullOrWhiteSpace(configured) ? defaultValue : configured.Trim();
        return Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(repoRoot, value));
    }

    /// <summary>
    /// Checks that the path exists and looks like a Git repository (a .git
    /// directory or file).
    /// </summary>
    public static bool IsGitRepository(string path) =>
        Directory.Exists(path) &&
        (Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")));
}
