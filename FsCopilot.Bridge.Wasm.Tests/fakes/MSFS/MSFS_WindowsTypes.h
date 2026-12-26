// Test fake, not the MSFS SDK header. Only the names wasm_module.cpp uses.
#pragma once
#include <cstdint>
#include <cstring> // the module uses memcpy and strncpy without including it: the real SDK headers bring them in

using DWORD   = uint32_t;
using HRESULT = int32_t;
using HANDLE  = void*;

#define CALLBACK
#define FAILED(hr) ((hr) < 0)
