namespace FsCopilot.Network;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;

public sealed class HybridNetwork : INetwork, IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly string _peerId;
    private static readonly TimeSpan DirectAttemptTimeout = TimeSpan.FromSeconds(4);

    private readonly P2PNetwork _p2p;
    private readonly RelayNetwork _relay;

    private static readonly TimeSpan RestoreTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RestorePause = TimeSpan.FromSeconds(1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _directAttempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _restoring = new(StringComparer.Ordinal);
    private CancellationTokenSource _left = new(); // cancelled and replaced when the user leaves

    public IObservable<ICollection<Peer>> Peers { get; }

    public HybridNetwork(string host, string peerId, string name)
    {
        _peerId = peerId;
        _p2p = new(host, peerId, name, false);
        _relay = new(host, peerId, name, false);

        // The relay sends to all its linked peers without telling who sent, so a relayed copy can be
        // neither avoided nor recognised. A direct one can: the relay link wins.
        _p2p.Relayed = _relay.IsLinked;
        _relay.LinkUp += OnRelayLinkUp;
        _relay.LinkLost += id => _ = RestoreAsync(id);
        _p2p.LinkLost += id => _ = RestoreAsync(id);

        // Merge peers from both networks. Prefer Relay if both exist for same PeerId.
        Peers = Observable.CombineLatest(
                _p2p.Peers.StartWith(),
                _relay.Peers.StartWith(),
                MergePeers)
            .Publish()
            .RefCount();
        
        Stream<PeerTags>().Subscribe(OnPeerTags, _cts.Token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _p2p.Dispose();
        _relay.Dispose();
    }

    private bool IsLinked(string id) => _relay.IsLinked(id) || _p2p.IsLinked(id);

    public async Task<ConnectionResult> Connect(string target, CancellationToken ct)
    {
        // One attempt at a time per target, a second caller then finds the link
        var attempt = _attempts.GetOrAdd(target, _ => new(1, 1));
        try
        {
            await attempt.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return IsLinked(target) ? ConnectionResult.Success : ConnectionResult.Failed;
        }

        try
        {
            return IsLinked(target)
                ? ConnectionResult.Success
                : await ConnectUnlinked(target, ct).ConfigureAwait(false);
        }
        finally
        {
            attempt.Release();
        }
    }

    private async Task<ConnectionResult> ConnectUnlinked(string target, CancellationToken ct)
    {
        // 1) Try Direct with timeout = 5s (implemented here, not inside P2PNetwork)
        using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        directCts.CancelAfter(DirectAttemptTimeout);
        
        ConnectionResult directResult;
        _directAttempts[target] = directCts;
        try
        {
            // Checked after registering: from here on OnRelayLinkUp ends the attempt
            if (_relay.IsLinked(target)) return ConnectionResult.Success;
            directResult = await _p2p.Connect(target, directCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _directAttempts.TryRemove(target, out _);
        }

        if (directResult == ConnectionResult.Success || IsLinked(target))
            return ConnectionResult.Success;
        
        // If caller cancelled - stop here
        if (ct.IsCancellationRequested)
            return ConnectionResult.Failed;

        // 2) Fallback to Relay (use original token, no hidden timeout)
        ConnectionResult relayResult;
        try
        {
            relayResult = await _relay.Connect(target, () => _p2p.Yield(target), ct).ConfigureAwait(false);
        }
        finally
        {
            _p2p.Unyield(target);
        }

        return IsLinked(target) ? ConnectionResult.Success : relayResult;
    }

    private void OnRelayLinkUp(string id)
    {
        _p2p.Close(id);
        if (!_directAttempts.TryGetValue(id, out var directCts)) return;
        try { directCts.Cancel(); }
        catch (ObjectDisposedException) { /* the attempt has just ended */ }
    }

    public void Disconnect()
    {
        Interlocked.Exchange(ref _left, new()).Cancel();

        // "Virtual disconnect" semantics depend on your implementations.
        // Here we call both to keep state consistent.
        _p2p.Disconnect();
        _relay.Disconnect();
    }

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
    {
        // Each peer gets the packet once: the direct network skips the peers that have a relay link,
        // and the relay only reaches those.
        _p2p.SendAll(packet, unreliable);
        _relay.SendAll(packet, unreliable);
    }

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new()
    {
        // Register in both so decoding works no matter which transport delivered the packet.
        _p2p.RegisterPacket<TPacket, TCodec>();
        _relay.RegisterPacket<TPacket, TCodec>();
    }

    public IObservable<TPacket> Stream<TPacket>()
        => Observable.Merge(_p2p.Stream<TPacket>(), _relay.Stream<TPacket>());

    private static ICollection<Peer> MergePeers(ICollection<Peer> p2pPeers, ICollection<Peer> relayPeers)
    {
        var dict = new Dictionary<string, Peer>(StringComparer.Ordinal);

        foreach (var p in p2pPeers) dict[p.PeerId] = p;
        // Prefer relay
        foreach (var p in relayPeers) dict[p.PeerId] = p;

        return dict.Values.ToArray();
    }

    private async Task RestoreAsync(string peerId)
    {
        if (!_restoring.TryAdd(peerId, true)) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, Volatile.Read(ref _left).Token);
            cts.CancelAfter(RestoreTimeout);

            while (true)
            {
                var result = await Connect(peerId, cts.Token).ConfigureAwait(false);
                if (result == ConnectionResult.Rejected || IsLinked(peerId)) return;
                await Task.Delay(RestorePause, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* normal */ }
        catch (Exception e) { Log.Error(e, "[Hybrid] Restore failed"); }
        finally { _restoring.TryRemove(peerId, out _); }
    }

    private void OnPeerTags(PeerTags tags)
    {
        var peerIds = tags.Peers
            .Select(t => t.PeerId)
            .Where(id => id != _peerId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        _ = ConnectBurstAsync(peerIds);
    }

    private async Task ConnectBurstAsync(string[] peerIds)
    {
        using var hybridCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, Volatile.Read(ref _left).Token);
        hybridCts.CancelAfter(DirectAttemptTimeout * 2);

        try
        {
            var token = hybridCts.Token;
            var tasks = peerIds.Select(id => Connect(id, token)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* normal */ }
        catch (Exception e) { Log.Error(e, "[Hybrid] ConnectBurst failed"); }
    }
}