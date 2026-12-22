#:property PublishAot=false
#:property AssemblyName=fake-tool
using System.Text.Encodings.Web;
using System.Text.Json;

// Stand-in for claude and semgrep in ci/smoke.sh. GitHub has no Claude login, and the smoke test
// checks the Workbench, not the tools. The file name of the program decides what it plays.

if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) != "claude")
{
    var output = Array.IndexOf(args, "--output");
    if (output >= 0)
    {
        File.WriteAllText(args[output + 1], """{"results":[]}""");
    }

    return 0;
}

const string TriagePrompt = "Read the Semgrep JSON report at ";
var prompt = args.FirstOrDefault(arg => arg.StartsWith(TriagePrompt, StringComparison.Ordinal));
if (prompt is not null)
{
    // Repeats full paths on purpose. The Workbench must not write them into the ticket.
    var report = prompt[TriagePrompt.Length..prompt.IndexOf(" and the Roulette code", StringComparison.Ordinal)];
    var readme = Path.Combine(Environment.CurrentDirectory, "README.md");
    var text = JsonEncodedText.Encode($"Seen in {report} and {readme}:1.", JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
    Console.WriteLine($$$"""{"structured_output":{"findings":[{"check_id":"smoke","fix":true,"reason":"Smoke.","title":"Smoke","wrong":"Smoke.","evidence":"{{{text}}}","change":"None.","acceptance":"A test."}]}}""");
    return 0;
}

if (args.Contains("--json-schema"))
{
    Console.WriteLine("""{"subtype":"success","structured_output":{"blocking":false,"findings":[]}}""");
    return 0;
}

File.WriteAllText("smoke.txt", "Written by the fake Claude in ci/smoke.sh.\n");
Console.WriteLine("Wrote smoke.txt.");
return 0;
