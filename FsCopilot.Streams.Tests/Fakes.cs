// Simulated I/O only: the SimConnect SDK, the consumer/producer wrappers and the network.
// Everything between them is the production code linked by the project.
using System.Reflection;

namespace Avalonia.Platform { } // Production's unused namespace import.

namespace Microsoft.FlightSimulator.SimConnect
{
    public enum SIMCONNECT_DATATYPE
    {
        INT8, INT32, INT64, FLOAT32, FLOAT64, STRING8, STRING32, STRING64, STRING128, STRING256, STRINGV
    }

    public enum SIMCONNECT_DATA_SET_FLAG { DEFAULT }
    public enum SIMCONNECT_EVENT_FLAG { GROUPID_IS_PRIORITY }
    public enum SIMCONNECT_CLIENT_DATA_SET_FLAG { DEFAULT }
    public enum SIMCONNECT_CLIENT_DATA_PERIOD { SECOND, ON_SET }
    public enum SIMCONNECT_CLIENT_DATA_REQUEST_FLAG { DEFAULT }
    public enum SIMCONNECT_CREATE_CLIENT_DATA_FLAG { DEFAULT }
    public enum SIMCONNECT_PERIOD { NEVER, SIM_FRAME }
    public enum SIMCONNECT_DATA_REQUEST_FLAG { DEFAULT, CHANGED }

    public class SIMCONNECT_RECV_SIMOBJECT_DATA
    {
        public uint dwDefineID;
        public object[] dwData = [];
    }

    public class SIMCONNECT_RECV_CLIENT_DATA
    {
        public uint dwDefineID;
        public object[] dwData = [];
    }

    public class SIMCONNECT_RECV_EVENT
    {
        public uint uGroupID;
        public uint uEventID;
        public uint dwData;
    }

    public sealed class SimConnect
    {
        public const uint SIMCONNECT_UNUSED = uint.MaxValue;
        public const uint SIMCONNECT_OBJECT_ID_USER = 0;
        public const uint SIMCONNECT_GROUP_PRIORITY_HIGHEST = 1;

        // A string payload containing one of these makes SetClientData throw.
        // The second one survives Definition.ParseSet, which only keeps numbers.
        public const string TextMarker = "BOOM";
        public const string NumberMarker = "424242";

        public ConcurrentDictionary<string, uint> ClientData { get; } = new();
        public ConcurrentDictionary<string, uint> DataDefinitions { get; } = new();
        public ConcurrentDictionary<Type, uint> Structs { get; } = new();

        /// <summary>Strings successfully written with SetClientData (field Msg of the payload).</summary>
        public ConcurrentQueue<string> Messages { get; } = new();

        public void MapClientDataNameToID(string name, Enum id) => ClientData[name] = Convert.ToUInt32(id);
        public void CreateClientData(Enum id, uint size, SIMCONNECT_CREATE_CLIENT_DATA_FLAG flags) { }
        public void AddToClientDataDefinition(Enum id, uint offset, uint size, float epsilon, uint datumId) { }
        public void RegisterStruct<TRecv, TData>(Enum id) { }
        public void ClearClientDataDefinition(Enum id) { }

        public void RequestClientData(Enum dataId, Enum requestId, Enum defineId, SIMCONNECT_CLIENT_DATA_PERIOD period,
            SIMCONNECT_CLIENT_DATA_REQUEST_FLAG flags, uint origin, uint interval, uint limit) { }

        public void SetClientData(Enum dataId, Enum defineId, SIMCONNECT_CLIENT_DATA_SET_FLAG flags, uint reserved, object data)
        {
            if (data.GetType().GetField("Msg")?.GetValue(data) is not string message) return;
            if (message.Contains(TextMarker) || message.Contains(NumberMarker))
                throw new InvalidOperationException("Simulated SetClientData failure");
            Messages.Enqueue(message);
        }

        public void AddToDataDefinition(Enum id, string name, string units, SIMCONNECT_DATATYPE type, float epsilon, uint datumId) =>
            DataDefinitions[name] = Convert.ToUInt32(id);

        public void RegisterDataDefineStruct<T>(Enum id) => Structs[typeof(T)] = Convert.ToUInt32(id);
        public void ClearDataDefinition(Enum id) { }

        public void RequestDataOnSimObject(Enum requestId, Enum defineId, uint objectId, SIMCONNECT_PERIOD period,
            SIMCONNECT_DATA_REQUEST_FLAG flags, uint origin, uint interval, uint limit) { }

        public void SetDataOnSimObject(Enum id, uint objectId, SIMCONNECT_DATA_SET_FLAG flags, object payload) { }
        public void MapClientEventToSimEvent(Enum id, string name) { }
        public void AddClientEventToNotificationGroup(Enum group, Enum id, bool maskable) { }
        public void SetNotificationGroupPriority(Enum group, uint priority) { }
        public void RemoveClientEvent(Enum group, Enum id) { }

