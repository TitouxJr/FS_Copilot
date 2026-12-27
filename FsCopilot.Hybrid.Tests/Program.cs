using System.Net;
using FsCopilot.Network;
using LiteNetLib;

var checks = 0;
var failures = 0;
var clock = Stopwatch.StartNew();

NetDebug.Logger = new QuietLogger();
ThreadPool.SetMinThreads(1000, 1000);
Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new LinkLog()).CreateLogger();
var ipv6 = Ipv6.Available();
var server = new FakeServer();

await Task.WhenAll(
    Case("A relay, then introduced", RelayThenIntroduced),
    Case("B late introduction", LateIntroduction),
    Case("C race around the fallback", Race),
    Case("D two addresses", TwoAddresses, needsIpv6: true),
    Case("E no new attempt, relay", (name, nodes) => NoNewAttempt(name, nodes, direct: false)),
    Case("E no new attempt, direct", (name, nodes) => NoNewAttempt(name, nodes, direct: true)),
    Case("F old partner, relay then direct", OldPartnerOpensDirect),
    Case("G old partner, two direct links", OldPartnerTwoDirect, needsIpv6: true),
    Case("H three peers", ThreePeers),
    Case("I relay lost", RelayLost),
    Case("J direct dies silently", DirectDies),
    Case("K partner leaves, relay", (name, nodes) => PartnerLeaves(name, nodes, direct: false)),
    Case("K partner leaves, direct", (name, nodes) => PartnerLeaves(name, nodes, direct: true)),
    Case("L leave while the relay link is being made", LeaveDuringConnect));

server.Dispose();
Console.WriteLine($"INFO run took {clock.Elapsed.TotalSeconds:0} s");
if (failures == 0) Console.WriteLine($"PASS {checks}");
Environment.Exit(failures == 0 ? 0 : 1);

// ---- cases ----

async Task RelayThenIntroduced(string name, List<Node> nodes)
{
    var (a, b) = (Hybrid(nodes, "A1"), Hybrid(nodes, "A2"));
    await Ready(a, b);
    await Connect(name, a, b);
    await NeedLink(a, b);
    await CheckStream(name, [a, b], async () =>
    {
        await server.Introduce(a.Id, b.Id);
        await Task.Delay(3000);
        Info(name, $"during the stream: relay link {server.RelayLinked(a.Id, b.Id)}, " +
                   $"direct to {a.Id}: {LinkLog.DirectTo(a.Id)}, direct to {b.Id}: {LinkLog.DirectTo(b.Id)}");
    });
    await CheckShows(name, a, b, "Relay");
    await CheckShows(name, b, a, "Relay");
}

async Task LateIntroduction(string name, List<Node> nodes)
{
    var (a, b) = (Hybrid(nodes, "B1"), Hybrid(nodes, "B2"));
    server.OnCall(a.Id, b.Id, Answer.Introduce, 4.5);
    await Ready(a, b);
    await Connect(name, a, b);
    await NeedLink(a, b);
    await CheckStream(name, [a, b], async () =>
    {
        await Need("late introduction", () => server.Introductions(a.Id, b.Id) > 0, 20);
        await Task.Delay(3000);
        Info(name, $"relay link {server.RelayLinked(a.Id, b.Id)}, direct to {b.Id}: {LinkLog.DirectTo(b.Id)}");
    });
}

async Task Race(string name, List<Node> nodes)
{
    const int count = 20;
    var pairs = Pairs(nodes, "C", count);
    for (var i = 0; i < count; i++)
        server.OnCall(pairs[i].A.Id, pairs[i].B.Id, Answer.Introduce, 3.8 + 0.6 * i / (count - 1));
    await Ready([.. nodes]);
    await CheckPairs(name, pairs, async pair =>
    {
        await pair.A.Net.Connect(pair.B.Id, Patience(30));
        await Need("introduction", () => server.Introductions(pair.A.Id, pair.B.Id) > 0, 20);
    });
    Info(name, $"pairs with relay and direct link: {pairs.Count(p => server.RelayLinked(p.A.Id, p.B.Id) && LinkLog.CountTo(p.B.Id) > 0)}" +
               $", relay only: {pairs.Count(p => server.RelayLinked(p.A.Id, p.B.Id) && LinkLog.CountTo(p.B.Id) == 0)}" +
               $", direct only: {pairs.Count(p => !server.RelayLinked(p.A.Id, p.B.Id) && LinkLog.CountTo(p.B.Id) > 0)}");
}

