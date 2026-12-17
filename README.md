# Claude-Skydive

Claude works a Windows desktop live, with the seeing and thinking separate from the doing:

* **Eyes** (local, ~15 frames/s): watch the whole screen. They track exactly which areas changed and
  when they settled, and record Windows UI events (windows, dialogs, menus, focus, field values)
  as they happen.
* **Brains** (Claude, one or more): look and judge. Each look is a compressed clip, built like a
  video encoder: the still screen at low resolution, sharp close-ups of what changed, and the
  events. Brains post jobs ("door D-14 needs FD30S: set its fire rating") with the candidate
  actions.
* **Decision model** (Laya, local, no Python): picks the action for each job, or none. If it is
  unsure, or the action is destructive and it is not sure enough, the job goes back to a brain.
* **Hands** (several mice): free hands carry out jobs in parallel. Each action runs as one
  uninterrupted gesture and is checked before any button goes down.
* **Live folder** (`%LOCALAPPDATA%\ClaudeSkydive\live`): `state.md`, `events.jsonl`, `clips/`,
  `jobs/results/`. A brain can also post jobs by dropping JSON into `jobs/inbox/`.

> **Status: not yet run on Windows.** What is tested off Windows:
> * The scheduler, eyes, clip packing, job board, playbooks, direct input, local sight, recovery,
>   routines, live folder, server and the agent and brain tools, plus a benchmark: 84 tests, with
>   fake or simulated screens, apps and hands.
> * The native decision model matches the Python Laya reference on real model weights (4 parity
>   tests).
>
> Screen capture, UI events, the overlay and the driver are compiled in CI but not run. Test on a
> machine you can reboot.

## How it works

```
 Claude agent A ── claude-skydive-mcp (cursor "alpha") ─┐
 Claude agent B ── claude-skydive-mcp (cursor "beta")  ─┼─ 127.0.0.1 ── skydived ── arbiter ── backend ──> Windows input
 Claude agent C ── claude-skydive-mcp (cursor "gamma") ─┘                    │                     │
                                                                      overlay:              driver: one virtual
                                                                      one marker per        HID mouse per cursor
                                                                      cursor                (or SendInput fallback)
```

* **Driver** (`driver/`): a KMDF driver that uses Microsoft's Virtual HID Framework to create
  N separate virtual mice (default 4, up to 16). Each cursor's input comes from its own device.
  Windows and apps reading Raw Input see N distinct mice, and the daemon can tell them apart from
  your real mouse.
* **Daemon** (`skydived.exe`): one per Windows session, in the tray.
  * It owns the real input stream and draws each cursor as a coloured arrow with its agent's name.
  * The **arbiter** schedules all cursors onto Windows' input. A cursor's marker moves freely. When it acts, its whole gesture runs as one uninterrupted unit: a click, a drag, a double click, a click-then-type. Gestures from different cursors never interleave.
  * A cursor holding a button owns the stream until it lets go. It is let go for it after 30 s without activity.
  * Before any button goes down, the daemon checks the pointer actually arrived where it was sent. If not, nothing is pressed.
* **MCP server** (`claude-skydive-mcp.exe`): one per agent, and each holds one cursor. Tools:
  * `cursor_screenshot` and `cursor_zoom`
  * `cursor_move`, `cursor_click`, `cursor_drag`, `cursor_press` / `cursor_release`, `cursor_scroll`, `cursor_hover`
  * `cursor_type`, `cursor_keys`
  * `cursor_sequence`: many steps in one call
  * `cursor_status`

  Agents give coordinates as positions in their latest screenshot, and they are mapped to exact screen pixels.
* **Installer** (`claude-skydive-install.exe`): creates, removes or reconfigures the driver's device, without devcon.

### People come first

* Touch your real mouse or keyboard and every agent waits (2 s after your last input).
* **Ctrl+Alt+Shift+P** pauses or resumes all agents.
* **Ctrl+Alt+Shift+X** is the emergency stop: drops every queued action, releases every held button and pauses.
* The tray menu has the same controls.

## The decision model

