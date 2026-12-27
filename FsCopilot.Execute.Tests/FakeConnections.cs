// Stand-ins for the two SimConnect threads. Configuration and posted actions run at once, on the caller's thread.
using Microsoft.FlightSimulator.SimConnect;

namespace FsCopilot.Connection;

public sealed class SimConnectConsumer(string appName) : IDisposable
{
    private readonly SimConnect _sim = new();

    public string AppName { get; } = appName;
    public IObservable<bool> Connected { get; } = new Subject<bool>();
    public IObservable<string> Aircraft { get; } = new Subject<string>();
    public IObservable<SIMCONNECT_RECV_SIMOBJECT_DATA> SimObjectData { get; } = new Subject<SIMCONNECT_RECV_SIMOBJECT_DATA>();
    public IObservable<SIMCONNECT_RECV_CLIENT_DATA> SimClientData { get; } = new Subject<SIMCONNECT_RECV_CLIENT_DATA>();
    public IObservable<SIMCONNECT_RECV_EVENT> SimEventData { get; } = new Subject<SIMCONNECT_RECV_EVENT>();

    public IDisposable Configure(Action<SimConnect> configure, Action<SimConnect> deconfigure)
    {
        configure(_sim);
        return Disposable.Create(() => deconfigure(_sim));
    }

    public void Dispose() { }
}

public sealed class SimConnectProducer : IDisposable
{
    // SimClient creates its producer itself, so the test reaches it through here.
    public static SimConnectProducer? Last { get; private set; }

    private readonly Lock _lock = new(); // the control timer posts from another thread
    private readonly SimConnect _sim = new();

    public SimConnectProducer(string appName) => Last = this;

    public void Post(Action<SimConnect> action)
    {
        lock (_lock) action(_sim);
    }

    public IDisposable Configure(Action<SimConnect> configure, Action<SimConnect> deconfigure)
    {
        Post(configure);
        return Disposable.Create(() => Post(deconfigure));
    }

    // Returns the writes made since the last call.
    public List<(string Area, byte[] Bytes)> TakeWrites()
    {
        lock (_lock)
        {
            var writes = _sim.Writes.ToList();
            _sim.Writes.Clear();
            return writes;
        }
    }

    public void Dispose() { }
}
