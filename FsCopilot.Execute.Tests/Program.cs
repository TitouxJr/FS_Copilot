// Runs the real SimClient.cs against fake SimConnect I/O: what Execute and Set(Interact) really put on the wire.
using System.Runtime.InteropServices;
using FsCopilot.Connection;
using Serilog.Core;
using Serilog.Events;

const int area = 512;          // sizeof(str_msg) in the module
const int longest = area - 1;  // one byte is the terminator

var checks = 0;
var failures = new List<string>();
void Check(bool condition, string description)
{
    ++checks;
    if (!condition) failures.Add(description);
}

var log = new MemorySink();
Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger();

using var client = new SimClient("Test");
var producer = SimConnectProducer.Last!;

// The bytes of a text in the ANSI marshalling of this platform (UTF-8 on Linux).
static byte[] Ansi(string text)
{
    var memory = Marshal.StringToHGlobalAnsi(text);
    try
    {
        var length = 0;
        while (Marshal.ReadByte(memory, length) != 0) ++length;
        var bytes = new byte[length];
        Marshal.Copy(memory, bytes, 0, length);
        return bytes;
    }
    finally { Marshal.FreeHGlobal(memory); }
}

(List<(string Area, byte[] Bytes)> Writes, int Warnings) Run(Action action)
{
    producer.TakeWrites();
    log.Events.Clear();
    action();
    return (producer.TakeWrites(), log.Events.Count(e => e.Level >= LogEventLevel.Warning));
}

void Sent(string what, string areaName, string expected, Action action)
{
    var (writes, warnings) = Run(action);
    var wanted = Ansi(expected);
    var single = writes.Count == 1 && writes[0].Area == areaName && writes[0].Bytes.Length == area;
    var actual = single ? writes[0].Bytes.TakeWhile(b => b != 0).ToArray() : [];
    Check(single && actual.SequenceEqual(wanted),
        $"{what}: expected one {areaName} write with all {wanted.Length} bytes, got {writes.Count} writes" +
        (single ? $" with {actual.Length} bytes: {Encoding.UTF8.GetString(actual)}" : ""));
    Check(warnings == 0, $"{what}: expected no warning, got {warnings}");
}

void Refused(string what, string areaName, Action action)
{
    var (writes, warnings) = Run(action);
    Check(writes.Count == 0,
        $"{what}: must not be sent, got {writes.Count} writes" +
        (writes.Count > 0 ? $" to {writes[0].Area}, the first one cut to {writes[0].Bytes.TakeWhile(b => b != 0).Count()} bytes" : ""));
    Check(warnings > 0, $"{what}: expected a warning in the log, got none ({areaName})");
}

// ---------------------------------------------------------------- Execute

void ExecuteSent(string what, string expression) =>
    Sent($"Execute {what}", "FSC_EXE", expression, () => client.Execute(expression));

void ExecuteRefused(string what, string expression) =>
    Refused($"Execute {what}", "FSC_EXE", () => client.Execute(expression));

ExecuteSent("short expression", "1 (>H:AS1000_PFD_SOFTKEYS_1)");
ExecuteSent("511 characters", new string('a', longest));
ExecuteRefused("512 characters", new string('a', area));
ExecuteRefused("2000 characters", new string('a', 2000));

// Non-ASCII text counts in bytes. With UTF-8, 'é' takes 2: 255 of them and 'a' fit, 256 do not.
var width = Ansi("é").Length;
var fits = new string('é', longest / width) + new string('a', longest % width);
var tooLong = new string('é', (area + width - 1) / width);
ExecuteSent($"non-ASCII, {fits.Length} characters in {Ansi(fits).Length} bytes", fits);
ExecuteRefused($"non-ASCII, {tooLong.Length} characters in {Ansi(tooLong).Length} bytes", tooLong);

foreach (var blank in new[] { "", "   ", " \t\r\n" })
    Check(Run(() => client.Execute(blank)).Writes.Count == 0, $"Execute blank text of length {blank.Length}: must send nothing");

// ---------------------------------------------------------------- Set(Interact)

static string Json(string value) =>
    $$"""{"type":"interact","instrument":"PFD","event":"click","id":"btn","value":"{{value}}"}""";

static Interact Message(string value) => new("PFD", "click", "btn", value);

// The value that makes the whole message `bytes` long. ASCII only, so one byte per character.
static string Padding(int bytes) => new('x', bytes - Json("").Length);

void InteractSent(string what, string value) =>
    Sent($"Set(Interact) {what}", "FSC_BUS_IN", Json(value), () => client.Set(Message(value)));

void InteractRefused(int bytes) =>
    Refused($"Set(Interact) message of {bytes} bytes", "FSC_BUS_IN", () => client.Set(Message(Padding(bytes))));

InteractSent("short message", "1");
InteractSent("message of 511 bytes", Padding(longest));
InteractRefused(area);
InteractRefused(2000);

foreach (var failure in failures) Console.WriteLine("FAIL: " + failure.ReplaceLineEndings(" "));
if (failures.Count == 0) Console.WriteLine($"PASS {checks}");
return failures.Count == 0 ? 0 : 1;

internal sealed class MemorySink : ILogEventSink
{
    public ConcurrentQueue<LogEvent> Events { get; } = new();
    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
}
