# P2 and P3 bug backlog

P0 and P1 bugs are tracked in the [issues](https://github.com/TitouxJr/FS_Copilot/issues). This file keeps the others.

Based on version 1.2.1 (`7b85a16`). Meaning of the "Status" column:

- **Measured**: reproduced outside the simulator.
- **Read**: confirmed by reading the code.
- **To check**: suspected, not confirmed yet.

## P2: limited impact or risk

| ID | Problem | Where | Status |
|---|---|---|---|
| BUG-36 | Each synchronized variable uses at least one thread (300 subscriptions: 300 threads). To be measured in flight with a large profile. | `Coordinator.cs`, `SimClient.cs`, `P2PNetwork.cs`, `RelayNetwork.cs` | Measured |
| BUG-37 | Errors returned by SimConnect are never read (`OnRecvException`), so a write refused by the simulator does not appear in the log. | `SimConnectProducer.cs`, `SimConnectConsumer.cs` | Read |
| BUG-28 | `--dev` mode: detailed logs are never written (minimum level is `Debug`), and the simulated latency has no effect because data is sent before the delay. | `Program.cs`, `DevelopViewModel.cs` | Read |
| BUG-30 | Two rules reading the same variable with different units both get the first unit. | `SimClient.cs` | Read |
| BUG-19 | `Skip` and the `ignore` list are changed by several threads without a lock: an echo can get through, or a button press can be lost. | `Skip.cs`, `Coordinator.cs` | Read |
| BUG-21 | Setup: a failed copy is only written to the log. Offline, the profile download retries forever. | `Installer.cs`, `Updater.cs` | Read |
| BUG-24 | A JavaScript engine is created for each evaluation. A `K:` event with a single-letter name causes an error. | `Definitions.cs` | Read |
| BUG-25 | WASM module: longitude is interpolated the wrong way across the 180th meridian, and a `NaN` variable is sent on every frame. | `interpolators.h`, `var_watcher.h` | Read |
| BUG-29 | HTML screens: key presses are ignored in input fields, and SVG elements are not tracked. | `events.js` | Read |
| BUG-40 | `L:` variables are read as 32-bit floats and formatted with about 8 digits, so large whole numbers lose precision. An `L:` rule carrying the right-click flag sends `0x7FFFFFD0` instead of `0x80000000`. | `SimClient.cs`, `Definitions.cs` | Measured |
| BUG-41 | In `master:` rules and `>K:#` events, an expression that sends several events is merged into a single one. | `Definitions.cs` | Read |
| BUG-39 | A very small value is written in scientific notation (`1E-05`) in RPN commands. It is not known whether the simulator accepts it. | `Definitions.cs` | To check |
| BUG-04 | 12 bytes are read past the end of the received SimConnect data, with no known visible effect. **Do not change these structures**: they are part of the network signature. | `Physics.cs`, `Surfaces.cs` | Read |
| BUG-14 | WASM module: the length and the end of received strings are not checked. The app always sends terminated strings. | `wasm_module.cpp` | Read |
| BUG-15 | 24 trimming warnings. Official versions are published with this setting: it is a risk, not an observed failure. | `Codecs.cs`, `SimConnectExtensions.cs`, `ViewLocator.cs` | Read |

## P3: rare cases and maintenance

| ID | Problem | Where | Status |
|---|---|---|---|
| BUG-16 | `--dev` mode: stopping a recording does not stop the SimConnect stream. | `SimClient.cs` | Read |
| BUG-17 | Shutdown: background tasks are not awaited and services are not released. | `SimConnectConsumer.cs`, `SimConnectProducer.cs`, `App.axaml.cs` | Read |
| BUG-20 | Relay: control messages are not returned to the LiteNetLib pool. | `RelayNetwork.cs` | Read |
| BUG-22 | A version mismatch on the direct link is shown as a simple failure if the relay fails next. | `HybridNetwork.cs` | Read |
| BUG-26 | Server: some waits are not cancelled on shutdown. | `StatsWebSocketEndpoint.cs` | Read |
| BUG-27 | The player is released while the connection sound is playing. | `UiSounds.cs` | To check |
| BUG-31 | `BoolOrNull` returns `null` instead of `false`. Not used today. | `JsonExtensions.cs` | Read |
| BUG-32 | `QualityToBrush` returns a color instead of a boolean when the value is missing. | `ValueConverters.cs` | Read |
| BUG-33 | After a quick aircraft change, a late response can show the profile update alert of the previous aircraft. | `MainViewModel.cs` | Read |
| BUG-34 | The decoder accepts a date type that the encoder never sends. | `Coordinator.cs` | Read |
| BUG-35 | WASM module: the aircraft is not unfrozen when the module unloads, and the last byte of `FSC_READY` is not initialized. | `wasm_module.cpp` | Read |
| BUG-38 | YamlDotNet 16.3.0 has a known vulnerability (GHSA-r5w3-c3gf-w53h), but the app does not use the affected function. | `FsCopilot.csproj` | Read |
