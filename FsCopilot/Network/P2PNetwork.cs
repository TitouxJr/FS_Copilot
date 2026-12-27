namespace FsCopilot.Network;

using System.Linq;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using Open.Nat;

public sealed class P2PNetwork : INetwork, IDisposable
{
    private const int StunPort = 3480;
    
    private static readonly TimeSpan IntroduceInterval = TimeSpan.FromSeconds(20);
    // HybridNetwork gives a direct attempt 4 s: keep most of it for the connection.
    private static readonly TimeSpan RouterSearchWait = TimeSpan.FromSeconds(1.5);
    // The STUN server polls every 15 ms, CALLs first: a CALL in the same tick as our first introduction is rejected.
    private static readonly TimeSpan FirstIntroductionWait = TimeSpan.FromMilliseconds(150);
    
    private readonly CancellationTokenSource _cts = new();
    // True once the socket is open, false if it never will be.
    private readonly TaskCompletionSource<bool> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _netLock = new();
    private readonly EventBasedNatPunchListener _natListener = new();
    private readonly EventBasedNetListener _netListener = new();
    private readonly ConcurrentDictionary<Type, object> _streams = new();
    private readonly Subject<Unit> _publish = new();
    private readonly Codecs _codecs = new Codecs()
            .Add<PeerTags, PeerTags.Codec>();
    
    private readonly ConcurrentDictionary<string, string> _peerNames = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConnectionResult>> _connectWaiters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Link> _links = new(StringComparer.Ordinal); // the link in use per peer, also the lock
    private readonly HashSet<string> _yielded = new(StringComparer.Ordinal); // the relay is about to take these
    private readonly Dictionary<IPEndPoint, long> _dialed = new(); // when, polling loop only
    internal Func<string, bool>? Relayed { get; set; }
    internal event Action<string>? LinkLost;
    
    private readonly string _host;
    private readonly string _peerId;
    private readonly string _selfName;
    private readonly bool _autoConnect;
    private readonly NetManager _net;

    private IPEndPoint? _stunEndpoint;
    // Written once, under _netLock, by the first EnsureIntroduced that succeeds.
    private long? _firstIntroducedAt;

    public IObservable<ICollection<Peer>> Peers { get; }

