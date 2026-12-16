# multi-cursor

Rules for working in this repo.

* `src/MultiCursor.Core` must stay platform-neutral, and everything in it is unit-tested on Linux. It holds the wire format, coordinates, keys, the arbiter and the server. Windows-only code goes in `src/MultiCursor.Daemon` or `src/MultiCursor.Installer`.
* `driver/Public.h` and `src/MultiCursor.Daemon/Backends/DriverBackend.cs` (`DriverContract`) describe the same IOCTLs and structs. Change both together.
* Safety rules that must survive every change:
  * A button pressed by a gesture is always released: use try/finally, and release on disconnect, timeout and emergency stop.
  * The pointer's arrival is verified before any button goes down.
  * Real (human) input pauses agents.
* Agents' coordinates are screenshot pixels. Only `ScreenMapping` turns them into screen pixels.
* Build: `dotnet build MultiCursor.sln -c Release`. Test: `dotnet test tests/MultiCursor.Tests`. The driver only builds on Windows with the WDK (see CI).
* Never claim something works on Windows unless it was run there; CI only compiles the Windows parts.
