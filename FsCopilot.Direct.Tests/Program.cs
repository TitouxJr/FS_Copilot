using FsCopilot.Direct.Tests;
using FsCopilot.Network;
using Open.Nat;

// The time HybridNetwork gives to a direct attempt.
var limit = TimeSpan.FromSeconds(4);
// Only bounds a wait, never the thing under test.
var patience = TimeSpan.FromSeconds(12);
var settle = TimeSpan.FromMilliseconds(500);
var gate = new object();
var checks = 0;
var failures = 0;

ThreadPool.SetMinThreads(32, 32); // so that the burst of case J is really parallel
var logs = new LogMemory();
Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(logs).CreateLogger();

using var stun = new MiniStun();
if (!stun.Start())
{
    Console.WriteLine($"FAIL: mini STUN: cannot bind UDP {stun.Address}:3480");
    Environment.Exit(1);
}

// Each case has its own networks and ids, so they all run together.
await Task.WhenAll(
    Case("A/B connect at start-up", ConnectAtStartup),
    Case("C periodic introduction", PeriodicIntroduction),
    Case("D NAT-PMP, UPnP fails at once", name => NatPmp(name, "CASE000D", Routers.Nothing)),
    Case("E NAT-PMP, UPnP times out", name => NatPmp(name, "CASE000E", Routers.Silence)),
    Case("F UPnP at once", UpnpAtOnce),
    Case("G UPnP late", UpnpLate),
    Case("H UPnP address cannot be bound", UnusableAddress),
    Case("I dispose during the search", DisposeDuringSearch),
    Case("J burst", Burst));

await Until(() => stun.Received == stun.Understood, settle);
Check("all cases", "unreadable packets at the STUN", 0L, stun.Received - stun.Understood);

if (failures == 0) Console.WriteLine($"PASS {checks}");
Environment.Exit(failures == 0 ? 0 : 1);

async Task ConnectAtStartup(string name)
{
    const string targetId = "TARGET0A", id = "CASE000A";
    using var target = Create(targetId, new(Routers.Nothing, Routers.Nothing));
    if (!await Until(() => stun.Introduction(targetId) != null, patience)) throw new Exception("target not introduced");

    using var cts = new CancellationTokenSource(limit);
    var start = Clock.Now;
    using var net = Create(id, new(Routers.Silence, Routers.Silence));
    var result = await net.Connect(targetId, cts.Token).WaitAsync(patience);
    var end = Clock.Now;

    // Give a packet that was really sent the time to arrive.
    await Until(() => stun.Calls(id).Length >= Math.Max(1, logs.CountDir(id)), TimeSpan.FromSeconds(1));
    await Task.Delay(settle);
    var introduction = stun.Introduction(id);
    var calls = stun.Calls(id);
    var dir = logs.CountDir(id);
    Console.WriteLine($"INFO A: first introduction {Ms(introduction?.At - start)}, CALL {Ms(calls.FirstOrDefault()?.At - start)}, " +
        $"result {result} {Ms(end - start)}");

    Check("A connect at start-up", "result", ConnectionResult.Success, result);
    Check("A connect at start-up", "caller unknown to the STUN", 0, stun.UnknownCallers(id));
    Check("B nothing lost", "at least one DIR log line", true, dir >= 1);
    Check("B nothing lost", "CALLs received for the DIR log lines", dir, calls.Length);
    Check("B nothing lost", "introduction before CALL", true,
        introduction != null && calls.Length > 0 && introduction.Order < calls[0].Order);
}

async Task PeriodicIntroduction(string name)
{
    var start = Clock.Now;
    using var net = Create("CASE000C", new(Routers.Silence, Routers.Silence));
    await CheckIntroducedInTime(name, "CASE000C", start);
}

async Task NatPmp(string name, string id, Answer upnp)
{
    var device = new NatDevice("127.0.0.1");
    var routers = new Routers(upnp, Routers.Found(device));
    using var net = Create(id, routers);
    await CheckMapping(name, id, device);
    Check(name, "log names NAT-PMP", true, logs.Contains(routers, "NAT-PMP"));
}

async Task UpnpAtOnce(string name)
{
    var device = new NatDevice("127.0.0.55");
    var routers = new Routers(Routers.Found(device), Routers.Nothing);
    using var net = Create("CASE000F", routers);
    await CheckMapping(name, "CASE000F", device);
    Check(name, "source address", "127.0.0.55", stun.Introduction("CASE000F")?.From.Address.ToString() ?? "none");
    Check(name, "log names UPnP", true, logs.Contains(routers, "UPnP"));
    Check(name, "NAT-PMP searched", false, routers.Searched.Any(m => m.HasFlag(PortMapper.Pmp)));
}