async Task TwoAddresses(string name, List<Node> nodes)
{
    var pairs = Pairs(nodes, "D", 10);
    foreach (var (a, b) in pairs)
    {
        server.OnCall(a.Id, b.Id, Answer.Introduce);
        server.UseTwoAddresses(a.Id, b.Id);
    }

    await Ready([.. nodes]);
    await CheckPairs(name, pairs, async pair =>
    {
        // In every other pair both sides connect at the same time.
        var back = pairs.IndexOf(pair) % 2 == 0 ? pair.B.Net.Connect(pair.A.Id, Patience(30)) : Task.CompletedTask;
        await Task.WhenAll(pair.A.Net.Connect(pair.B.Id, Patience(30)), back);
    });
    Info(name, $"pairs with two direct links: {pairs.Count(p => LinkLog.CountTo(p.A.Id) > 1 && LinkLog.CountTo(p.B.Id) > 1)}" +
               $", e.g. to {pairs[0].B.Id}: {LinkLog.DirectTo(pairs[0].B.Id)}");

    await Until(() => Wrong().Length == 0, 10);
    Check(name, "pairs not shown as Direct once", "0", Counted(Wrong()));

    string[] Wrong() => pairs.Where(p => p.A.Shows(p.B) != "Direct" || p.B.Shows(p.A) != "Direct")
        .Select(p => $"{p.A.Id} shows {p.A.Shows(p.B)}, {p.B.Id} shows {p.B.Shows(p.A)}").ToArray();
}

async Task NoNewAttempt(string name, List<Node> nodes, bool direct)
{
    var a = Hybrid(nodes, direct ? "ED1" : "ER1");
    var old = Old(nodes, direct ? "ED2" : "ER2");
    await Ready(a, old);
    if (direct) old.OpenDirect(a.Id, IPAddress.Loopback, server.PortOf(a.Id));
    else await Connect(name, a, old);
    await NeedLink(a, old);
    await Task.Delay(2000); // attempts made while the link came up are not counted

    var before = Attempts();
    old.SendTags(old.Id, a.Id);
    await Task.Delay(3000);
    Check(name, "attempts after a PeerTags naming the linked peer", "0 CALL, 0 ConnectIntent", Since(before));

    before = Attempts();
    Check(name, "Connect to the linked peer", ConnectionResult.Success, await a.Net.Connect(old.Id, Patience(12)));
    await Task.Delay(1000);
    Check(name, "attempts after Connect to the linked peer", "0 CALL, 0 ConnectIntent", Since(before));

    (int Calls, int Intents) Attempts() => (server.Calls(a.Id, old.Id), server.Intents(a.Id, old.Id));
    string Since((int Calls, int Intents) start) =>
        $"{Attempts().Calls - start.Calls} CALL, {Attempts().Intents - start.Intents} ConnectIntent";
}

async Task OldPartnerOpensDirect(string name, List<Node> nodes)
{
    var a = Hybrid(nodes, "F1");
    var old = Old(nodes, "F2");
    await Ready(a, old);
    await Connect(name, a, old);
    await NeedLink(a, old);
    await CheckStream(name, [a, old], async () =>
    {
        old.OpenDirect(a.Id, IPAddress.Loopback, server.PortOf(a.Id));
        await Task.Delay(3000);
        Info(name, $"partner: relay link {server.RelayLinked(a.Id, old.Id)}, " +
                   $"direct links opened {old.DirectOpened}, still up {old.DirectLinks}");
    });
}