        public void TransmitClientEvent_EX1(uint objectId, Enum id, Enum group, SIMCONNECT_EVENT_FLAG flags,
            uint data0, uint data1, uint data2, uint data3, uint data4) { }
    }
}

namespace FsCopilot.Connection
{
    using Microsoft.FlightSimulator.SimConnect;

    public sealed class SimConnectConsumer : IDisposable
    {
        /// <summary>Consumers in creation order; SimClient creates the main one first.</summary>
        public static readonly ConcurrentQueue<SimConnectConsumer> Created = new();

        private readonly Subject<SIMCONNECT_RECV_SIMOBJECT_DATA> _objects = new();
        private readonly Subject<SIMCONNECT_RECV_CLIENT_DATA> _client = new();
        private readonly Subject<SIMCONNECT_RECV_EVENT> _events = new();

        public SimConnect Sim { get; } = new();
        public IObservable<bool> Connected { get; } = new BehaviorSubject<bool>(true);
        public IObservable<string> Aircraft { get; } = new Subject<string>();
        public IObservable<SIMCONNECT_RECV_SIMOBJECT_DATA> SimObjectData => _objects;
        public IObservable<SIMCONNECT_RECV_CLIENT_DATA> SimClientData => _client;
        public IObservable<SIMCONNECT_RECV_EVENT> SimEventData => _events;

        public SimConnectConsumer(string appName) => Created.Enqueue(this);

        // Like the real pump, an exception from a subscriber does not escape to the sender.
        public void EmitClient(uint defineId, object item)
        {
            try { _client.OnNext(new() { dwDefineID = defineId, dwData = [item] }); }
            catch (Exception e) { Console.WriteLine($"  (consumer pump caught {e.GetType().Name})"); }
        }

        public void EmitObject(uint defineId, object item)
        {
            try { _objects.OnNext(new() { dwDefineID = defineId, dwData = [item] }); }
            catch (Exception e) { Console.WriteLine($"  (consumer pump caught {e.GetType().Name})"); }
        }

        public IDisposable Configure(Action<SimConnect> configure, Action<SimConnect> deconfigure)
        {
            configure(Sim);
            return Disposable.Create(() => deconfigure(Sim));
        }

        public void Dispose() { }
    }

    public sealed class SimConnectProducer : IDisposable
    {
        public static SimConnectProducer Last { get; private set; } = null!;

        private volatile bool _disposed;

        public SimConnect Sim { get; } = new();

        public SimConnectProducer(string appName) => Last = this;

        // Synchronous, and failures reach the caller: this is how "handling throws" is simulated.
        public void Post(Action<SimConnect> action)
        {
            if (!_disposed) action(Sim);
        }

        public IDisposable Configure(Action<SimConnect> configure, Action<SimConnect> deconfigure)
        {
            Post(configure);
            return Disposable.Create(() => Post(deconfigure));
        }

        public void Dispose() => _disposed = true;
    }
}

namespace FsCopilot.Network
{
    public sealed class TestNetwork : INetwork
    {
        private readonly ConcurrentDictionary<Type, object> _streams = new();
        private int _failures;

        public ConcurrentQueue<object> Sent { get; } = new();
        public int Attempts;

        public IObservable<ICollection<Peer>> Peers => Observable.Never<ICollection<Peer>>();
        public Task<ConnectionResult> Connect(string target, CancellationToken ct) => Task.FromResult(ConnectionResult.Failed);
        public void Disconnect() { }

        public void RegisterPacket<TPacket, TCodec>()
            where TPacket : notnull
            where TCodec : IPacketCodec<TPacket>, new() { }

        // Delivered on the task pool, like P2PNetwork.Stream and RelayNetwork.Stream.
        public IObservable<TPacket> Stream<TPacket>() =>
            ((Subject<TPacket>)_streams.GetOrAdd(typeof(TPacket), _ => new Subject<TPacket>()))
            .ObserveOn(TaskPoolScheduler.Default);

        public void FailNextSend() => Interlocked.Exchange(ref _failures, 1);

        public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
        {
            Interlocked.Increment(ref Attempts);
            if (Interlocked.Exchange(ref _failures, 0) == 1) throw new InvalidOperationException("Simulated SendAll failure");
            Sent.Enqueue(packet);
        }

        /// <summary>Delivers Coordinator's private Update packet, as a receiving transport would.</summary>
        public void ReceiveUpdate(string name, object value)
        {
            var (type, subject) = _streams.Single(pair => pair.Key.Name == "Update");
            var packet = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, [name, value], null)!;
            Deliver(subject, packet);
        }

        public void Receive<TPacket>(TPacket packet) => Deliver(_streams[typeof(TPacket)], packet!);

        private static void Deliver(object subject, object packet) =>
            subject.GetType().GetMethod("OnNext")!.Invoke(subject, [packet]);
    }
}