    public P2PNetwork(string host, string peerId, string name, bool autoConnect = true)
    {
        _host = host;
        _peerId = peerId;
        _selfName = name;
        _autoConnect = autoConnect;

        _net = new(_netListener)
        {
            NatPunchEnabled = true,
            UnconnectedMessagesEnabled = true,
            DisconnectTimeout = 15000
        };
        _net.NatPunchModule.Init(_natListener);

        _natListener.NatIntroductionSuccess += OnNatIntroduction;
        _netListener.ConnectionRequestEvent += OnConnectionRequest;
        _netListener.PeerConnectedEvent += OnConnectionSuccess;
        _netListener.PeerDisconnectedEvent += OnPeerDisconnected;
        _netListener.NetworkReceiveEvent += OnMessage;
        _netListener.NetworkReceiveUnconnectedEvent += OnUnconnected;

        Peers = Observable.Interval(TimeSpan.FromSeconds(1))
            .ObserveOn(TaskPoolScheduler.Default)
            .Select(_ =>
            {
                lock (_links)
                    return _links
                        .Select(l => new Peer(
                            l.Key,
                            _peerNames.TryGetValue(l.Key, out var peerName) ? peerName : string.Empty,
                            l.Value.Peer.Ping,
                            Peer.TransportKind.Direct))
                        .ToArray();
            })
            .Publish()
            .RefCount();
        
        Stream<PeerTags>().Subscribe(OnPeerTags, _cts.Token);

        Task.Run(() => Start(_cts.Token), _cts.Token);
        Task.Run(() => Loop(_cts.Token), _cts.Token);
        Task.Run(() => IntroduceLoop(_cts.Token), _cts.Token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _opened.TrySetResult(false);
        lock (_netLock) _net.Stop();
        _publish.OnCompleted();

        foreach (var subj in _streams.Values)
        {
            var mi = subj.GetType().GetMethod("OnCompleted");
            mi?.Invoke(subj, null);
        }
    }

    private async Task Start(CancellationToken ct)
    {
        // Open.NAT works synchronously before its first await.
        var search = Task.Run(() => FindRouter(ct));
        var opened = false;
        try
        {
            await Task.WhenAny(search, Task.Delay(RouterSearchWait, ct));
            opened = Open(search.IsCompletedSuccessfully ? search.Result.Device : null, ct);
        }
        finally
        {
            _opened.TrySetResult(opened);
        }
        if (!opened) return;

        var (device, portMapper) = await search;
        if (device == null) return;

        try
        {
            await device.CreatePortMapAsync(new(Protocol.Udp, _net.LocalPort, _net.LocalPort, "FS Copilot"));
            Log.Information("[Peer2Peer] {Mapper} {Host} -> {Address}", portMapper == PortMapper.Upnp ? "UPnP" : "NAT-PMP", 
                device.HostEndPoint.Address, new IPEndPoint(device.LocalAddress, _net.LocalPort));
        }
        catch { /* ignore */ }
    }

    private bool Open(NatDevice? device, CancellationToken ct)
    {
        // Dispose cancels, then stops under this lock: no socket is left open.
        lock (_netLock)
        {
            if (ct.IsCancellationRequested) return false;

            try
            {
                if (device != null && _net.Start(device.LocalAddress, IPAddress.IPv6Any, 0))
                {
                    Log.Information("[Peer2Peer] BIND {Address}", device.LocalAddress);
                    return true;
                }
            }
            catch (Exception) { /* use any address */ }

            try
            {
                if (_net.Start()) return true;
                Log.Error("[Peer2Peer] Failed to open the socket");
            }
            catch (Exception e) { Log.Error(e, "[Peer2Peer] Failed to open the socket"); }

            return false;
        }
    }

    // One search after the other: Open.NAT keeps a static device list that is not thread-safe.
    private static async Task<(NatDevice? Device, PortMapper Mapper)> FindRouter(CancellationToken ct)
    {
        var device = await GetNat(PortMapper.Upnp, ct);
        return device != null
            ? (device, PortMapper.Upnp)
            : (await GetNat(PortMapper.Pmp, ct), PortMapper.Pmp);
    }

    private static async Task<NatDevice?> GetNat(PortMapper mapper, CancellationToken ct)
    {
        try
        {
            var discoverer = new NatDiscoverer();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            return await discoverer.DiscoverDeviceAsync(mapper, timeoutCts);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _net.PollEvents();
                _net.NatPunchModule.PollEvents();

                await Task.Delay(15, ct);
            }
            catch (OperationCanceledException) { /* normal */ }
            catch (Exception e) { Log.Error(e, "[Peer2Peer] Loop error"); }
        }
    }