async Task OldPartnerTwoDirect(string name, List<Node> nodes)
{
    var a = Hybrid(nodes, "G1");
    var old = Old(nodes, "G2");
    await Ready(a, old);
    old.OpenDirect(a.Id, IPAddress.Loopback, server.PortOf(a.Id));
    await NeedLink(a, old);
    await CheckStream(name, [a, old], async () =>
    {
        old.OpenDirect(a.Id, IPAddress.IPv6Loopback, server.PortOf(a.Id));
        await Task.Delay(3000);
        Info(name, $"partner: relay link {server.RelayLinked(a.Id, old.Id)}, " +
                   $"direct links opened {old.DirectOpened}, still up {old.DirectLinks}");
    });
}

async Task ThreePeers(string name, List<Node> nodes)
{
    var (a, b, c) = (Hybrid(nodes, "H1"), Hybrid(nodes, "H2"), Hybrid(nodes, "H3"));
    server.OnCall(a.Id, b.Id, Answer.Introduce);
    await Ready(a, b, c);
    await Connect(name, a, b);
    await Connect(name, a, c);
    await Connect(name, b, c);
    await NeedLink(a, b);
    await NeedLink(a, c);
    await NeedLink(b, c);
    Info(name, $"relay links before: AB {server.RelayLinked(a.Id, b.Id)}, AC {server.RelayLinked(a.Id, c.Id)}, BC {server.RelayLinked(b.Id, c.Id)}");
    await CheckStream(name, [a, b, c], async () =>
    {
        await server.Introduce(a.Id, c.Id);
        await Task.Delay(3000);
        Info(name, $"direct to {c.Id}: {LinkLog.DirectTo(c.Id)}");
    });
}

async Task RelayLost(string name, List<Node> nodes)
{
    var (a, b) = (Hybrid(nodes, "I1"), Hybrid(nodes, "I2"));
    await Ready(a, b);
    await Connect(name, a, b);
    await NeedLink(a, b);
    await Task.Delay(1000);
    server.OnCall(a.Id, b.Id, Answer.Introduce);
    await server.DropRelay(a.Id, b.Id);
    await CheckRestored(name, a, b, 20);
}

async Task DirectDies(string name, List<Node> nodes)
{
    var a = Hybrid(nodes, "J1");
    var old = Old(nodes, "J2");
    await Ready(a, old);
    old.OpenDirect(a.Id, IPAddress.Loopback, server.PortOf(a.Id));
    await NeedLink(a, old);
    await Task.Delay(1000);
    old.KillDirect();
    await CheckRestored(name, a, old, 40);
}

async Task PartnerLeaves(string name, List<Node> nodes, bool direct)
{
    var (a, b) = (Hybrid(nodes, direct ? "KD1" : "KR1"), Hybrid(nodes, direct ? "KD2" : "KR2"));
    if (direct) server.OnCall(a.Id, b.Id, Answer.Introduce);
    await Ready(a, b);
    await Connect(name, a, b);
    await NeedLink(a, b);
    await CheckShows(name, a, b, direct ? "Direct" : "Relay");
    await Task.Delay(2000); // attempts made while the link came up are not counted

    var (calls, intents) = (server.Calls(a.Id, b.Id), server.Intents(a.Id, b.Id));
    b.Net.Disconnect();
    await CheckShows(name, a, b, "none");
    await Task.Delay(6000);
    Check(name, "attempts toward the partner that left", "0 CALL, 0 ConnectIntent",
        $"{server.Calls(a.Id, b.Id) - calls} CALL, {server.Intents(a.Id, b.Id) - intents} ConnectIntent");
    await CheckShows(name, a, b, "none");
}

