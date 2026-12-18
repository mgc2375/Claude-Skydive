# Claude-Skydive

Rules for working in this repo.

* `src/ClaudeSkydive.Core` must stay platform-neutral, and everything in it is unit-tested on Linux. It holds the wire format, coordinates, keys, the arbiter and the server. Windows-only code goes in `src/ClaudeSkydive.Daemon` or `src/ClaudeSkydive.Installer`.
* `driver/Public.h` and `src/ClaudeSkydive.Daemon/Backends/DriverBackend.cs` (`DriverContract`) describe the same IOCTLs and structs. Change both together.
* Safety rules that must survive every change:
  * A button pressed by a gesture is always released: use try/finally, and release on disconnect, timeout and emergency stop.
  * The pointer's arrival is verified before any button goes down.
  * Real (human) input pauses agents.
* Agents' coordinates are screenshot pixels. Only `ScreenMapping` turns them into screen pixels.
* Build: `dotnet build ClaudeSkydive.sln -c Release`. Test: `dotnet test tests/ClaudeSkydive.Tests`. The driver only builds on Windows with the WDK (see CI).
* Never claim something works on Windows unless it was run there; CI only compiles the Windows parts.
* The live pipeline is in `src/ClaudeSkydive.Core/Perception` and `src/ClaudeSkydive.Core/Board`:
  * eyes: `PerceptionHub`, `ChangeTracker`, `ClipPlanner`
  * the job board: `BoardScheduler`
  * the folder: `LiveFolder`
  * the API: `LiveApi`

  All of it is testable here. `src/ClaudeSkydive.Decide` is the Laya decider (.NET 10).
  `src/ClaudeSkydive.Uia` holds the UI Automation events.
* There is no Python in this repository: keep it that way. Offline model work is C# too (`tools/laya-export`). If the checkpoint or
  the prompt the board sends changes, run the parity tests with `LAYA_CHECKPOINT` (and `LAYA_ONNX_DIR`) set.
  `tests/ClaudeSkydive.Decide.Tests/laya-golden.json` holds the original PyTorch model's answers, so replacing it (`laya-export golden`)
  leaves only our own engine to compare with.
* A decision below the policy thresholds never acts: it goes back to a brain (`NeedsBrain`). Destructive options need the higher threshold.
* Direct input:
  * `native/mchook/mchook.c` and `src/ClaudeSkydive.Core/Direct/DirectInput.cs` share one protocol:
    * the registered `ClaudeSkydive.Context.v1` message
    * its wParam bits: hand 0-5, buttons 8-15, modifiers 16-23, concurrent 24, forget 25
    * lParam = x | y << 32

    Change both together, and keep `FakeApp` in the tests following the DLL's rules.
  * The hook must never change real input: with no hand active, every replaced function calls the real one.
  * It must restore every import it patched when it unloads.
* Accessibility layer (a dependency under the mice, not a replacement for them):
  * `src/ClaudeSkydive.Core/Access` (platform-neutral: `IAccessibility`, `AccessInput`, `UiGesture`) and
    `src/ClaudeSkydive.Uia/WindowsAccessibility.cs` (UI Automation). `FakeAccess` in the tests follows the same rules.
  * Ui actions never touch the pointer or keyboard, but they must still wait while the arbiter is paused.
  * A control that cannot do what was asked throws `NotAccessibleException` and does nothing; only the `auto` route
    may then fall back, to the real pointer.
  * Password values are never read ("(hidden)").
* Teams (`src/ClaudeSkydive.Core/Board/Team.cs`): a brain's job must never touch an area another brain has claimed
  (`TeamBoard.Admit`, checked in `BoardScheduler.Post`). Helper agents share one MCP connection, so anything per brain
  (looks, coordinates) is keyed by brain name (`CursorSession.ForBrain`, `LiveServices.Looks`), never by connection.
* Platforms: `src/ClaudeSkydive.Host` is the shared daemon inside (live pipeline, frame loop, log) behind `IPlatform`.
  `src/ClaudeSkydive.Daemon` is Windows, and `src/ClaudeSkydive.Mac` with `native/mac/skydive_mac.m` (libskydive.dylib) is macOS.
  `skydive_mac.h` is the contract between the helper and `Native/Sd.cs`, so change both together. Mac screen units are points.
  Every event the Mac daemon posts carries `Sd.Marker`, so the event tap can tell agents from people: keep it that way.
* Direct routes (`IDirectRoute`): `DirectInput` (Windows, mchook) and `PidInput` (macOS, per-app events, one hand per app at
  a time, a held button keeps the app's turn). A route that cannot reach a target throws `NotDirectException`.
* NVIDIA layer (`src/ClaudeSkydive.Core/Remote`): nothing is sent unless there is a key AND `share_screen` is true. Keep it
  that way. A failed remote answer is "not found" or "not yet", never a guess. Model defaults come from measurements
  (`docs/nvidia-models.md`, `tools/nvidia-probe`): change them only with a new measurement.
* macOS driver (`driver/mac`): `Shared/SkydiveHIDShared.h` mirrors `driver/Public.h` (same report, vendor, products):
  change them together. The daemon tells people's mice from ours by vendor id `0xF00D`: keep it unique to our devices.
* Gestures (`src/ClaudeSkydive.Gestures`, receiver in `src/ClaudeSkydive.Host/GestureReceiver.cs`):
  - Camera frames never leave the camera machine; only gesture events cross the link.
  - The link stays authenticated and encrypted, and a wrong code, a tampered or a replayed frame must end the connection.
  - Losing the hand must release any held button.
  - Person-mode cursors (`Arbiter.AcquirePerson`) bypass the pauses a person causes; nothing else may.
* Voice (`src/ClaudeSkydive.Voice`, hosts in `src/ClaudeSkydive.Host/VoiceHost.cs`, Windows `Daemon/Voice`, Mac `MacVoice.cs`):
  - Audio leaves the machine only while the talk key is held, only with `--voice` and a key, and only to NVIDIA.
  - The talk key is watched, never swallowed; a tap or a shortcut (another key while held) types nothing.
  - A failed live stream is finished by the fallback from its own copy of the audio: no words are lost or guessed.
  - Model ids come from measurements (`docs/voice.md`): change them only with a new measurement.
  - `said` events come only from the person's talk key (here, or over the paired link): nothing else may post them,
    since agents treat them as the person's instructions.
