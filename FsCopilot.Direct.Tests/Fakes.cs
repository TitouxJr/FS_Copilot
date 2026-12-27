// Stand-in for the Open.Nat package: only what P2PNetwork.cs uses. Nothing here opens a socket.
namespace Open.Nat
{
    using System.Net;
    using FsCopilot.Direct.Tests;

    [Flags]
    public enum PortMapper { Pmp = 1, Upnp = 2 }

    public enum Protocol { Tcp, Udp }

    public class NatDeviceNotFoundException : Exception;

    public class Mapping(Protocol protocol, int privatePort, int publicPort, string description)
    {
        public Protocol Protocol => protocol;
        public int PrivatePort => privatePort;
        public int PublicPort => publicPort;
        public string Description => description;
    }

    public class NatDevice(string localAddress)
    {
        // For the test: when the search returned this device, and the mappings asked for.
        public TimeSpan? FoundAt;
        public readonly ConcurrentQueue<Mapping> Mappings = new();

        public IPEndPoint HostEndPoint { get; } = new(IPAddress.Loopback, 1900);
        public IPAddress LocalAddress { get; } = IPAddress.Parse(localAddress);

        public Task CreatePortMapAsync(Mapping mapping)
        {
            Mappings.Enqueue(mapping);
            return Task.CompletedTask;
        }
    }

    public class NatDiscoverer
    {
        public Task<NatDevice> DiscoverDeviceAsync(PortMapper mapper, CancellationTokenSource cts)
        {
            var routers = Routers.Current.Value ?? throw new InvalidOperationException("No routers for this network");
            routers.Searched.Enqueue(mapper);
            return (mapper == PortMapper.Upnp ? routers.Upnp : routers.Pmp)(cts.Token);
        }
    }
}

namespace FsCopilot.Direct.Tests
{
    using System.Net;
    using LiteNetLib;
    using LiteNetLib.Utils;
    using Open.Nat;
    using Serilog.Core;
    using Serilog.Events;

    public delegate Task<NatDevice> Answer(CancellationToken ct);

    // The routers around one network. Current is set just before the constructor of the network and flows
    // into its background tasks, so each network keeps its own routers.
    public sealed class Routers(Answer upnp, Answer pmp)
    {
        public static readonly AsyncLocal<Routers?> Current = new();

        public Answer Upnp => upnp;
        public Answer Pmp => pmp;
        public readonly ConcurrentQueue<PortMapper> Searched = new();

        // The search fails at once.
        public static Task<NatDevice> Nothing(CancellationToken ct) =>
            Task.FromException<NatDevice>(new NatDeviceNotFoundException());

        // Like the real library: wait for the cancellation, then report that nothing was found.
        public static Task<NatDevice> Silence(CancellationToken ct) => Search(null, Timeout.InfiniteTimeSpan, ct);

        public static Answer Found(NatDevice device, double seconds = 0) =>
            ct => Search(device, TimeSpan.FromSeconds(seconds), ct);

        private static async Task<NatDevice> Search(NatDevice? device, TimeSpan delay, CancellationToken ct)
        {
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { throw new NatDeviceNotFoundException(); }
            device!.FoundAt = Clock.Now;
            return device;
        }
    }

    public static class Clock
    {
        private static readonly Stopwatch Watch = Stopwatch.StartNew();
        public static TimeSpan Now => Watch.Elapsed;
    }

    // Keeps each log event with the routers of the network that wrote it.
    public sealed class LogMemory : ILogEventSink
    {
        private readonly ConcurrentQueue<(Routers? Routers, LogEvent Event)> _events = new();

        public void Emit(LogEvent e) => _events.Enqueue((Routers.Current.Value, e));

        public bool Contains(Routers routers, string text) =>
            _events.Any(x => x.Routers == routers && x.Event.RenderMessage().Contains(text));

        // The "DIR self -> target" lines of AskIntroduce.
        public int CountDir(string selfId) => _events.Count(x =>
            x.Event.RenderMessage().Contains("[Peer2Peer] DIR ") &&
            x.Event.Properties.TryGetValue("SelfId", out var v) && v is ScalarValue { Value: string id } && id == selfId);
    }

    // The part of FsCopilot.Discovery/Stun.cs that the networks need, on a loopback address.
    public sealed class MiniStun : IDisposable
    {
        // Target is null for an introduction. InternalPort is the port the peer says it uses.
        public sealed record Packet(int Order, TimeSpan At, IPEndPoint From, string Id, string? Target, int InternalPort);

        private const int Port = 3480; // fixed in P2PNetwork.cs
        private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(15); // as in Stun.cs

