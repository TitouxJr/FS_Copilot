// Test fake, not the MSFS SDK header. Only the names wasm_module.cpp uses; every call does nothing.
#pragma once

enum
{
    FsCommBusBroadcast_JS
};

template <typename... Args> void fsCommBusCall(Args&&...) {}
template <typename... Args> void fsCommBusRegister(Args&&...) {}
template <typename... Args> void fsCommBusUnregisterOneEvent(Args&&...) {}
