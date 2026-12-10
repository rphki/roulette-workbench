using System.Text.Json;
using System.Text.RegularExpressions;

namespace Workbench;

public static partial class ZapTriage
{
    public const string Schema =
        """
        {"type":"object","properties":{"findings":{"type":"array","items":{"type":"object","properties":{"alert":{"type":"string"},"fix":{"type":"boolean"},"reason":{"type":"string"},"title":{"type":"string"},"wrong":{"type":"string"},"evidence":{"type":"string"},"change":{"type":"string"},"acceptance":{"type":"string"}},"required":["alert","fix","reason"]}}},"required":["findings"]}
        """;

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

    public static bool TryRead(string stdout, out IReadOnlyList<ZapFinding> findings, out string error)
    {
        findings = [];
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0)
        {
            error = "Claude returned no JSON.";
            return false;
        }

        if (TryReadDocument(trimmed, out findings, out error))
        {
            return true;
        }

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            return TryReadDocument(trimmed[start..(end + 1)], out findings, out error);
        }

        return false;
    }

    public static bool NamesRegressionTest(string acceptance)
    {
        return RegressionTest().IsMatch(acceptance);
    }

    public static string Render(string id, string report, ZapFinding finding)
    {
        return $"""
            # {id} · {OneLine(finding.Title)}

            ## Source

            ZAP baseline report: `{report}`

            ## Finding

            {finding.Alert.Trim()}

            {finding.Wrong.Trim()}

            ## Evidence

            {finding.Evidence.Trim()}

            ## Triage

            Fix. {finding.Reason.Trim()}

            ## Change

            {finding.Change.Trim()}

            ## Acceptance

            {finding.Acceptance.Trim()}
            """;
    }

    private static bool TryReadDocument(
        string json,
        out IReadOnlyList<ZapFinding> findings,
        out string error,
        int depth = 0)
    {
        findings = [];
        if (depth > 3)
        {
            error = "Claude JSON is nested too deeply.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("is_error", out var isError) &&
                isError.ValueKind == JsonValueKind.True)
            {
                error = root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String
                    ? result.GetString() ?? "Claude returned an error."
                    : "Claude returned an error.";
                return false;
            }

            var payload = SelectPayload(root, out var nestedJson);
            if (nestedJson is not null)
            {
                return TryReadDocument(nestedJson, out findings, out error, depth + 1);
            }

            if (payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("findings", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                error = "Claude JSON has no findings array.";
                return false;
            }

            var parsed = new List<ZapFinding>();
            foreach (var item in items.EnumerateArray())
            {
                parsed.Add(ReadFinding(item));
            }

            findings = parsed;
            error = "";
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static JsonElement SelectPayload(JsonElement root, out string? nestedJson)
    {
        nestedJson = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return root;
        }

        foreach (var name in new[] { "structured_output", "structuredOutput" })
        {
            if (!root.TryGetProperty(name, out var structured))
            {
                continue;
            }

            if (structured.ValueKind == JsonValueKind.Object)
            {
                return structured;
            }

            if (structured.ValueKind == JsonValueKind.String)
            {
                nestedJson = structured.GetString();
                return root;
            }
        }

        if (root.TryGetProperty("findings", out _))
        {
            return root;
        }

        if (!root.TryGetProperty("result", out var result))
        {
            return root;
        }

        if (result.ValueKind == JsonValueKind.Object)
        {
            return result;
        }

        if (result.ValueKind == JsonValueKind.String)
        {
            nestedJson = result.GetString();
        }

        return root;
    }

    private static ZapFinding ReadFinding(JsonElement item)
    {
        return new ZapFinding(
            Text(item, "alert"),
            item.TryGetProperty("fix", out var fix) && fix.ValueKind == JsonValueKind.True,
            Text(item, "reason"),
            Text(item, "title"),
            Text(item, "wrong"),
            Text(item, "evidence"),
            Text(item, "change"),
            Text(item, "acceptance"),
            item.TryGetProperty("fix", out var present) &&
            present.ValueKind is JsonValueKind.True or JsonValueKind.False);
    }

    private static string Text(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static string OneLine(string value)
    {
        var line = string.Join(' ', value.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return line.Replace("#", "", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\btests?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RegressionTest();
}

public sealed record ZapFinding(
    string Alert,
    bool Fix,
    string Reason,
    string Title,
    string Wrong,
    string Evidence,
    string Change,
    string Acceptance,
    bool HasDecision)
{
    public bool TryValidate(out string problem)
    {
        if (!HasDecision)
        {
            problem = "missing fix decision";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Alert))
        {
            problem = "missing alert";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Reason))
        {
            problem = "missing reason";
            return false;
        }

        if (!Fix)
        {
            problem = "";
            return true;
        }

        if (string.IsNullOrWhiteSpace(Title) ||
            string.IsNullOrWhiteSpace(Wrong) ||
            string.IsNullOrWhiteSpace(Evidence) ||
            string.IsNullOrWhiteSpace(Change) ||
            string.IsNullOrWhiteSpace(Acceptance))
        {
            problem = "missing title, what is wrong, evidence, change, or acceptance";
            return false;
        }

        if (!ZapTriage.NamesRegressionTest(Acceptance))
        {
            problem = "acceptance does not name a regression test";
            return false;
        }

        problem = "";
        return true;
    }
}
