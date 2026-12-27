using System.Net;
using System.Net.Sockets;
using FsCopilot.Network;
using LiteNetLib;
using LiteNetLib.Utils;
using Serilog.Core;
using Serilog.Events;

// Stand-in for the NuGet package: finds no router, so nothing is broadcast.
namespace Open.Nat
{
    [Flags]
    public enum PortMapper { Pmp = 1, Upnp = 2 }

    public enum Protocol { Tcp, Udp }

    public record Mapping(Protocol Protocol, int PrivatePort, int PublicPort, string Description);

    public class NatDevice
    {
        public IPAddress LocalAddress => IPAddress.Loopback;
        public IPEndPoint HostEndPoint => new(IPAddress.Loopback, 0);
        public Task CreatePortMapAsync(Mapping mapping) => Task.CompletedTask;
    }

    public class NatDiscoverer
    {
        public Task<NatDevice> DiscoverDeviceAsync(PortMapper mapper, CancellationTokenSource cts) =>
            Task.FromException<NatDevice>(new InvalidOperationException("No NAT device in the tests"));
    }
}

// The test packet. N > 0: numbered packet. N < 0: probe, only used to see whether a link works.
public record Num(string From, int N)
{
    public sealed class Codec : IPacketCodec<Num>
    {
        public void Encode(Num packet, BinaryWriter bw)
        {
            bw.Write(packet.From);
            bw.Write(packet.N);
        }

        public Num Decode(BinaryReader br) => new(br.ReadString(), br.ReadInt32());
    }
}

public enum Answer { Refuse, Introduce, Ignore }

