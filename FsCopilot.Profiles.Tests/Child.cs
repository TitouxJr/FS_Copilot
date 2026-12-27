// Anything that may overflow the stack or never return runs in a child process: this same assembly,
// relaunched with arguments. The child reports what it observed as one JSON line on stdout.
namespace FsCopilot.Profiles.Tests;

using System.Diagnostics;
using System.Text.Json;
using FsCopilot.Simulation;

/// One observed call: what it returned, how many events it logged and how long it took.
internal sealed record Step(string Output, int Logged, double Seconds);

internal static class Child
{
    private const string Marker = "RESULT ";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);

    public const string NormalScript = "value ? '1 (>K:ON)' : '0 (>K:OFF)'";
    public const string NormalOutput = "1 (>K:ON)";

    /// Child side. "load dir" loads profile "root" from dir twice; "script js" runs js, then a normal script.
    public static int Run(string mode, string argument)
    {
        var sink = MemorySink.Install();
        Step[] steps;
        if (mode == "load")
        {
            TempBase.Use(argument);
            steps = [Load(sink), Load(sink)];
        }
        else
        {
            // Only errors count for scripts.
            steps = [Script(sink, argument), Script(sink, NormalScript)];
        }
        Console.WriteLine(Marker + JsonSerializer.Serialize(steps));
        return 0;
    }

    private static Step Load(MemorySink sink)
    {
        var watch = Stopwatch.StartNew();
        var gets = Definitions.Load("root").Select(d => d.Get).Order(StringComparer.Ordinal);
        var output = string.Join(",", gets);
        return new(output, sink.Drain().Length, watch.Elapsed.TotalSeconds);
    }

    private static Step Script(MemorySink sink, string script)
    {
        var watch = Stopwatch.StartNew();
        var output = new Definition(false, "A:TEST, Number", script, null).Set(1d, 0d);
        var errors = sink.Drain().Count(e => e.Level >= Serilog.Events.LogEventLevel.Error);
        return new(output, errors, watch.Elapsed.TotalSeconds);
    }

    /// Parent side. Returns the child's steps, or why there are none (crash or timeout).
    public static async Task<(Step[]? Steps, string Problem)> Spawn(string mode, string argument)
    {
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host) == "dotnet")
            start.ArgumentList.Add(typeof(Child).Assembly.Location);
        foreach (var a in new[] { "--child", mode, argument }) start.ArgumentList.Add(a);

        using var process = Process.Start(start)!;
        // Drain both pipes so a chatty crash dump cannot block the child.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cancel = new CancellationTokenSource(Timeout);
        try
        {
            await process.WaitForExitAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return (null, $"still running after {Timeout.TotalSeconds}s, killed");
        }

        var line = (await stdout).Split('\n').FirstOrDefault(l => l.StartsWith(Marker, StringComparison.Ordinal));
        var error = (await stderr).Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        return process.ExitCode == 0 && line != null
            ? (JsonSerializer.Deserialize<Step[]>(line[Marker.Length..]), string.Empty)
            : (null, $"process died with exit code {process.ExitCode}: {error}");
    }
}
