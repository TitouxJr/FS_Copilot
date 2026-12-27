// Test fake, not the SimConnect SDK header. Only the names and fields wasm_module.cpp uses, with made-up values and layout.
#pragma once
#include <unordered_map>
#include "MSFS/MSFS_WindowsTypes.h"

enum
{
    SIMCONNECT_RECV_ID_SIMOBJECT_DATA = 1,
    SIMCONNECT_RECV_ID_CLIENT_DATA    = 2,

    SIMCONNECT_OBJECT_ID_USER                  = 0,
    SIMCONNECT_DATATYPE_INT32                  = 0,
    SIMCONNECT_PERIOD_SIM_FRAME                = 0,
    SIMCONNECT_DATA_REQUEST_FLAG_CHANGED       = 0,
    SIMCONNECT_CLIENT_DATA_PERIOD_ON_SET       = 0,
    SIMCONNECT_CLIENT_DATA_PERIOD_VISUAL_FRAME = 0,
    SIMCONNECT_CLIENT_DATA_SET_FLAG_DEFAULT    = 0
};

struct SIMCONNECT_RECV
{
    DWORD dwID;
};

struct SIMCONNECT_RECV_SIMOBJECT_DATA : SIMCONNECT_RECV
{
    DWORD dwRequestID;
    DWORD dwData; // first bytes of the payload
};

struct SIMCONNECT_RECV_CLIENT_DATA : SIMCONNECT_RECV_SIMOBJECT_DATA
{
};

using fsc_fake_dispatch_fn = void (*)(SIMCONNECT_RECV*, DWORD, void*);

// The callback the module gave to SimConnect_CallDispatch.
inline fsc_fake_dispatch_fn& fsc_fake_dispatch()
{
    static fsc_fake_dispatch_fn fn = nullptr;
    return fn;
}

// Sizes the module gave for its client data areas and definitions, per id. A definition is the sum of its parts.
inline std::unordered_map<DWORD, DWORD>& fsc_fake_area_sizes()
{
    static std::unordered_map<DWORD, DWORD> sizes;
    return sizes;
}

inline std::unordered_map<DWORD, DWORD>& fsc_fake_definition_sizes()
{
    static std::unordered_map<DWORD, DWORD> sizes;
    return sizes;
}

template <typename... Args> HRESULT SimConnect_Open(HANDLE* sim, Args&&...)
{
    static int opened;
    *sim = &opened;
    return 0;
}

inline HRESULT SimConnect_CallDispatch(HANDLE, fsc_fake_dispatch_fn fn, void*)
{
    fsc_fake_dispatch() = fn;
    return 0;
}

template <typename... Args> HRESULT SimConnect_Close(Args&&...) { return 0; }
template <typename... Args> HRESULT SimConnect_AddToDataDefinition(Args&&...) { return 0; }
template <typename... Args> HRESULT SimConnect_RequestDataOnSimObject(Args&&...) { return 0; }
template <typename... Args> HRESULT SimConnect_MapClientDataNameToID(Args&&...) { return 0; }
template <typename... Args> HRESULT SimConnect_CreateClientData(HANDLE, const DWORD id, const DWORD size, Args&&...)
{
    fsc_fake_area_sizes()[id] = size;
    return 0;
}
template <typename... Args> HRESULT SimConnect_AddToClientDataDefinition(HANDLE, const DWORD id, DWORD /*offset*/, const DWORD size, Args&&...)
{
    fsc_fake_definition_sizes()[id] += size;
    return 0;
}
template <typename... Args> HRESULT SimConnect_RequestClientData(Args&&...) { return 0; }
template <typename... Args> HRESULT SimConnect_SetClientData(Args&&...) { return 0; }