// Imitates Stun.cs and Relay.cs of FsCopilot.Discovery on a private loopback address.
public sealed class FakeServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly NetManager _stun;
    private readonly NetManager _relay;
    private readonly NetManager _introducerV6; // only sends introductions to [::1]
    private readonly Task _loop;

    private readonly ConcurrentQueue<Action> _posted = new();
    private readonly List<(DateTime Due, Action Run)> _delayed = []; // loop only
    private readonly ConcurrentDictionary<string, int> _ports = new();
    private readonly ConcurrentDictionary<string, (Answer Answer, TimeSpan Delay)> _answers = new();
    private readonly ConcurrentDictionary<string, bool> _twoAddresses = new();
    private readonly ConcurrentDictionary<(string, string), int> _calls = new();
    private readonly ConcurrentDictionary<(string, string), int> _intents = new();
    private readonly ConcurrentDictionary<string, int> _introductions = new();
    private readonly Dictionary<NetPeer, Session> _byPeer = new(); // loop only
    private readonly ConcurrentDictionary<string, Session> _byId = new(); // written by the loop

    public string Host { get; private set; } = "";

    public FakeServer()
    {
        var stunEvents = new EventBasedNetListener();
        var natEvents = new EventBasedNatPunchListener();
        _stun = new(stunEvents) { NatPunchEnabled = true, UnconnectedMessagesEnabled = true, IPv6Enabled = false };
        _stun.NatPunchModule.Init(natEvents);
        stunEvents.ConnectionRequestEvent += request => request.Reject();
        stunEvents.NetworkReceiveUnconnectedEvent += OnStunMessage;
        natEvents.NatIntroductionRequest += (_, remote, id) => { if (id.Length == 8) _ports[id] = remote.Port; };

        var relayEvents = new EventBasedNetListener();
        _relay = new(relayEvents) { DisconnectTimeout = 15_000, ChannelsCount = 2, IPv6Enabled = false };
        relayEvents.ConnectionRequestEvent += OnRelayRequest;
        relayEvents.PeerDisconnectedEvent += OnRelayDisconnected;
        relayEvents.NetworkReceiveEvent += OnRelayMessage;

        _introducerV6 = new(new EventBasedNetListener());
        _introducerV6.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);

        for (var i = 0; Host == ""; i++)
        {
            var ip = new IPAddress([127, (byte)Random.Shared.Next(1, 255), (byte)Random.Shared.Next(256), (byte)Random.Shared.Next(1, 255)]);
            if (_stun.Start(ip, IPAddress.IPv6Loopback, 3480) && _relay.Start(ip, IPAddress.IPv6Loopback, 3600)) Host = ip.ToString();
            else if (i == 20) throw new InvalidOperationException("No free loopback address for the fake server");
            else _stun.Stop();
        }

        _loop = Task.Run(Loop);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _loop.Wait();
        _stun.Stop();
        _relay.Stop();
        _introducerV6.Stop();
    }

    // ---- controls ----

    public void OnCall(string a, string b, Answer answer, double delaySeconds = 0) =>
        _answers[Pair(a, b)] = (answer, TimeSpan.FromSeconds(delaySeconds));

    // Introductions of this pair give 127.0.0.1 as internal and [::1] as external address.
    public void UseTwoAddresses(string a, string b) => _twoAddresses[Pair(a, b)] = true;

    public Task Introduce(string a, string b) => Post(() => SendIntroduction(a, b));

    public Task DropRelay(params string[] ids) => Post(() =>
    {
        foreach (var id in ids) _relay.DisconnectPeer(_byId[id].Peer);
    });

    public bool OnRelay(string id) => _byId.TryGetValue(id, out var client) && client.Connected;
    public bool Knows(string id) => _ports.ContainsKey(id) && OnRelay(id); // STUN and relay
    public int PortOf(string id) => _ports[id];
    public int Calls(string self, string target) => _calls.GetValueOrDefault((self, target));
    public int Intents(string self, string target) => _intents.GetValueOrDefault((self, target));
    public int Introductions(string a, string b) => _introductions.GetValueOrDefault(Pair(a, b));

    public bool RelayLinked(string a, string b) =>
        _byId.TryGetValue(a, out var self) && _byId.TryGetValue(b, out var other) && self.Links.ContainsKey(other);

    private static string Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? $"{a}|{b}" : $"{b}|{a}";

    // ---- polling loop ----

    private Task Post(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _posted.Enqueue(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _stun.PollEvents();
                _stun.NatPunchModule.PollEvents();
                _relay.PollEvents();
                while (_posted.TryDequeue(out var action)) action();
                foreach (var item in _delayed.Where(d => d.Due <= DateTime.UtcNow).ToArray())
                {
                    _delayed.Remove(item);
                    item.Run();
                }
            }
            catch (Exception e) { Console.WriteLine($"INFO fake server error: {e.Message}"); }
            await Task.Delay(10);
        }
    }

    // ---- Stun.cs ----

    private void OnStunMessage(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type)
    {
        if (type != UnconnectedMessageType.BasicMessage) return;
        var parts = reader.GetString().Split('|');
        if (parts.Length != 3 || parts[0] != "CALL") return;
        var (self, target) = (parts[1].Trim(), parts[2].Trim());
        Count(_calls, (self, target));

        var (answer, delay) = _answers.GetValueOrDefault(Pair(self, target));
        var valid = self != target && _ports.ContainsKey(self) && _ports.ContainsKey(target);
        if (!valid || answer == Answer.Refuse)
            _stun.SendUnconnectedMessage(NetDataWriter.FromString($"REJECT|{self}|{target}|NOT_FOUND"), remote);
        else if (answer == Answer.Introduce)
            _delayed.Add((DateTime.UtcNow + delay, () => SendIntroduction(self, target)));
    }

    private void SendIntroduction(string a, string b)
    {
        var two = _twoAddresses.ContainsKey(Pair(a, b));
        var external = two ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        (two ? _introducerV6 : _stun).NatPunchModule.NatIntroduce(
            new(IPAddress.Loopback, _ports[a]), new(external, _ports[a]),
            new(IPAddress.Loopback, _ports[b]), new(external, _ports[b]),
            $"PEERS|{a}|{b}");
        Count(_introductions, Pair(a, b));
    }

    private static void Count<TKey>(ConcurrentDictionary<TKey, int> counters, TKey key) where TKey : notnull =>
        counters.AddOrUpdate(key, 1, (_, n) => n + 1);

    // ---- Relay.cs ----

    private sealed record Session(string Id, string Schema, NetPeer Peer)
    {
        // Used as a set. Concurrent because the tests read it.
        public readonly ConcurrentDictionary<Session, bool> Links = new(ReferenceEqualityComparer.Instance);
        public bool Connected => Peer.ConnectionState == ConnectionState.Connected;
    }

    private void OnRelayRequest(ConnectionRequest request)
    {
        var fields = request.Data.GetString().Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var id = fields["pid"];
        if (_byId.TryGetValue(id, out var existing) && existing.Connected)
        {
            request.Reject(NetDataWriter.FromString("PEER_ID_TAKEN"));
            return;
        }

        if (request.Accept() is not { } peer) return;
        _byId[id] = _byPeer[peer] = new(id, fields["schema"], peer);
    }

    private void OnRelayDisconnected(NetPeer peer, DisconnectInfo info)
    {
        if (!_byPeer.Remove(peer, out var self)) return;
        if (_byId.TryGetValue(self.Id, out var current) && ReferenceEquals(current, self)) _byId.TryRemove(self.Id, out _);
        foreach (var other in self.Links.Keys)
        {
            other.Links.TryRemove(self, out _);
            if (other.Connected) Control(other, 11, self.Id, "PEER_DISCONNECTED", $"Peer '{self.Id}' disconnected");
        }

        self.Links.Clear();
    }

    private void OnRelayMessage(NetPeer from, NetPacketReader reader, byte channel, DeliveryMethod method)
    {
        if (!_byPeer.TryGetValue(from, out var self) || reader.AvailableBytes < 1) return;
        if (channel != 0)
        {
            var data = reader.GetRemainingBytes();
            foreach (var other in self.Links.Keys)
                if (other.Connected) other.Peer.Send(data, channel, method);
            return;
        }

        switch (reader.GetByte())
        {
            case 1: OnConnectIntent(self, reader.GetString()); break;
            case 2: OnDisconnectIntent(self); break;
            default: Control(self, 255, "Unknown", "PROTOCOL_ERROR", "Unknown control message"); break;
        }
    }

    private void OnConnectIntent(Session self, string targetId)
    {
        Count(_intents, (self.Id, targetId));
        if (!_byId.TryGetValue(targetId, out var target) || !target.Connected)
            Control(self, 255, targetId, "TARGET_NOT_FOUND", $"Target '{targetId}' not connected");
        else if (self.Schema != target.Schema)
            Control(self, 255, targetId, "SCHEMA_MISMATCH", "Schema mismatch");
        else if (!self.Links.ContainsKey(target)) // the real server gives no answer when the link exists
        {
            self.Links[target] = target.Links[self] = true;
            Control(self, 10, targetId);
            Control(target, 10, self.Id);
        }
    }

    private static void OnDisconnectIntent(Session self)
    {
        foreach (var other in self.Links.Keys)
        {
            other.Links.TryRemove(self, out _);
            if (other.Connected) Control(other, 11, self.Id, "PEER_LEFT", $"Peer '{self.Id}' left all relay links");
        }

        self.Links.Clear();
        Control(self, 11, "*", "LEFT_ALL", "Left all relay links");
    }

    // 10 = LinkReady, 11 = LinkClosed, 255 = Error
    private static void Control(Session to, byte type, params string[] texts)
    {
        var w = new NetDataWriter();
        w.Put(type);
        foreach (var text in texts) w.Put(text);
        to.Peer.Send(w, 0, DeliveryMethod.ReliableOrdered);
    }
}

