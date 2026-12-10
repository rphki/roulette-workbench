namespace Workbench;

public static class ZapTriage
{
    public const string FindingField = "alert";

    public static string Schema => FindingTriage.Schema(FindingField);

    public static string Prompt(string reportPath)
    {
        return $"""
            Read the ZAP baseline JSON report at {reportPath} and the Roulette code in this repository.
            Decide every alert in the report: fix the code, or do not, and give the reason.
            Do not modify any file. The Workbench writes one FIX ticket for each finding you mark to fix.
            For each alert set alert to the ZAP alert name, fix to true only when the code should change, and reason to why.
            When fix is true, also set title, wrong (what is wrong), evidence (the report and the code), change (what to change), and acceptance.
            Acceptance must name one automated regression test.
            When fix is false, leave title, wrong, evidence, change, and acceptance empty.
            """;
    }
}
