// Stand-in for the managed SimConnect wrapper, limited to what the SimClient setters call.
// The real wrapper sizes a payload from the boxed value and never converts it to the registered type,
// so the payload is recorded exactly as it was received.
namespace Microsoft.FlightSimulator.SimConnect;

public enum SIMCONNECT_DATATYPE
{
    INT8, INT32, INT64, FLOAT32, FLOAT64, STRING8, STRING32, STRING64, STRING128, STRING256, STRINGV
}

public enum SIMCONNECT_DATA_SET_FLAG { DEFAULT }

public enum SIMCONNECT_EVENT_FLAG { GROUPID_IS_PRIORITY }

public sealed class SimConnect
{
    public const uint SIMCONNECT_UNUSED = uint.MaxValue;
    public const uint SIMCONNECT_OBJECT_ID_USER = 0;

    private readonly Dictionary<uint, (string Name, SIMCONNECT_DATATYPE Type)> _definitions = [];
    private readonly Dictionary<uint, string> _events = [];

    public List<(string Name, SIMCONNECT_DATATYPE Defined, object Payload)> Writes { get; } = [];
    public List<(string Name, uint[] Data)> Events { get; } = [];

    // The only call that tells the simulator which type to expect.
    public void AddToDataDefinition(Enum id, string name, string units, SIMCONNECT_DATATYPE type, float epsilon, uint datumId) =>
        _definitions[Convert.ToUInt32(id)] = ($"{name}, {units}", type);

    // The real wrapper only uses this type to read received data, never to write.
    public void RegisterDataDefineStruct<T>(Enum id) { }

    public void SetDataOnSimObject(Enum id, uint objectId, SIMCONNECT_DATA_SET_FLAG flags, object payload)
    {
        var (name, type) = _definitions[Convert.ToUInt32(id)];
        Writes.Add((name, type, payload));
    }

    public void MapClientEventToSimEvent(Enum id, string name) => _events[Convert.ToUInt32(id)] = name;

    public void TransmitClientEvent_EX1(uint objectId, Enum id, Enum group, SIMCONNECT_EVENT_FLAG flags,
        uint data0, uint data1, uint data2, uint data3, uint data4) =>
        Events.Add((_events[Convert.ToUInt32(id)], [data0, data1, data2, data3, data4]));
}
