using System.Text.RegularExpressions;

namespace Workbench;

/// <summary>
/// Keeps paths of this machine out of tickets. Tickets are committed to the
/// Roulette repo, which does not know where the Workbench or its reports are.
/// </summary>
public static class LocalPaths
{
    public const string SampleReport = "bundled sample report";

    /// <summary>
    /// Names a scan report without its location: the id of the scan run, which
    /// is also the name of its folder under runtime/scans/.
    /// </summary>
    public static string ReportName(string report, string scansPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(report))!;
        return string.Equals(Path.GetDirectoryName(directory), Path.GetFullPath(scansPath), StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(directory)
            : SampleReport;
    }

    /// <summary>
    /// Makes paths inside the given folders relative and shortens the home
    /// folder to "~". Claude reads files by full path and may repeat it.
    /// </summary>
    public static string Remove(string text, params string[] folders)
    {
        foreach (var folder in folders.OrderByDescending(folder => folder.Length))
        {
            text = Replace(text, folder, relative: true);
        }

        return Replace(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), relative: false);
    }

    private static string Replace(string text, string folder, bool relative)
    {
        var parts = folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return text;
        }

        // Claude may write Windows paths with either slash. macOS reports /var and
        // /tmp as /private/var and /private/tmp. The lookarounds match only whole
        // paths, so "roulette" does not match the start of "roulette-worktrees".
        var path = @"(?<![\w.~-])" +
            (folder[0] is '/' or '\\' ? @"(?:/private)?[\\/]+" : "") +
            string.Join(@"[\\/]+", parts.Select(Regex.Escape));
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (relative)
        {
            text = Regex.Replace(text, path + @"[\\/]+(?=[\w.])", "", Options);
        }

        return Regex.Replace(text, path + @"(?![\w-])", relative ? "." : "~", Options);
    }
}
