# Bridge module tests

These tests run the real `FsCopilot.Bridge.Wasm/wasm_module.cpp` on a PC, with a fake simulator and a fake clock.

They cover what the module writes to the aircraft, with both frame ticks (the clock message of MSFS 2020 and `Update_StandAlone` of MSFS 2024):

1. the app goes silent while slave;
2. the user takes control back (master);
3. the aircraft becomes slave again, including late packets and late freeze reports;
4. the data stops while control messages continue;
5. the size of the sample buffers;
6. the normal flow, steady and with jitter;
7. the size of the FSC_EXE client data area.

## Build and run

From the repository root, on Linux or WSL (the tests use `fork`), with g++:

```sh
g++ -std=c++14 -O2 -Wall -Wno-c++17-extensions -IFsCopilot.Bridge.Wasm.Tests/fakes -IFsCopilot.Bridge.Wasm FsCopilot.Bridge.Wasm.Tests/tests.cpp -o FsCopilot.Bridge.Wasm.Tests/bridge-tests && ./FsCopilot.Bridge.Wasm.Tests/bridge-tests
```

The last line is `PASS <n>` (exit code 0) or `FAILED <k> of <n>` (exit code 1). Each failed check has one `FAIL:` line. Many scenarios are repeated with several stop times, and the line says how many of them failed.

## Trace

`./FsCopilot.Bridge.Wasm.Tests/bridge-tests --trace` prints what is written on each frame of a 10 s normal flow, steady then with jitter, for each tick. The numbers are exactly as sent to the simulator, or `none`. The output is always the same for the same module, so you can save it for two versions and compare them with `diff`.

## Limits

The files in `fakes/` are small stand-ins written for these tests, not the MSFS SDK. A pass does not prove that the module compiles with the SDK, or that it works in the simulator.
