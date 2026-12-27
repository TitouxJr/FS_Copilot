namespace FsCopilot.Profiles.Tests;

using FsCopilot.Simulation;
using YamlDotNet.Serialization;

internal static class ScriptChecks
{
    private const double QuickSeconds = 10;

    // A rule only reaches the script engine if it contains one of these.
    private static readonly char[] ScriptMarkers = ['\'', '`', '?', '{', '}'];

    private static readonly (string Name, string Script)[] Hostile =
    [
        ("while(true)", "while (true) { }"),
        ("for(;;){}", "for(;;){}"),
        // The trailing '' only routes the rule to the script engine.
        ("for(;;);", "for(;;); ''"),
        ("unbounded recursion", "function f(){ return f(); } f()"),
        // Finite on purpose: about 16M characters, so it cannot exhaust the machine on unfixed code.
        ("memory-hungry script", "var s = 'x'; for (var i = 0; i < 24; i++) { s += s; } s.indexOf('y') < 0 ? '1 (>K:BIG)' : ''"),
        ("huge array", "Array.from({length: 1000000}).length + ''"),
    ];

    public static async Task Run(Action<bool, string> check)
    {
        var runs = Hostile.Select(h => (h.Name, Task: Child.Spawn("script", h.Script))).ToArray();

        foreach (var (name, task) in runs)
        {
            var (steps, problem) = await task;
            check(steps != null, $"{name}: Definition.Set did not complete ({problem})");
            if (steps == null) continue;

            var (stopped, next) = (steps[0], steps[1]);
            check(stopped.Output == "", $"{name}: expected \"\", got \"{stopped.Output}\"");
            check(stopped.Logged == 1, $"{name}: expected 1 logged error, got {stopped.Logged}");
            check(stopped.Seconds < QuickSeconds, $"{name}: took {stopped.Seconds:F1}s");
            check(next is { Output: Child.NormalOutput, Logged: 0 },
                $"{name}: a normal script run afterwards returned \"{next.Output}\" with {next.Logged} error(s)");
        }

        var loop = Evaluate("var n = 0; for (var i = 0; i < 100; i++) { n += 1; } `${n} (>K:LOOP)`", 1, 0);
        check(loop == "100 (>K:LOOP)", $"short loop: expected \"100 (>K:LOOP)\", got \"{loop}\"");
    }

    /// Every shipped `set` rule that needs the script engine must still produce a command.
    public static void Shipped(Action<bool, string> check, string directory)
    {
        var yaml = new DeserializerBuilder().Build();
        var rules = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.yaml", SearchOption.AllDirectories))
        {
            var root = yaml.Deserialize<Dictionary<string, List<object>>?>(File.ReadAllText(file));
            if (root == null) continue;

            var links = root.Where(section => section.Key is "master" or "shared")
                .SelectMany(section => section.Value ?? [])
                .OfType<Dictionary<object, object>>();
            foreach (var link in links)
            {
                if (!link.TryGetValue("set", out var set) || set is not string script ||
                    script.IndexOfAny(ScriptMarkers) < 0) continue;
                ++rules;
                foreach (var (value, current) in new[] { (0d, 0d), (1d, 0d), (29.5, 1d) })
                    check(Evaluate(script, value, current) != "",
                        $"{Path.GetFileName(file)}: \"{script}\" returned nothing for value {value}, current {current}");
            }
        }
        check(rules > 0, "no shipped script rules were found");
    }

    private static string Evaluate(string script, double value, double current) =>
        new Definition(false, "A:TEST, Number", script, null).Set(value, current);
}
