namespace Workbench;

public static class SemgrepTriage
{
    public const string FindingField = "check_id";

    public static string Schema => FindingTriage.Schema(FindingField);

    public static string Prompt(string reportPath)
    {
        return $"""
            Read the Semgrep JSON report at {reportPath} and the Roulette code in this repository.
            Decide every result in the report: fix the code, or do not, and give the reason.
            Do not modify any file. The Workbench writes one FIX ticket for each finding you mark to fix.
            For each result set check_id to the Semgrep check id, fix to true only when the code should change, and reason to why.
            When fix is true, also set title, wrong (what is wrong), evidence (the report and the code), change (what to change), and acceptance.
            Acceptance must name one automated regression test.
            When fix is false, leave title, wrong, evidence, change, and acceptance empty.
            """;
    }
}
