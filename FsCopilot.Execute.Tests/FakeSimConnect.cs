// Stand-in for the managed SimConnect wrapper, limited to what SimClient.cs needs to compile.
// Only the client data writes are recorded, marshalled to bytes as the real wrapper does.
using System.Runtime.InteropServices;

namespace Microsoft.FlightSimulator.SimConnect;

public enum SIMCONNECT_DATATYPE
{
    INT8, INT32, INT64, FLOAT32, FLOAT64, STRING8, STRING32, STRING64, STRING128, STRING256, STRINGV
}

public enum SIMCONNECT_DATA_SET_FLAG { DEFAULT }
public enum SIMCONNECT_DATA_REQUEST_FLAG { DEFAULT, CHANGED }
public enum SIMCONNECT_PERIOD { NEVER, SIM_FRAME }
public enum SIMCONNECT_CLIENT_DATA_SET_FLAG { DEFAULT }
public enum SIMCONNECT_CLIENT_DATA_REQUEST_FLAG { DEFAULT }
public enum SIMCONNECT_CLIENT_DATA_PERIOD { SECOND, ON_SET }
public enum SIMCONNECT_CREATE_CLIENT_DATA_FLAG { DEFAULT }
public enum SIMCONNECT_EVENT_FLAG { GROUPID_IS_PRIORITY }

public class SIMCONNECT_RECV_SIMOBJECT_DATA
{
    public uint dwDefineID;
    public object[] dwData = [];
}

public sealed class SIMCONNECT_RECV_CLIENT_DATA : SIMCONNECT_RECV_SIMOBJECT_DATA;

public sealed class SIMCONNECT_RECV_EVENT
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

    private readonly Dictionary<uint, string> _clientData = [];

    public List<(string Area, byte[] Bytes)> Writes { get; } = [];

    public void MapClientDataNameToID(string name, Enum id) => _clientData[Convert.ToUInt32(id)] = name;

    public void SetClientData(Enum id, Enum defId, SIMCONNECT_CLIENT_DATA_SET_FLAG flags, uint reserved, object payload)
    {
        var area = _clientData[Convert.ToUInt32(id)];
        // The 200 ms control timer of SimClient is not under test.
        if (area == "FSC_CONTROL") return;

        var bytes = new byte[Marshal.SizeOf(payload)];
        var memory = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.StructureToPtr(payload, memory, false);
            Marshal.Copy(memory, bytes, 0, bytes.Length);
            Marshal.DestroyStructure(memory, payload.GetType());
        }
        finally { Marshal.FreeHGlobal(memory); }

        Writes.Add((area, bytes));
    }

    public void CreateClientData(Enum id, uint size, SIMCONNECT_CREATE_CLIENT_DATA_FLAG flags) { }
    public void AddToClientDataDefinition(Enum id, uint offset, uint size, float epsilon, uint datumId) { }
    public void ClearClientDataDefinition(Enum id) { }
    public void RegisterStruct<TRecv, T>(Enum id) { }
    public void RequestClientData(Enum id, Enum requestId, Enum defId, SIMCONNECT_CLIENT_DATA_PERIOD period,
        SIMCONNECT_CLIENT_DATA_REQUEST_FLAG flags, uint origin, uint interval, uint limit) { }

    public void AddToDataDefinition(Enum id, string name, string units, SIMCONNECT_DATATYPE type, float epsilon, uint datumId) { }
    public void RegisterDataDefineStruct<T>(Enum id) { }
    public void ClearDataDefinition(Enum id) { }
    public void RequestDataOnSimObject(Enum requestId, Enum defId, uint objectId, SIMCONNECT_PERIOD period,
        SIMCONNECT_DATA_REQUEST_FLAG flags, uint origin, uint interval, uint limit) { }
    public void SetDataOnSimObject(Enum id, uint objectId, SIMCONNECT_DATA_SET_FLAG flags, object payload) { }

    public void MapClientEventToSimEvent(Enum id, string name) { }
    public void AddClientEventToNotificationGroup(Enum group, Enum id, bool maskable) { }
    public void SetNotificationGroupPriority(Enum group, uint priority) { }
    public void RemoveClientEvent(Enum group, Enum id) { }
    public void TransmitClientEvent_EX1(uint objectId, Enum id, Enum group, SIMCONNECT_EVENT_FLAG flags,
        uint data0, uint data1, uint data2, uint data3, uint data4) { }
}