[Laya](https://huggingface.co/convaiinnovations/laya) (Apache-2.0) is a 421M-parameter encoder.
It answers "which of these options?" in one forward pass, without generating text. Nothing in it
runs Python on the PC:
* **Text preparation:** the official .NET Laya port (tokenizer, question layout, calibration).
* **The model:** ONNX Runtime, at full precision, on the GPU through DirectML or on the CPU.
* **Without the ONNX files:** the pure-C# Laya engine runs the model instead. It gives the same
  answers, more slowly.

The daemon downloads the checkpoint on first start (about 843 MB). The ONNX files come from the
`laya-onnx` CI workflow; install them with `scripts\install-models.ps1 -Zip laya-onnx.zip`.

Measured on a 4-core cloud VM, per decision:

| Engine | Time | Result |
|---|---|---|
| Python | 350–420 ms | the reference |
| ONNX fp32 | 400–450 ms | identical |
| Pure C# | 550–700 ms | identical |

Decisions that become ready together share one pass: 6 took 1.5 s, about 250 ms each.

int8 is not used. It was about 3x faster, but it changed decisions with high confidence, on the CI
runner and here. If an int8 file is installed, the daemon checks it against the exact model on that
PC and ignores it if they disagree. GPU timings have not been measured.

See `tools/laya-export/README.md`.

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

Download the `claude-skydive-win-x64` artifact from the latest CI run and unzip it.

**Without the driver** (works immediately): run `skydived.exe`. It falls back to the SendInput
backend: same cursors, markers and scheduling, but all input comes from one device.

**With the driver** (separate devices). In an elevated PowerShell in the unzipped folder:

```powershell
.\install-driver.ps1 -EnableTestSigning   # first time: turns on test signing, then reboot
.\install-driver.ps1                      # trusts the test certificate, installs the device
.\claude-skydive-install.exe set-count 6     # optional: number of virtual mice (1-16)
```

The driver is test-signed, so Windows only loads it with test signing on, and that needs Secure
Boot off. Shipping it signed for normal machines needs an EV certificate and Microsoft attestation
signing. `uninstall-driver.ps1` removes it.

## Parallel clicks: hands that skip Windows' single cursor

Windows merges every mouse into one cursor before any app sees a click. In win32k, every mouse
updates the same `gpsi->ptCursor` and `gafAsyncKeyState`. Every app thread's queue also keeps
exactly one capture, one double-click memory and one button state. So, through the normal path,
hands can only take turns. Direct input goes around all of it:

1. **Straight to the window.** Each hand posts its own mouse and keyboard messages to the exact
   control under its point. Nothing goes through the shared cursor, routing or move-merging.
2. **A context inside the app.** `mchook.dll` is loaded into the app with a `WH_GETMESSAGE` hook.
   Each hand's message is preceded by a context message: which hand, where it is, what it holds.
   While that message is handled, the hook answers the app's own questions from that hand:
   * `GetCursorPos`, `GetMessagePos`
   * `GetKeyState` and `GetAsyncKeyState`, for buttons and Shift/Ctrl/Alt
   * `Get/Set/ReleaseCapture`, with one virtual capture per hand

   Hands drag different controls, or type into different fields, in the same window at the same
   time. Neither disturbs the other or your real mouse.
3. **Concurrent mode (opt-in, per job).** The hook hands the message to a worker thread that calls
   the window procedure directly, so handlers run at the same time. This only suits apps whose code
   tolerates it; others may crash.

`--input auto` (default for hands) uses direct input where the target allows it. It falls back to
the shared cursor on title bars and frames, in 32-bit apps, and in apps running as administrator
when the daemon is not. Jobs can set `input: direct | concurrent | real`.

Tested off Windows against a simulated app that follows the same rules: two hands drag two
sliders in one window at once, and two hands type into two fields at once. The DLL itself only
runs on Windows; it is compiled in CI.

## Local sight, recovery, routines

**Local sight.** The hands read the screen themselves:
* text, through Windows' built-in OCR
* remembered images (an icon or button a brain marked once), by template matching

Steps can aim at them (`target_text`, `target_image`, `focus_text`) instead of coordinates; the
target is found when the step runs. Conditions can wait until text or an image is `seen` or `gone`.
That covers canvases with no UI events, such as Revit's view. `read_text` returns an area's text as
text, which is far cheaper for a brain than an image. Text is read again only after the eyes saw
that area change.

**Recovery.** When a playbook's expectation fails, the PC tries to deal with it before giving up:
* It reads the dialog that appeared: title, text and buttons.
* The decision model chooses: accept, dismiss, wait or retry. Accept and dismiss click the
  dialog's own button when it was read, otherwise Enter or Escape.
* "ask", an unsure decision, or an accept on a message about deleting or replacing goes back to
  the brain.
* At most two recoveries per playbook.
* `watch_dialogs` reacts to any new window straight away, for a hand working alone.

**Routines.** A playbook option with `save_as` is kept when it succeeds, including its
`{{placeholders}}`. Later a brain uses it as `routine` with `args`: no playbook to write, no turns.
Routines persist in `live/routines/` with use and success counts.

**Learning log.** `live/learning/decisions.jsonl` records every decision the model made and how the
job ended. `tools/laya-export/learning_to_rows.py` turns it into training rows, so the model can be
fine-tuned on this PC's own work offline.

## Speed: few brain turns

Claude takes a few seconds per turn, and nothing here can change that. So the design is about needing
as few turns as possible:

* **Playbooks.** A job's action can be a short plan: do, wait for what should happen, branch on what
  does happen, let the decision model choose a branch, or hand back (`ask`) when something is
  unexpected. It runs locally at screen speed.
* **Pre-posted jobs.** A job with `when` waits for its situation (a dialog, a value) and fires the
  moment it appears.
* **Parallel hands.** Independent jobs run at once. A `lane` keeps one window's jobs in order.
* **Several brains.** Each brain posts its own jobs, and its looks report only those.
* **Cheap looks.** No image when nothing changed since your last look.

Benchmark on a simulated desktop (`BenchmarkTests`). Task: change Width to 926 in 6 dialogs. Each
dialog opens 200 ms after its button is clicked and closes 100 ms after OK. A brain turn is counted
as 3 s.

| Approach | Brain turns | Local time | Total |
|---|---|---|---|
| One action per turn (classic computer use) | 30 | 2.6 s | ~93 s |
| Playbooks + 4 hands | 3 | 1.0 s | ~10 s (9.3x) |

A playbook noticed its dialog opening within one frame. A pre-posted job opened, filled and closed a
dialog 610 ms after being posted, of which 250 ms was the dialog's own delay. These are simulated
apps; the real numbers come from running it on Windows.

## Brain tools (MCP)

* `look(until?, timeout_ms?, budget_tokens?, image?)`: the clip since your last look (text only if nothing changed), plus events and your finished jobs.
* `post_jobs(jobs)`: returns at once. Each job has:
  * a judgment and options, where each option is `steps` or a `playbook`
  * `when`, `after`, `lane`, `expect`, `destructive` and `direct`, as needed
* `jobs()`, `cancel_jobs(ids)`.
* The direct cursor tools (`cursor_*`) still work. A brain only takes a cursor slot if it uses them.

## Connect agents

Each agent launches its own `claude-skydive-mcp.exe` with a different name.

Claude Code:

```powershell
claude mcp add cursor -e CLAUDE_SKYDIVE_NAME=alpha -- C:\tools\claude-skydive\claude-skydive-mcp.exe
```

Claude Desktop (`claude_desktop_config.json`):

```json
{ "mcpServers": { "cursor": { "command": "C:\\tools\\claude-skydive\\claude-skydive-mcp.exe", "env": { "CLAUDE_SKYDIVE_NAME": "alpha" } } } }
```

Optional `CLAUDE_SKYDIVE_COLOR` (e.g. `#3E63DD`). Start `skydived.exe` before the agents.

## Daemon options

```
skydived.exe [--backend auto|driver|sendinput] [--cursors N] [--hide-markers-in-screenshots]
                 [--hands N] [--fps N] [--live-dir DIR] [--laya DIR] [--no-laya] [--no-live]
                 [--input auto|direct|concurrent|real] [--gestures] [--voice]
```

* `--cursors` sets the cursor count for the SendInput backend; the driver backend uses the driver's count.
* `--hide-markers-in-screenshots` keeps the markers visible to you but out of agents' screenshots.
* `--voice` turns on voice dictation: hold right Ctrl, talk, let go (see below).

Files are in `%LOCALAPPDATA%\ClaudeSkydive`:
* `daemon.json`: the port and a per-run secret.
* `daemon.log`: the log.

## Build and test

```
dotnet build ClaudeSkydive.sln -c Release      # any OS (the Windows projects build with EnableWindowsTargeting)
dotnet test tests/ClaudeSkydive.Tests          # any OS
dotnet test tests/ClaudeSkydive.Voice.Tests    # any OS (a stand-in speech service runs on localhost)
msbuild driver\ClaudeSkydiveVhf.vcxproj /p:Configuration=Release /p:Platform=x64   # Windows + WDK
```

## Known limits

* Windows has one keyboard focus and one foreground window. `cursor_type` and `cursor_keys` take a focus point so the click and the typing happen together.
* An application that runs one command at a time (Revit, AutoCAD) still runs one command at a time. Two agents in one Revit take turns between gestures, and one agent's half-finished command is another agent's context.
* Input into an elevated window needs the daemon to run elevated too (Windows UIPI).

## First run on a new PC: the self test

```
skydived --selftest
```

It opens a small test window and, in about 20 seconds, checks the things that only Windows can show:
the hook DLL loads, two hands drag two sliders in the same window at the same time, two hands type
into two fields at the same time, a real-cursor click lands, text reading (OCR) and image matching
work, the accessibility layer presses a button and sets a field, and the screen grabber keeps up. Leave the mouse alone while it runs. It prints PASS/FAIL per
check and saves the result to `selftest.txt` next to the daemon's other files.

## The accessibility layer (a dependency, not the main path)

The mice and the direct input path do the work. Underneath them sits the apps' own accessibility
layer (Windows UI Automation), used for what it is good at:

- **Reading controls as text**: `ui_tree`, `ui_find`, `ui_at` give exact names, values and states
  (ticked, selected, open, disabled) with no image and no OCR. `look` also reports which control has
  keyboard focus.
- **Acting with no pointer**: a step with action `ui` (or the `ui_do` tool) presses a button, ticks a
  box, picks an item, opens a node, or sets a field's text or a slider's number through the app itself.
  It needs no pointer, no focus and no turn, so any number of hands can do it at once. Pauses and the
  emergency-stop hotkey still stop it.
- **Aiming**: any click, hover, scroll, type or keys step can name a control with `element` instead
  of x/y or text. The PC takes its exact bounds when the step runs.
- **Fallback**: on the `auto` route, a window that refuses direct input (elevated, 32-bit) gets the
  click or typing through accessibility before falling back to the shared real cursor.
- **Waiting on controls**: a `control` condition waits until a control, asked of the app, is in a
  state: enabled, holding a value (`value_equals` / `value_contains`), ticked, selected, open, or gone.
  It works in `look`'s `until`, playbook waits, `when` and `expect`.
- **Whole forms at once**: a sequence (or job option) with `parallel: true` runs all its ui steps at
  the same time. A wrong name fails only that field, and the reply says which one.
- **Recovery**: dialogs are read from the app's own description (exact message, exact buttons), and the
  chosen button is pressed through the app with no pointer or focus. OCR is used only when the app
  describes nothing.

Apps that draw their own content (CAD canvases, game views) describe little or nothing there. The mice
work there as before. Turn the layer off with `--no-access`; force it for hands with `--input access`.

## Several brains as a team

One Claude leads, others help, and the hands are shared between them.

- **Lead**: `team_plan` splits the work into areas: a part of the screen, a window, a lane, or a list
  of items (levels, rooms, sheets). It writes a ready-made brief per helper. Start one helper agent per
  brief, all at once, from the same Claude session (no extra setup). Separate Claude windows can join
  too.
- **Helpers** pass their own `brain` name on every call. Each one `team_claim`s an area, looks at only
  that area (`look` with `area`), posts jobs, and finishes with `team_done` (done, or blocked with why).
  Then it takes the next open area until none are left.
- **No treading on each other**: a job that touches an area another brain has is refused, with the
  reason, and the poster leaves a `team_note` instead. Jobs inside your own area run one at a time in
  its lane.
- **Notes**: notes go to everyone, to a named brain, or to whoever has an area. They appear in that
  brain's next look.
- **Fair hands**: between jobs of equal priority, hands go first to the brain using the fewest right
  now, then to the one served longest ago, so one busy brain cannot starve the rest. `priority` (10 =
  urgent) jumps the queue.
- **Dropouts**: a helper that goes quiet for 3 minutes loses its area, and it opens again for others.

## macOS

The same system runs on a Mac (macOS 13+; ScreenCaptureKit captures on 14+). The brains, job board,
Laya, teams, playbooks, routines and Claude tools are shared code (`ClaudeSkydive.Host`). Only the
parts that touch the screen differ:

- **Eyes:** ScreenCaptureKit for frames, screenshots and clips; Apple's Vision for reading text.
- **Hands:**
  - The real cursor through CoreGraphics, taking turns like on Windows.
  - Events straight into each app (`CGEventPostToPid`): no shared cursor, and different apps at once.
  - Inside one app, hands take turns gesture by gesture, and a drag is never interrupted.
- **Accessibility (AX):** the main way to have many hands in one window at once: buttons, fields,
  sliders, boxes, rows and menus. It also reads every app's controls as text.
- **Decision model:** the same Laya, on Apple's Neural Engine or GPU through Core ML.
- **Markers and hotkeys:** a coloured marker per cursor. ctrl+option+shift+P pauses and
  ctrl+option+shift+X stops everything. A person using the mouse or keyboard pauses agents.

Install from the CI artifact `claude-skydive-mac-arm64`: unpack it and run `./install-mac.sh`. Then
start `skydived` and give it Accessibility, Screen Recording and Input Monitoring when macOS asks.
`skydived --selftest` checks it all and says plainly what passed. The virtual mouse
driver exists for both: `driver/` (Windows) and `driver/mac` (DriverKit, see `docs/mac-driver.md`
for signing). Without it, Mac hands are CoreGraphics events.
See `docs/mac-parallel.md` for how far same-window parallel clicks can go on a Mac, and why.

## The NVIDIA layer (optional, off by default)

NVIDIA's hosted vision models do the jobs that the PC's own sight does badly. Nothing is sent unless
there is a key AND screen sharing is on, because screens may show client work.

Put `nvidia.json` next to `daemon.json` (Windows: `%LOCALAPPDATA%\ClaudeSkydive`, macOS:
`~/.local/share/ClaudeSkydive`), or set `NVIDIA_API_KEY`:

```json
{ "api_key": "nvapi-...", "share_screen": true }
```

With it on:

- **Screen changes in words:** settled changes are described as `digest` events while the brain
  thinks. A look skips the image when a digest already covers what changed (`image: always` still
  gets the picture). This saves image tokens and the brain's reading time.
- **Finding by description:** steps can aim at `target_looks: "the door tag nearest grid C4"`, and
  `seen` / `gone` conditions take `looks` too.
- **Checks in words:** a `looks` condition (`"the door now shows FD30S"`) for `expect`, `when` and waits.
- **Hard reading:** when the PC's own OCR cannot find the words asked for, NVIDIA's OCR reads the area.

Requests stay under the free tier's limit of about 40 a minute. Which model does which job was
measured, not guessed: see `docs/nvidia-models.md`. Re-measure on your own key with
`tools/nvidia-probe`.

## Speed

`docs/benchmark.md` has the latest run of `tools/benchmark`: whole jobs timed end to end on the
simulated desktop, and every part on its own (clicks, accessibility, eyes, image matching, Laya, the
NVIDIA models). On 8 apps it measured 13x faster than one-action-per-turn computer use, with 3 brain
turns instead of 40 and a twelfth of the image tokens. The brain's own turns are the one estimated
number; everything else is measured.

## Webcam gestures, across devices

A webcam on one machine (your Mac) can control another (the office PC running Revit). Your knuckles
move the pointer, a pinch clicks or drags, and two fingers scroll. An open palm pauses the agents and
a fist stops them. Pointing at something and holding still shows Claude exactly what you mean. A laser pointer mode
(rock sign) turns your fingertip into a red dot with a fading trail, and a pinch draws ink.

Hand tracking (MediaPipe's models on ONNX Runtime) runs on the camera machine. Only gestures cross
the network, encrypted with a pairing code. See `docs/gestures.md`.

## Voice dictation

Hold a key (right Ctrl on Windows, fn on a Mac), talk, let go: what you said is typed where you are, like
Wispr Flow. A small caption shows the words while you talk. NVIDIA's free hosted speech models do the listening
with your NVIDIA key: live streaming (nemotron-asr-streaming) when your network allows it, and short uploads every
half second (parakeet-ctc-1.1b) when it does not. "New line", "new paragraph" and "scratch that" work. Start with
"Claude, ..." and it goes to the agents as an instruction instead ("Claude, tag these doors" - with a close-up of where
your mouse is), and Claude can answer in the caption. Tap the key twice for hands-free. `skydived --voice-check` shows
which way of reaching NVIDIA works on a machine. You can also talk on the Mac and have it typed, or heard, on the office
PC. See `docs/voice.md`.