// One client under test or its scripted partner, with a log of every packet handed over.
public abstract class Node(string id) : IDisposable
{
    private static int _lastProbe;
    private readonly ConcurrentQueue<Num> _received = new();
    private readonly ConcurrentDictionary<string, int> _heard = new();

    public string Id => id;
    public int LastSent { get; private set; }
    public int ReceivedCount => _received.Count;
    public static int LastProbe => Volatile.Read(ref _lastProbe);

    protected abstract void Send(Num packet);
    public abstract void Dispose();

    public void SendNext() => Send(new(id, ++LastSent));
    public void SendProbe() => Send(new(id, -Interlocked.Increment(ref _lastProbe)));

    // True when a probe sent by that node after `since` has arrived here.
    public bool Heard(Node from, int since) => _heard.GetValueOrDefault(from.Id) > since;
    public int[] ReceivedFrom(Node sender) => _received.Where(p => p.From == sender.Id).Select(p => p.N).ToArray();

    protected void Handle(Num packet)
    {
        if (packet.N > 0) _received.Enqueue(packet);
        else _heard.AddOrUpdate(packet.From, -packet.N, (_, n) => Math.Max(n, -packet.N));
    }
}

public sealed class HybridNode : Node
{
    private volatile ICollection<Peer> _peers = [];
    public HybridNetwork Net { get; }

    public HybridNode(string host, string id) : base(id)
    {
        Net = new(host, id, "name of " + id);
        Net.RegisterPacket<Num, Num.Codec>();
        Net.Stream<Num>().Subscribe(Handle);
        Net.Peers.Subscribe(peers => _peers = peers);
    }