async Task LeaveDuringConnect(string name, List<Node> nodes)
{
    var pairs = Pairs(nodes, "L", 10);
    var (late, bad) = (0, new ConcurrentQueue<string>());
    await Ready([.. nodes]);
    await CheckPairs(name, pairs, async pair =>
    {
        var (a, b) = pair;
        var first = a.Net.Connect(b.Id, Patience(30));
        // Counted from the CALL, as the start of the attempt takes longer when all cases begin at once.
        while (server.Calls(a.Id, b.Id) == 0 && !first.IsCompleted) await Task.Delay(1);
        await Task.Delay(60 * pairs.IndexOf(pair) / (pairs.Count - 1));
        var pending = !first.IsCompleted;
        a.Net.Disconnect();
        await Task.Delay(2000);
        // The LinkReady came after leaving, for a link the server has removed since.
        if (pending && await first == ConnectionResult.Success && !server.RelayLinked(a.Id, b.Id)) Interlocked.Increment(ref late);
        var again = await a.Net.Connect(b.Id, Patience(30));
        if (again != ConnectionResult.Success) bad.Enqueue($"{a.Id}-{b.Id} {again}");
    });
    Info(name, $"pairs where LinkReady came after leaving: {late}");
    Check(name, "pairs not connected again", "0", Counted([.. bad]));
}

// ---- steps ----

async Task Case(string name, Func<string, List<Node>, Task> run, bool needsIpv6 = false)
{
    if (needsIpv6 && !ipv6)
    {
        Info(name, "skipped, no IPv6 loopback");
        return;
    }

    var nodes = new List<Node>();
    try
    {
        await Task.Run(() => run(name, nodes));
    }
    catch (Exception e)
    {
        Fail(name, "case", "completion", $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}");
    }

    foreach (var node in nodes) node.Dispose();
}

HybridNode Hybrid(List<Node> nodes, string id) => Add(nodes, new HybridNode(server.Host, id.PadRight(8, '0')));

OldPartner Old(List<Node> nodes, string id) => Add(nodes, new OldPartner(server.Host, id.PadRight(8, '0')));

static T Add<T>(List<Node> nodes, T node) where T : Node
{
    nodes.Add(node);
    return node;
}

List<(HybridNode A, HybridNode B)> Pairs(List<Node> nodes, string prefix, int count) =>
    Enumerable.Range(1, count).Select(i => (Hybrid(nodes, $"{prefix}{i:00}a"), Hybrid(nodes, $"{prefix}{i:00}b"))).ToList();

// An old partner opens its direct links itself, so only its relay part has to be known.
Task Ready(params Node[] nodes) =>
    Need("all clients known to the server", () => nodes.All(n => n is OldPartner ? server.OnRelay(n.Id) : server.Knows(n.Id)), 30);

async Task Connect(string name, HybridNode from, Node to) =>
    Check(name, $"Connect {from.Id} to {to.Id}", ConnectionResult.Success, await from.Net.Connect(to.Id, Patience(30)));

static CancellationToken Patience(double seconds) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

static async Task<bool> Until(Func<bool> condition, double seconds)
{
    var clock = Stopwatch.StartNew();
    while (!condition())
    {
        if (clock.Elapsed.TotalSeconds > seconds) return false;
        await Task.Delay(50);
    }

    return true;
}

static async Task Need(string what, Func<bool> condition, double seconds)
{
    if (!await Until(condition, seconds)) throw new TimeoutException($"{what}: not seen within {seconds} s");
}

// True once a new probe went through in both directions.
static Task<bool> Linked(Node a, Node b, double seconds)
{
    var since = Node.LastProbe;
    return Until(() =>
    {
        if (a.Heard(b, since) && b.Heard(a, since)) return true;
        a.SendProbe();
        b.SendProbe();
        return false;
    }, seconds);
}

static async Task NeedLink(Node a, Node b)
{
    if (!await Linked(a, b, 20)) throw new TimeoutException($"no working link between {a.Id} and {b.Id}");
}

async Task CheckRestored(string name, HybridNode a, Node b, double seconds)
{
    var restored = await Linked(a, b, seconds);
    Check(name, $"linked again within {seconds} s", true, restored);
    if (!restored)
    {
        // Shows that the fakes were ready and only the attempt was missing.
        var result = await a.Net.Connect(b.Id, Patience(10));
        Info(name, $"a manual Connect afterwards: {result}, link works {await Linked(a, b, 10)}");
        return;
    }

    await Task.Delay(3000);
    await CheckStream(name, [a, b], () => Task.Delay(1000));
}

