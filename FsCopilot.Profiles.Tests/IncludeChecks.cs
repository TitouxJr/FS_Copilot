namespace FsCopilot.Profiles.Tests;

internal static class IncludeChecks
{
    /// Each file holds one master entry "L:{NAME}" and the listed includes; "root" is the loaded profile.
    private sealed record Scenario(string Name, (string File, string[] Includes)[] Files, string Expected, int Logged);

    private static readonly Scenario[] Scenarios =
    [
        new("mutual include, sibling listed after the circular one",
            [("root", ["b.yaml"]), ("b", ["root.yaml", "sib.yaml"]), ("sib", [])],
            "L:B,L:ROOT,L:SIB", 1),
        new("file including itself",
            [("root", ["root.yaml", "sib.yaml"]), ("sib", [])],
            "L:ROOT,L:SIB", 1),
        // a <-> b is reached through both left and right: entries repeat like a diamond, one log per load.
        new("cycle reachable through two branches",
            [("root", ["left.yaml", "right.yaml"]), ("left", ["a.yaml"]), ("right", ["a.yaml"]),
             ("a", ["b.yaml"]), ("b", ["a.yaml"])],
            "L:A,L:A,L:B,L:B,L:LEFT,L:RIGHT,L:ROOT", 1),
        new("self include spelled ./root.yaml",
            [("root", ["./root.yaml", "sib.yaml"]), ("sib", [])],
            "L:ROOT,L:SIB", 1),
        new("mutual include spelled sub/../root.yaml",
            [("root", ["b.yaml"]), ("b", ["sub/../root.yaml", "sib.yaml"]), ("sib", [])],
            "L:B,L:ROOT,L:SIB", 1),
        new("diamond is not a cycle",
            [("root", ["b.yaml", "c.yaml"]), ("b", ["d.yaml"]), ("c", ["d.yaml"]), ("d", [])],
            "L:B,L:C,L:D,L:D,L:ROOT", 0),
    ];

    public static async Task Run(Action<bool, string> check, string temp)
    {
        var runs = Scenarios.Select((s, i) => (Scenario: s, Task: Child.Spawn("load", Write(s, Path.Combine(temp, $"include{i}")))))
            .ToArray();

        foreach (var (scenario, task) in runs)
        {
            var (steps, problem) = await task;
            check(steps != null, $"{scenario.Name}: loading did not complete ({problem})");
            if (steps == null) continue;

            for (var load = 0; load < steps.Length; load++)
            {
                var step = steps[load];
                check(step.Output == scenario.Expected,
                    $"{scenario.Name}, load {load + 1}: expected entries [{scenario.Expected}], got [{step.Output}]");
                check(step.Logged == scenario.Logged,
                    $"{scenario.Name}, load {load + 1}: expected {scenario.Logged} log event(s), got {step.Logged}");
            }
        }
    }

    private static string Write(Scenario scenario, string baseDirectory)
    {
        var definitions = Path.Combine(baseDirectory, "Definitions");
        Directory.CreateDirectory(Path.Combine(definitions, "sub"));
        foreach (var (file, includes) in scenario.Files)
        {
            var include = includes.Length == 0 ? "" : "include:\n" + string.Concat(includes.Select(i => $"  - {i}\n"));
            File.WriteAllText(Path.Combine(definitions, $"{file}.yaml"),
                $"{include}master:\n  - get: L:{file.ToUpperInvariant()}\n");
        }
        return baseDirectory;
    }
}