    // How the Peers list shows that partner, e.g. "Relay", "none" or "Direct,Direct".
    public string Shows(Node other)
    {
        var found = _peers.Where(p => p.PeerId == other.Id).Select(p => p.Transport.ToString()).ToArray();
        return found.Length == 0 ? "none" : string.Join(",", found);
    }

    protected override void Send(Num packet) => Net.SendAll(packet);
    public override void Dispose() => Net.Dispose();
}

// Behaves like a client of the version before the fix: sends every packet on every link it has
// and hands over every packet received from any link.
public sealed class OldPartner : Node
{
    private readonly CancellationTokenSource _cts = new();
    private readonly RelayNetwork _relay;
    private readonly NetManager _net;
    private readonly Codecs _codecs = new Codecs().Add<PeerTags, PeerTags.Codec>().Add<Num, Num.Codec>();
    private int _directOpened;

    public int DirectOpened => Volatile.Read(ref _directOpened);
    public int DirectLinks => _net.ConnectedPeersCount;

    public OldPartner(string host, string id) : base(id)
    {
        _relay = new(host, id, "name of " + id, false);
        _relay.RegisterPacket<Num, Num.Codec>();
        _relay.Stream<Num>().Subscribe(Handle);

        var events = new EventBasedNetListener();
        _net = new(events) { DisconnectTimeout = 15_000 };
        events.ConnectionRequestEvent += request =>
        {
            var other = request.Data.GetString().Split('|').First(p => p != id);
            if (request.Accept() is { } peer) peer.Tag = other;
        };
        events.PeerConnectedEvent += peer =>
        {
            Interlocked.Increment(ref _directOpened);
            peer.Send(_codecs.Encode(Tags([id, (string)peer.Tag])), DeliveryMethod.ReliableUnordered);
        };
        events.NetworkReceiveEvent += (_, reader, _, _) => { if (_codecs.Decode(reader) is Num packet) Handle(packet); };
        _net.Start();
        Task.Run(Loop);
    }

    public void OpenDirect(string target, IPAddress address, int port) =>
        _net.Connect(new IPEndPoint(address, port), $"{Id}|{target}|{_codecs.Schema}").Tag = target;

    public void SendTags(params string[] ids) => SendOnEveryLink(Tags(ids));

    // The other side is not told.
    public void KillDirect() => _net.Stop(false);

    protected override void Send(Num packet) => SendOnEveryLink(packet);

    public override void Dispose()
    {
        _cts.Cancel();
        _net.Stop();
        _relay.Dispose();
    }

    private void SendOnEveryLink<TPacket>(TPacket packet) where TPacket : notnull
    {
        _net.SendToAll(_codecs.Encode(packet), DeliveryMethod.ReliableOrdered);
        _relay.SendAll(packet);
    }

    private static PeerTags Tags(string[] ids) => new(ids.Select(i => new PeerTags.Tag(i, "name of " + i)).ToArray());

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            _net.PollEvents();
            await Task.Delay(10);
        }
    }
}

// Follows the debug log of P2PNetwork to show which direct links are up. Used for INFO lines only, never for a check.
public sealed class LinkLog : ILogEventSink
{
    private static readonly ConcurrentDictionary<(string Peer, string Address), bool> Up = new();

    public static string DirectTo(string id)
    {
        var addresses = Up.Keys.Where(k => k.Peer == id).Select(k => k.Address).Order().ToArray();
        return addresses.Length == 0 ? "none" : string.Join(" + ", addresses);
    }

    public static int CountTo(string id) => Up.Keys.Count(k => k.Peer == id);

    public void Emit(LogEvent e)
    {
        var connected = e.MessageTemplate.Text.StartsWith("[Peer2Peer] CON {Peer}");
        if (!connected && !e.MessageTemplate.Text.StartsWith("[Peer2Peer] DIS {PeerId}")) return;
        var key = (Text(connected ? "Peer" : "PeerId"), Text("Address"));
        if (connected) Up[key] = true;
        else Up.TryRemove(key, out _);

        string Text(string name) => e.Properties.TryGetValue(name, out var value) ? value.ToString("l", null) : "?";
    }
}

// LiteNetLib writes to the console by default, e.g. for each empty hole punching packet.
public sealed class QuietLogger : INetLogger
{
    public void WriteNet(NetLogLevel level, string str, params object[] args) { }
}

public static class Ipv6
{
    public static bool Available()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException) { return false; }
    }
}
