#:property PublishAot=false
#:property AssemblyName=fake-tool
// Stand-in for claude and semgrep in ci/smoke.sh. GitHub has no Claude login, and the smoke test
// checks the Workbench, not the tools. The file name of the program decides what it plays.

if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) != "claude")
{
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