        private readonly EventBasedNetListener _listener = new();
        private readonly EventBasedNatPunchListener _natListener = new();
        private readonly ConcurrentQueue<Packet> _packets = new();
        private readonly ConcurrentQueue<Packet> _waitingCalls = new();
        private readonly ConcurrentQueue<Packet> _waitingIntroductions = new();
        private readonly ConcurrentQueue<string> _unknownCallers = new();
        // First arrival time and latest endpoint of each id. Used by the loop only.
        private readonly Dictionary<string, (TimeSpan First, IPEndPoint Last)> _peers = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly NetManager _net;
        private Task _loop = Task.CompletedTask;

        // Random, so that two runs on the same machine do not collide.
        public IPAddress Address { get; } = new([127, (byte)Random.Shared.Next(1, 255), (byte)Random.Shared.Next(256),
            (byte)Random.Shared.Next(1, 255)]);

        public MiniStun()
        {
            // Unsynced: events come straight from the receive thread, with the true order and arrival time.
            _net = new(_listener)
            {
                NatPunchEnabled = true,
                UnconnectedMessagesEnabled = true,
                IPv6Enabled = false,
                UnsyncedEvents = true,
                EnableStatistics = true
            };
            _net.NatPunchModule.UnsyncedEvents = true;
            _net.NatPunchModule.Init(_natListener);
            _listener.ConnectionRequestEvent += request => request.Reject();
            _listener.NetworkReceiveUnconnectedEvent += OnMessage;
            _natListener.NatIntroductionRequest += OnIntroduction;
        }

        public bool Start()
        {
            if (!_net.Start(Address, IPAddress.IPv6Loopback, Port)) return false;
            _loop = Task.Run(() => Loop(_cts.Token));
            return true;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _loop.Wait();
            _net.Stop();
        }

        public long Received => _net.Statistics.PacketsReceived;
        public int Understood => _packets.Count;
        public Packet[] From(IPEndPoint endpoint) => _packets.Where(p => p.From.Equals(endpoint)).ToArray();
        public Packet[] Calls(string id) => _packets.Where(p => p.Id == id && p.Target != null).ToArray();
        public Packet[] Introductions(string id) => _packets.Where(p => p.Id == id && p.Target == null).ToArray();
        public Packet? Introduction(string id) => Introductions(id).FirstOrDefault();
        // The CALLs that came too early for their caller to be known.
        public int UnknownCallers(string id) => _unknownCallers.Count(x => x == id);

        private Packet Record(IPEndPoint from, string id, string? target, int internalPort = 0)
        {
            var packet = new Packet(_packets.Count, Clock.Now, new(from.Address, from.Port), id, target, internalPort);
            _packets.Enqueue(packet);
            return packet;
        }

        private async Task Loop(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    Register();
                    while (_waitingCalls.TryDequeue(out var call))
                    {
                        Register(); // an older introduction may have been queued since
                        HandleCall(call);
                    }
                    await Task.Delay(Tick, ct);
                }
            }
            catch (OperationCanceledException) { /* normal */ }
        }

        private void Register()
        {
            while (_waitingIntroductions.TryDequeue(out var p))
                _peers[p.Id] = (_peers.TryGetValue(p.Id, out var known) ? known.First : p.At, p.From);
        }

        // Stun.cs polls the CALLs before the introductions, so an introduction can wait up to one tick. Always take
        // that worst case, from the arrival times: a late loop on a loaded machine changes nothing.
        private IPEndPoint? Find(string id, TimeSpan callAt) =>
            _peers.TryGetValue(id, out var peer) && callAt - peer.First >= Tick ? peer.Last : null;

        private void HandleCall(Packet call)
        {
            var from = Find(call.Id, call.At);
            var to = Find(call.Target!, call.At);
            if (from == null) _unknownCallers.Enqueue(call.Id);

            // The external endpoint is also given as the internal one: nothing goes to a real interface.
            if (from != null && to != null)
                _net.NatPunchModule.NatIntroduce(from, from, to, to, $"PEERS|{call.Id}|{call.Target}");
            else
                _net.SendUnconnectedMessage(NetDataWriter.FromString($"REJECT|{call.Id}|{call.Target}|NOT_FOUND"), call.From);
        }

        private void OnIntroduction(IPEndPoint local, IPEndPoint remote, string id)
        {
            var packet = Record(remote, id, null, local.Port);
            if (id.Length == 8) _waitingIntroductions.Enqueue(packet);
        }

        private void OnMessage(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type)
        {
            var text = reader.GetString();
            reader.Recycle();
            var parts = text.Split('|');
            if (parts is not ["CALL", { Length: 8 } self, { Length: 8 } target])
            {
                Record(remote, text, "");
                return;
            }

            _waitingCalls.Enqueue(Record(remote, self, target));
        }
    }
}