async Task UpnpLate(string name)
{
    var device = new NatDevice("127.0.0.1");
    using var net = Create("CASE000G", new(Routers.Found(device, 2.5), Routers.Nothing));
    await CheckMapping(name, "CASE000G", device);
    Check(name, "introduced before the router answers", true, stun.Introduction("CASE000G")?.At < device.FoundAt);
}

async Task UnusableAddress(string name)
{
    var start = Clock.Now;
    using var net = Create("CASE000H", new(Routers.Found(new("192.0.2.1")), Routers.Nothing));
    await CheckIntroducedInTime(name, "CASE000H", start);
}

async Task DisposeDuringSearch(string name)
{
    var routers = new Routers(Routers.Silence, Routers.Silence);
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    var net = Create("CASE000I", routers);
    var connect = net.Connect("NOBODY0I", cts.Token);
    Check(name, "search started", true, await Until(() => !routers.Searched.IsEmpty, patience));
    await Task.Delay(200);
    Check(name, "Connect pending before Dispose", false, connect.IsCompleted);

    // The cancelled search must not open the socket while Dispose closes it.
    var error = "none";
    try { net.Dispose(); }
    catch (Exception e) { error = $"{e.GetType().Name}: {e.Message}"; }
    Check(name, "Dispose error", "none", error);

    var ended = await Until(() => connect.IsCompleted, TimeSpan.FromSeconds(5));
    Check(name, "Connect after Dispose", "Failed", ended ? (await connect).ToString() : "still pending");
}

async Task Burst(string name)
{
    const string id = "CASE000J";
    var targets = Enumerable.Range(0, 16).Select(i => $"NOBODY{i:D2}").ToArray();
    using var cts = new CancellationTokenSource(patience);
    using var net = Create(id, new(Routers.Silence, Routers.Silence));
    var connects = Task.WhenAll(targets.Select(t => Task.Run(() => net.Connect(t, cts.Token))));

    await Until(() => stun.Calls(id).Length >= 16 && stun.Introductions(id).Length >= 16, patience);
    await Task.Delay(settle);
    var calls = stun.Calls(id);
    Check(name, "CALL targets", string.Join(",", targets), string.Join(",", calls.Select(c => c.Target).Order()));
    Check(name, "caller unknown to the STUN", 0, stun.UnknownCallers(id));

    // Everything from this socket, also what does not carry the right id.
    var introductions = calls.Length == 0 ? [] : stun.From(calls[0].From).Where(p => p.Target == null).ToArray();
    Check(name, "at least 16 introductions", true, introductions.Length >= 16);
    Check(name, "corrupted introductions", 0, introductions.Count(p => p.Id != id || p.InternalPort != p.From.Port));
    Check(name, "all Connect calls end", true, await Until(() => connects.IsCompleted, patience));
}

// The first introduction must arrive within the limit. Waits longer, to show how late it was.
async Task CheckIntroducedInTime(string name, string id, TimeSpan start)
{
    await Until(() => stun.Introduction(id) != null, limit * 1.5);
    var time = stun.Introduction(id)?.At - start;
    if (time <= limit) Check(name, "introduced", true, true);
    else Check(name, "first introduction", "within 4000 ms", Ms(time));
}

// One UDP mapping, with the port the STUN sees.
async Task CheckMapping(string name, string id, NatDevice device)
{
    await Until(() => !device.Mappings.IsEmpty && stun.Introduction(id) != null, patience);
    await Task.Delay(settle);
    var port = stun.Introduction(id)?.From.Port.ToString() ?? "(no introduction)";
    Check(name, "port mappings", $"Udp {port}->{port}",
        device.Mappings.IsEmpty ? "none" : string.Join(", ", device.Mappings.Select(m => $"{m.Protocol} {m.PublicPort}->{m.PrivatePort}")));
}

P2PNetwork Create(string id, Routers routers)
{
    Routers.Current.Value = routers;
    return new(stun.Address.ToString(), id, id, false); // no auto connect, like HybridNetwork
}

// Task.Run and the outer limit also cover code that blocks.
async Task Case(string name, Func<string, Task> run)
{
    try
    {
        await Task.Run(() => run(name)).WaitAsync(TimeSpan.FromSeconds(60));
    }
    catch (Exception e)
    {
        Check(name, "case", "completion", $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}");
    }
}

void Check<T>(string name, string check, T expected, T actual)
{
    lock (gate)
    {
        checks++;
        if (EqualityComparer<T>.Default.Equals(expected, actual)) return;
        failures++;
        Console.WriteLine($"FAIL: {name}: {check} expected {expected} got {actual}");
    }
}

static async Task<bool> Until(Func<bool> condition, TimeSpan time)
{
    for (var end = Clock.Now + time; !condition(); await Task.Delay(10))
        if (Clock.Now > end) return false;
    return true;
}

static string Ms(TimeSpan? time) => time is { } t ? $"{t.TotalMilliseconds:F0} ms" : "none";
