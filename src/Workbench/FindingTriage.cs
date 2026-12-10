using System.Text.Json;
using System.Text.RegularExpressions;

namespace Workbench;

public static partial class FindingTriage
{
    public static string Schema(string findingField)
    {
        return "{\"type\":\"object\",\"properties\":{\"findings\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"" +
            findingField +
            "\":{\"type\":\"string\"},\"fix\":{\"type\":\"boolean\"},\"reason\":{\"type\":\"string\"},\"title\":{\"type\":\"string\"},\"wrong\":{\"type\":\"string\"},\"evidence\":{\"type\":\"string\"},\"change\":{\"type\":\"string\"},\"acceptance\":{\"type\":\"string\"}},\"required\":[\"" +
            findingField +
            "\",\"fix\",\"reason\"]}}},\"required\":[\"findings\"]}";
    }

    public static bool TryRead(
        string stdout,
        string findingField,
        out IReadOnlyList<TriageFinding> findings,
        out string error)
    {
        findings = [];
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0)
        {
            error = "Claude returned no JSON.";
            return false;
        }

        if (TryReadDocument(trimmed, findingField, out findings, out error))
        {
            return true;
        }

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            return TryReadDocument(trimmed[start..(end + 1)], findingField, out findings, out error);
        }

        return false;
    }

    public static bool NamesRegressionTest(string acceptance)
    {
        return RegressionTest().IsMatch(acceptance);
    }

    public static string Render(string id, string sourceLabel, string report, TriageFinding finding)
    {
        return $"""
            # {id} · {OneLine(finding.Title)}

            ## Source

            {sourceLabel}: `{report}`

            ## Finding

            {finding.Name.Trim()}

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
        string findingField,
        out IReadOnlyList<TriageFinding> findings,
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
                return TryReadDocument(nestedJson, findingField, out findings, out error, depth + 1);
            }

            if (payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("findings", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                error = "Claude JSON has no findings array.";
                return false;
            }

            var parsed = new List<TriageFinding>();
            foreach (var item in items.EnumerateArray())
            {
                parsed.Add(ReadFinding(item, findingField));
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

    private static TriageFinding ReadFinding(JsonElement item, string findingField)
    {
        return new TriageFinding(
            Text(item, findingField),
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

public sealed record TriageFinding(
    string Name,
    bool Fix,
    string Reason,
    string Title,
    string Wrong,
    string Evidence,
    string Change,
    string Acceptance,
    bool HasDecision)
{
    public bool TryValidate(string findingField, out string problem)
    {
        if (!HasDecision)
        {
            problem = "missing fix decision";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            problem = $"missing {findingField}";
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

        if (!FindingTriage.NamesRegressionTest(Acceptance))
        {
            problem = "acceptance does not name a regression test";
            return false;
        }

        problem = "";
        return true;
    }
}