    private async Task IntroduceLoop(CancellationToken ct)
    {
        await Task.Delay(1000, ct);
        if (!await _opened.Task.WaitAsync(ct)) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnsureIntroduced(ct);
                await Task.Delay(IntroduceInterval, ct);
            }
            catch (OperationCanceledException) { /* normal */ }
            catch (Exception e) { Log.Error(e, "[Peer2Peer] Failed to introduce"); }
        }
    }

    private void OnNatIntroduction(IPEndPoint endpoint, NatAddressType type, string token)
    {
        var parts = token.Split('|');
        if (parts.Length < 3) return;
        
        var targetPeer = parts.Skip(1).First(p => p != _peerId);
        Log.Debug("[Peer2Peer] NAT {Peer} -> {Address}",targetPeer, endpoint);
        if (IsRefused(targetPeer)) return;

        // Raised for the internal and the external endpoint, which can be the same. A second dial could
        // replace the link just accepted from the partner, on one side only. LiteNetLib retries by itself.
        if (_dialed.TryGetValue(endpoint, out var last) && Stopwatch.GetElapsedTime(last).TotalSeconds < 1) return;
        _dialed[endpoint] = Stopwatch.GetTimestamp();

        var peer = _net.Connect(endpoint, $"{_peerId}|{targetPeer}|{_codecs.Schema}");
        if (peer == null) return; // already awaiting
        peer.Tag = targetPeer;
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        var token = request.Data.GetString();
        var parts = token.Split("|");
        if (parts.Length < 3) { request.Reject(); return; }
        var targetPeer = parts.First(p => p != _peerId);
        var schema = parts[2];
        if (!_codecs.Schema.Equals(schema))
        {
            request.Reject(NetDataWriter.FromString(_peerId)); 
            return;
        }

        var peer = request.Accept();
        peer.Tag = targetPeer;
    }

    private void OnConnectionSuccess(NetPeer peer)
    {
        var peerId = peer.Tag as string ?? string.Empty;
        Log.Debug("[Peer2Peer] CON {Peer} -> {Address}", peerId, new IPEndPoint(peer.Address, peer.Port));

        if (!string.IsNullOrEmpty(peerId) && !Admit(peerId, peer))
        {
            peer.Disconnect();
            return;
        }

        if (!string.IsNullOrEmpty(peerId) && _connectWaiters.TryGetValue(peerId, out var tcs))
            tcs.TrySetResult(ConnectionResult.Success);
        
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Any);

        var peerList = new PeerTags(peers
            .Where(p => p.Tag is string)
            .Select(p => new PeerTags.Tag(
                (string)p.Tag,
                _peerNames.TryGetValue((string)p.Tag, out var peerName) ? peerName : string.Empty))
            .Prepend(new(_peerId, _selfName))
            .ToArray());

        var data = _codecs.Encode(peerList);
        if (data.Length == 0) return;
        peer.Send(data, DeliveryMethod.ReliableUnordered);
    }

    private void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
    {
        if (info.Reason == DisconnectReason.PeerToPeerConnection) return;
        var peerId = peer.Tag as string ?? string.Empty;
        Log.Debug("[Peer2Peer] DIS {PeerId} -> {Address} ({Reason})",
            peerId, new IPEndPoint(peer.Address, peer.Port), info.Reason);

        if (string.IsNullOrEmpty(peerId))
            return;

        if (info.Reason == DisconnectReason.ConnectionRejected)
        {
            if (_connectWaiters.TryGetValue(peerId, out var tcs))
                tcs.TrySetResult(ConnectionResult.Rejected);

            Log.Debug("[Peer2Peer] REJ {PeerId} {Reason}", peerId, "VERSION_MISMATCH");
            return;
        }

        // If we were waiting for this connection and it died -> fail
        if (_connectWaiters.TryGetValue(peerId, out var waiter))
            waiter.TrySetResult(ConnectionResult.Failed);

        if (Forget(peerId, peer) && info.Reason is DisconnectReason.Timeout or DisconnectReason.PeerNotFound
                or DisconnectReason.HostUnreachable or DisconnectReason.NetworkUnreachable)
            LinkLost?.Invoke(peerId);
    }

    private void OnMessage(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
    {
        var packet = _codecs.Decode(reader);
        if (packet == null)
        {
            Log.Error("[Peer2Peer] An error occurred while decoding message {Data}", reader.RawData);
            return;
        }

        if (!Accepts(peer)) return;
        if (!_streams.TryGetValue(packet.GetType(), out var subjObj)) return;
        var onNextMethod = subjObj.GetType().GetMethod("OnNext");
        onNextMethod!.Invoke(subjObj, [packet]);
    }
    
    private void OnUnconnected(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type)
    {
        if (type != UnconnectedMessageType.BasicMessage)
        {
            reader.Recycle();
            return;
        }

        var msg = reader.GetString();
        reader.Recycle();

        // REJECT|selfId|targetId|NOT_FOUND
        if (!msg.StartsWith("REJECT|", StringComparison.Ordinal)) return;

        var parts = msg.Split('|');
        if (parts.Length < 4) return;

        var selfId = parts[1];
        var targetId = parts[2];
        var reason = parts[3];

        Log.Debug("[Peer2Peer] REJ {PeerId} {Reason}", targetId, reason);
        // If Connect(targetId) is waiting — resolve immediately
        if (_connectWaiters.TryGetValue(targetId, out var tcs))
            tcs.TrySetResult(ConnectionResult.Failed);
    }

    private void OnPeerTags(PeerTags tags)
    {
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Any);
        
        foreach (var tag in tags.Peers)
        {
            if (tag.PeerId == _peerId) continue;
            _peerNames.AddOrUpdate(tag.PeerId, tag.Name, (_, _) => tag.Name);
            
            if (_autoConnect && !peers.Any(p => p.Tag.Equals(tag.PeerId))) AskIntroduce(tag.PeerId);
        }
    }

    public async Task<ConnectionResult> Connect(string target, CancellationToken ct)
    {
        if (target.Trim().Equals(_peerId, StringComparison.OrdinalIgnoreCase)) return ConnectionResult.Failed;
        // Already connected?
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Connected);
        if (peers.Any(p => (p.Tag as string) == target))
            return ConnectionResult.Success;

        var tcs = new TaskCompletionSource<ConnectionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_connectWaiters.TryAdd(target, tcs))
            return ConnectionResult.Failed;

        try
        {
            await EnsureIntroduced(ct).ConfigureAwait(false);

            var wait = FirstIntroductionWait - Stopwatch.GetElapsedTime(_firstIntroducedAt!.Value);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);

            AskIntroduce(target);

            using var reg = ct.Register(
                static s => ((TaskCompletionSource<ConnectionResult>)s!).TrySetResult(ConnectionResult.Failed),
                tcs);

            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ConnectionResult.Failed;
        }
        catch (InvalidOperationException)
        {
            return ConnectionResult.Failed;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Peer2Peer] Connect failed");
            return ConnectionResult.Failed;
        }
        finally
        {
            _connectWaiters.TryRemove(target, out _);
        }
    }

    public void Disconnect()
    {
        lock (_links) _links.Clear();
        _net.DisconnectAll();
    }

    internal bool IsLinked(string id)
    {
        lock (_links)
            return _links.TryGetValue(id, out var link) && link.Peer.ConnectionState == ConnectionState.Connected;
    }

    // False if a direct link is in use. Otherwise direct links to this peer are refused until Unyield.
    internal bool Yield(string id)
    {
        lock (_links)
        {
            if (IsLinked(id)) return false;
            _yielded.Add(id);
            return true;
        }
    }

    internal void Unyield(string id)
    {
        lock (_links) _yielded.Remove(id);
    }

    internal void Close(string id)
    {
        lock (_links) _links.Remove(id);
        foreach (var peer in PeersOf(id, ConnectionState.Any)) peer.Disconnect();
        if (_connectWaiters.TryGetValue(id, out var tcs)) tcs.TrySetResult(ConnectionResult.Failed);
    }

    private bool IsRefused(string id)
    {
        lock (_links) return _yielded.Contains(id) || Relayed?.Invoke(id) == true;
    }

    // A live link gets a ping every second.
    private static bool IsLive(NetPeer peer) =>
        peer.ConnectionState == ConnectionState.Connected && peer.TimeSinceLastPacket <= 3000;

    private List<NetPeer> PeersOf(string id, ConnectionState state)
    {
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, state);
        return peers.FindAll(p => p.Tag as string == id);
    }

    // Decides on a new link: use it, keep it as a spare, or have it closed (false).
    private bool Admit(string id, NetPeer peer)
    {
        lock (_links)
        {
            if (IsRefused(id)) return false;
            // Only one side may close the new link, or each could close a different one.
            if (_links.TryGetValue(id, out var link) && link.Peer != peer && IsLive(link.Peer))
                return string.CompareOrdinal(_peerId, id) > 0;

            // A stale link stays as a spare: it may be live for the partner, who then closes the new one,
            // and Forget falls back to it. If it is dead it times out by itself.
            _links[id] = new(peer);
            return true;
        }
    }

    // True if packets from this link are to be handled.
    private bool Accepts(NetPeer peer)
    {
        lock (_links)
        {
            if (peer.Tag is not string id || IsRefused(id) || !_links.TryGetValue(id, out var link)) return false;
            if (link.Peer == peer) return link.Heard = true;
            if (peer.ConnectionState != ConnectionState.Connected) return false;
            if (!link.Heard || !IsLive(link.Peer))
            {
                // The partner chose this one.
                _links[id] = new(peer) { Heard = true };
                return true;
            }
        }

        // The partner sends on both links (version without a single link per peer).
        peer.Disconnect();
        return false;
    }

    // True if this was the link in use and no other one replaces it.
    private bool Forget(string id, NetPeer peer)
    {
        lock (_links)
        {
            if (!_links.TryGetValue(id, out var link) || link.Peer != peer) return false;
            _links.Remove(id);
            if (PeersOf(id, ConnectionState.Connected).FirstOrDefault() is not { } spare) return true;
            _links[id] = new(spare);
            return false;
        }
    }

    private sealed class Link(NetPeer peer)
    {
        public readonly NetPeer Peer = peer;
        public bool Heard;
    }

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
    {
        var data = _codecs.Encode(packet);
        if (data.Length == 0) return;
        var method = unreliable ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered;
        NetPeer[] targets;
        lock (_links) targets = _links.Where(l => !IsRefused(l.Key)).Select(l => l.Value.Peer).ToArray();
        foreach (var peer in targets) peer.Send(data, method);
    }

    public IObservable<TPacket> Stream<TPacket>() =>
        ((IObservable<TPacket>)_streams.GetOrAdd(typeof(TPacket), _ => new Subject<TPacket>()))
        .ObserveOn(TaskPoolScheduler.Default);

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new() =>
        _codecs.Add<TPacket, TCodec>();
    
    private async Task<IPEndPoint?> ResolveStunEndpoint(CancellationToken ct)
    {
        try
        {
            var ips = await Dns.GetHostAddressesAsync(_host, ct);
            var ip = ips.FirstOrDefault(x =>
                x.AddressFamily is AddressFamily.InterNetworkV6 or AddressFamily.InterNetwork);
            return ip is null ? null : new IPEndPoint(ip, StunPort);
        }
        catch
        {
            return null;
        }
    }

    private async Task EnsureIntroduced(CancellationToken ct)
    {
        if (_stunEndpoint is null)
            _stunEndpoint = await ResolveStunEndpoint(ct);

        if (_stunEndpoint is null)
            throw new InvalidOperationException("STUN endpoint resolution failed");

        // LiteNetLib silently drops what is sent before the socket is open.
        if (!await _opened.Task.WaitAsync(ct))
            throw new InvalidOperationException("Socket is not open");

        // LiteNetLib writes these requests in one shared buffer.
        lock (_netLock)
        {
            _net.NatPunchModule.SendNatIntroduceRequest(_stunEndpoint, _peerId);
            _firstIntroducedAt ??= Stopwatch.GetTimestamp();
        }
    }

    private void AskIntroduce(string targetPeerId)
    {
        if (_stunEndpoint == null) return;
        _net.SendUnconnectedMessage(NetDataWriter.FromString($"CALL|{_peerId}|{targetPeerId}"), _stunEndpoint);
        Log.Debug("[Peer2Peer] DIR {SelfId} -> {TargetId}", _peerId, targetPeerId);
    }
}