async Task CheckShows(string name, HybridNode node, Node other, string expected)
{
    await Until(() => node.Shows(other) == expected, 10);
    Check(name, $"Peers of {node.Id} for {other.Id}", expected, node.Shows(other));
}

// Connects all pairs, lets them settle, then streams on each. Bad pairs are reported in one line.
async Task CheckPairs(string name, List<(HybridNode A, HybridNode B)> pairs, Func<(HybridNode A, HybridNode B), Task> connect)
{
    var reports = await Task.WhenAll(pairs.Select(async pair =>
    {
        await connect(pair);
        if (!await Linked(pair.A, pair.B, 20)) return $"{pair.A.Id}-{pair.B.Id} no link";
        await Task.Delay(3000);
        var results = await Stream([pair.A, pair.B], () => Task.Delay(1000));
        var (missing, repeated, unordered) = (results.Sum(r => r.Missing), results.Sum(r => r.Repeated), results.Sum(r => r.Unordered));
        return missing + repeated + unordered == 0 ? ""
            : $"{pair.A.Id}-{pair.B.Id} missing {missing} repeated {repeated} out of order {unordered}";
    }));
    Check(name, "bad pairs", "0", Counted(reports.Where(r => r != "").ToArray()));
}

static string Counted(string[] items) => items.Length == 0 ? "0" : $"{items.Length} ({string.Join("; ", items)})";

async Task CheckStream(string name, Node[] nodes, Func<Task> during)
{
    foreach (var r in await Stream(nodes, during))
    {
        Check(name, $"numbers of {r.From} missing at {r.To}", 0, r.Missing);
        Check(name, $"numbers of {r.From} handled more than once at {r.To}", 0, r.Repeated);
        Check(name, $"numbers of {r.From} out of order at {r.To}", 0, r.Unordered);
    }
}

// All nodes send numbered packets, from before `during` starts until after it ends.
// Returns the number of problems of each kind for each sender and receiver.
static async Task<List<(string From, string To, int Missing, int Repeated, int Unordered)>> Stream(Node[] nodes, Func<Task> during)
{
    using var stop = new CancellationTokenSource();
    var first = nodes.ToDictionary(n => n, n => n.LastSent + 1);
    var senders = nodes.Select(n => Task.Run(async () =>
    {
        while (!stop.IsCancellationRequested)
        {
            n.SendNext();
            await Task.Delay(10);
        }
    })).ToArray();
    try
    {
        await Task.Delay(300);
        await during();
        await Task.Delay(300);
    }
    finally
    {
        await stop.CancelAsync();
        await Task.WhenAll(senders);
    }

    // Quiet: nothing new for 1.5 s, or for 5 s while a number is still missing.
    var (count, still) = (-1, Stopwatch.StartNew());
    await Until(() =>
    {
        var now = nodes.Sum(n => n.ReceivedCount);
        if (now != count) (count, still) = (now, Stopwatch.StartNew());
        return still.Elapsed.TotalSeconds > 5 || still.Elapsed.TotalSeconds > 1.5 && Compare().All(r => r.Missing == 0);
    }, 30);

    return Compare().ToList();

    IEnumerable<(string From, string To, int Missing, int Repeated, int Unordered)> Compare() =>
        from to in nodes
        from sender in nodes
        where to != sender
        let got = to.ReceivedFrom(sender).Where(n => n >= first[sender]).ToArray()
        let once = got.Distinct().ToArray() // in order of first arrival
        select (sender.Id, to.Id,
            sender.LastSent - first[sender] + 1 - once.Length,
            got.GroupBy(n => n).Count(g => g.Count() > 1),
            once.Zip(once.Skip(1)).Count(p => p.Second < p.First));
}

void Info(string name, string text) => Console.WriteLine($"INFO {name}: {text}");

void Check<T>(string name, string what, T expected, T got)
{
    Interlocked.Increment(ref checks);
    if (!EqualityComparer<T>.Default.Equals(expected, got)) Fail(name, what, expected, got);
}

void Fail<T>(string name, string what, T expected, T got)
{
    Interlocked.Increment(ref failures);
    Console.WriteLine($"FAIL: {name}: {what} expected {expected} got {got}");
}
