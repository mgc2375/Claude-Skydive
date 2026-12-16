# multi-cursor

Several independent mouse cursors on one Windows desktop, so several Claude agents can work
live at the same time. Each one sees the screen, moves its own cursor and clicks, drags and types.

> **Status: v0.1, not yet run on Windows.** The scheduler, server and agent tools are tested off
> Windows with a fake input backend (41 tests). The driver is compiled in CI. The daemon, overlay
> and driver have not been run on a real machine yet. Test on a machine you can reboot.

## How it works

```
 Claude agent A ── multicursor-mcp (cursor "alpha") ─┐
 Claude agent B ── multicursor-mcp (cursor "beta")  ─┼─ 127.0.0.1 ── multicursord ── arbiter ── backend ──> Windows input
 Claude agent C ── multicursor-mcp (cursor "gamma") ─┘                    │                     │
                                                                      overlay:              driver: one virtual
                                                                      one marker per        HID mouse per cursor
                                                                      cursor                (or SendInput fallback)
```

* **Driver** (`driver/`): a KMDF driver that uses Microsoft's Virtual HID Framework to create
  N separate virtual mice (default 4, up to 16). Each cursor's input comes from its own device.
  Windows and apps reading Raw Input see N distinct mice, and the daemon can tell them apart from
  your real mouse.
* **Daemon** (`multicursord.exe`): one per Windows session, in the tray.
  * It owns the real input stream and draws each cursor as a coloured arrow with its agent's name.
  * The **arbiter** schedules all cursors onto Windows' input. A cursor's marker moves freely. When it acts, its whole gesture runs as one uninterrupted unit: a click, a drag, a double click, a click-then-type. Gestures from different cursors never interleave.
  * A cursor holding a button owns the stream until it lets go. It is let go for it after 30 s without activity.
  * Before any button goes down, the daemon checks the pointer actually arrived where it was sent. If not, nothing is pressed.
* **MCP server** (`multicursor-mcp.exe`): one per agent, and each holds one cursor. Tools:
  * `cursor_screenshot` and `cursor_zoom`
  * `cursor_move`, `cursor_click`, `cursor_drag`, `cursor_press` / `cursor_release`, `cursor_scroll`, `cursor_hover`
  * `cursor_type`, `cursor_keys`
  * `cursor_sequence`: many steps in one call
  * `cursor_status`

  Agents give coordinates as positions in their latest screenshot, and they are mapped to exact screen pixels.
* **Installer** (`multicursor-install.exe`): creates, removes or reconfigures the driver's device, without devcon.

### People come first

* Touch your real mouse or keyboard and every agent waits (2 s after your last input).
* **Ctrl+Alt+Shift+P** pauses or resumes all agents.
* **Ctrl+Alt+Shift+X** is the emergency stop: drops every queued action, releases every held button and pauses.
* The tray menu has the same controls.

## Speed

Most of an agent's time goes on model round trips, not input. So:
* **`cursor_sequence`** runs a list of steps in one call and returns a screenshot at the end. The steps can be click, double click, drag, type, keys, scroll, hover, move or wait. "Click field, type, tab, type, enter" is one round trip instead of six. By default the whole list runs with no other agent's input in between; `atomic: false` lets other agents take turns between steps.
* Every action takes `screenshot_after`, which saves a separate screenshot call.

Input timing:
* 1 ms Windows timer resolution while the daemon runs. By default Windows rounds short sleeps up to about 15.6 ms.
* A click is a 12 ms hold plus 15 ms settle.
* Drags send at most 24 intermediate moves per segment, 3 ms apart.
* The driver backend spins for the pointer's arrival instead of sleeping.

Screenshots:
* One GDI StretchBlt straight to the final size, then one encode.
* JPEG quality 90 by default, which is several times faster to encode and send than PNG. `format: png` is lossless when tiny text matters; `cursor_zoom` always uses PNG.
* Identical captures asked for within 40 ms are shared between agents.

## Install

Download the `multi-cursor-win-x64` artifact from the latest CI run and unzip it.

**Without the driver** (works immediately): run `multicursord.exe`. It falls back to the SendInput
backend: same cursors, markers and scheduling, but all input comes from one device.

**With the driver** (separate devices). In an elevated PowerShell in the unzipped folder:

```powershell
.\install-driver.ps1 -EnableTestSigning   # first time: turns on test signing, then reboot
.\install-driver.ps1                      # trusts the test certificate, installs the device
.\multicursor-install.exe set-count 6     # optional: number of virtual mice (1-16)
```

The driver is test-signed, so Windows only loads it with test signing on, and that needs Secure
Boot off. Shipping it signed for normal machines needs an EV certificate and Microsoft attestation
signing. `uninstall-driver.ps1` removes it.

## Connect agents

Each agent launches its own `multicursor-mcp.exe` with a different name.

Claude Code:

```powershell
claude mcp add cursor -e MULTI_CURSOR_NAME=alpha -- C:\tools\multi-cursor\multicursor-mcp.exe
```

Claude Desktop (`claude_desktop_config.json`):

```json
{ "mcpServers": { "cursor": { "command": "C:\\tools\\multi-cursor\\multicursor-mcp.exe", "env": { "MULTI_CURSOR_NAME": "alpha" } } } }
```

Optional `MULTI_CURSOR_COLOR` (e.g. `#3E63DD`). Start `multicursord.exe` before the agents.

## Daemon options

```
multicursord.exe [--backend auto|driver|sendinput] [--cursors N] [--hide-markers-in-screenshots]
```

* `--cursors` sets the cursor count for the SendInput backend; the driver backend uses the driver's count.
* `--hide-markers-in-screenshots` keeps the markers visible to you but out of agents' screenshots.

Files are in `%LOCALAPPDATA%\MultiCursor`:
* `daemon.json`: the port and a per-run secret.
* `daemon.log`: the log.

## Build and test

```
dotnet build MultiCursor.sln -c Release      # any OS (the Windows projects build with EnableWindowsTargeting)
dotnet test tests/MultiCursor.Tests          # any OS
msbuild driver\MultiCursorVhf.vcxproj /p:Configuration=Release /p:Platform=x64   # Windows + WDK
```

## Known limits

* Windows has one keyboard focus and one foreground window. `cursor_type` and `cursor_keys` take a focus point so the click and the typing happen together.
* An application that runs one command at a time (Revit, AutoCAD) still runs one command at a time. Two agents in one Revit take turns between gestures, and one agent's half-finished command is another agent's context.
* Input into an elevated window needs the daemon to run elevated too (Windows UIPI).
