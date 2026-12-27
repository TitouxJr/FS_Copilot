using FsCopilot.Profiles.Tests;

if (args is ["--child", var mode, var argument]) return Child.Run(mode, argument);

var checks = 0;
var failures = new List<string>();
void Check(bool condition, string description)
{
    ++checks;
    if (!condition) failures.Add(description);
}

// Read before any check redirects the base directory.
var shipped = Path.Combine(AppContext.BaseDirectory, "Definitions");
var temp = Directory.CreateTempSubdirectory("fscopilot-profiles-").FullName;
var sink = MemorySink.Install();
try
{
    ScriptChecks.Shipped(Check, shipped);
    InstallerChecks.Run(Check, temp, sink);
    await IncludeChecks.Run(Check, temp);
    await ScriptChecks.Run(Check);
}
catch (Exception error)
{
    failures.Add($"test suite error: {error}");
}
finally
{
    Directory.Delete(temp, recursive: true);
}

foreach (var failure in failures) Console.Error.WriteLine("FAIL: " + failure);
if (failures.Count > 0)
{
    Console.Error.WriteLine($"{failures.Count}/{checks} profile checks failed.");
    return 1;
}
Console.WriteLine($"PASS {checks} profile loading, script and deployment checks.");
return 0;
