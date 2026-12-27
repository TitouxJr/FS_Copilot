namespace FsCopilot.Profiles.Tests;

using System.Text;

internal static class InstallerChecks
{
    /// Installer caches its profiles folder in a static field, so this uses one base directory throughout.
    public static void Run(Action<bool, string> check, string temp, MemorySink sink)
    {
        var baseDirectory = Path.Combine(temp, "installer");
        var definitions = Path.Combine(baseDirectory, "Definitions");
        Directory.CreateDirectory(baseDirectory);
        TempBase.Use(baseDirectory);

        (string RelativePath, string Target)[] refused =
        [
            ("../Definitions2/x.yaml", Path.Combine(baseDirectory, "Definitions2", "x.yaml")),
            ("..\\Definitions2\\y.yaml", Path.Combine(baseDirectory, "Definitions2", "y.yaml")),
            ("../outside.yaml", Path.Combine(baseDirectory, "outside.yaml")),
        ];
        (string RelativePath, string Target)[] accepted =
        [
            ("sub/dir/z.yaml", Path.Combine(definitions, "sub", "dir", "z.yaml")),
            ("/lead.yaml", Path.Combine(definitions, "lead.yaml")),
        ];

        sink.Drain();
        // The accepted profiles come after the refused ones on purpose.
        FsCopilot.Installer.DeployProfiles(refused.Concat(accepted).Select(p => Profile(p.RelativePath)).ToArray());
        var logged = sink.Drain().Select(e => e.RenderMessage() + " " + e.Exception?.Message).ToArray();

        foreach (var (relativePath, target) in refused)
        {
            var name = Path.GetFileName(target);
            check(!File.Exists(target), $"profile {relativePath} was written outside Definitions");
            check(logged.Any(m => m.Contains(name, StringComparison.Ordinal)), $"refused profile {relativePath} was not logged");
        }
        foreach (var (relativePath, target) in accepted)
            check(Written(target, relativePath), $"profile {relativePath} was not written with its exact bytes");

        foreach (var (odd, next) in new[] { (".", "after-dot.yaml"), ("sub/..", "after-dotdot.yaml") })
        {
            FsCopilot.Installer.DeployProfiles([Profile(odd), Profile(next)]);
            check(Written(Path.Combine(definitions, next), next),
                $"RelativePath \"{odd}\" aborted the deployment of the following profile");
        }
    }

    // Distinct bytes per profile, including ones a text round trip would alter.
    private static byte[] Content(string relativePath) =>
        [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(relativePath), 0x0D, 0x0A, 0x00, 0xFF];

    private static FsCopilot.ProfileFile Profile(string relativePath) => new(relativePath, Content(relativePath));

    private static bool Written(string target, string relativePath) =>
        File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(Content(relativePath));
}
