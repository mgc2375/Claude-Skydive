# Holo mode: the live Revit model as a hologram

In the glasses, Window mode shows the office PC through GoToMyPC. Switch to **Holo** and the model in
Revit's active 3D view is sent over and appears in the room as a hologram. You turn it, scale it,
slice it and pick things in it with your hands. Edits made in Revit show up in it moments later. Pick
an element and it is selected in Revit too, by its element id, so Claude knows exactly what you mean.
Switch back and the window returns.

```
Office PC                                                                  Mac
Revit add-in ──127.0.0.1:7316── skydived ══ encrypted link (relay) ══ skydived --gestures-send --gaze ──127.0.0.1:7314── rokid-spatial
(export, changes, selection)    (HoloBridge)                          (HoloBridge, hand gestures)                         (renders, picks)
```

Every hop passes the same JSON messages unchanged. The office hop is the existing gesture link (AES-256-GCM,
pairing code), which already runs both ways. The two loopback hops never leave their machine.

## Using it

1. **Office PC:** install the Revit add-in (see the Install section below). Run `skydived --gestures` as
   usual; holo needs nothing more on the PC side. Open a 3D view in Revit.
2. **Mac:** run `skydived --gestures-send <relay> --code <code> --gaze` and rokid-spatial, then press
   Start.
3. **Switch** window ↔ holo in any of three ways:
   * **⌃⌥H**
   * the **Holo (Revit model)** button in rokid-spatial's settings
   * **both hands showing two fingers, held for a second**

   The model appears a metre in front of you, about 45 cm across, and builds up as it streams in.
   ⌃⌥R puts it back in front of you, and **Reset** in the settings window does too.

| in holo | does |
|---|---|
| look at an element | it lights up |
| quick pinch | picks it: selected in Revit, and the brains are told "the user picked Door Single-Flush (element 123)" |
| pinch and move one hand | turns the model (turntable and tilt) |
| pinch with both hands, pull apart / together | scales it |
| pinch with both hands, turn like a wheel | spins it |
| pinch with both hands, move together | slides it |
| index + middle finger up, raise / lower | the section plane cuts down through the floors (it glows where it cuts) |
| open palm / fist, held | still pause / stop the agents on the PC |

In holo your hands work the model on the Mac, so they never move the PC's mouse. Choose **Materials**
for Revit's colours or **Hologram** for a single glowing hue.

## Messages

Each message is one JSON object, no bigger than 48 KB serialized; the link and the relay cap frames at
64 KB. Messages on the loopback hops are newline-delimited.

### Mac → PC

| message | meaning |
|---|---|
| `{"t":"holo","on":true,"max_tris":2000000}` | Holo is on: export the active 3D view now, then stream changes |
| `{"t":"holo","on":false}` | Holo is off: stop streaming |
| `{"t":"holo-select","ids":[123,456]}` | select these elements in Revit (`[]` clears the selection) |

### PC → Mac

| message | meaning |
|---|---|
| `{"t":"holo-begin","rev":1,"doc":"Tower A","view":"{3D}","origin":[x,y,z],"bbox":[x0,y0,z0,x1,y1,z1],"elements":812}` | a full export starts; drop everything held |
| `{"t":"holo-mesh","rev":1,"id":123,"rgba":[r,g,b,a],"v":"<b64>","i":"<b64>"}` | one piece of element 123's geometry |
| `{"t":"holo-meta","rev":1,"id":123,"cat":"Doors","name":"Single-Flush 0915 x 2134mm","level":"Level 1"}` | what element 123 is |
| `{"t":"holo-end","rev":1,"tris":1834221,"truncated":false}` | the full export is complete |
| `{"t":"holo-del","rev":1,"ids":[123]}` | forget these elements' geometry (deleted, or changed and resent next) |
| `{"t":"holo-selected","ids":[123]}` | Revit's selection changed |
| `{"t":"holo-error","msg":"..."}` | for example "the active view is not a 3D view" |

### Geometry

`v` holds little-endian float32 x, y, z triples:
* in metres (Revit's internal feet × 0.3048)
* in Revit's internal axes (Z up)
* relative to `origin`, which is the centre of the exported bounding box, in metres, so float32
  keeps millimetres

`i` holds little-endian uint16 triangle indices into that piece's own `v`. A piece has at most 1500
vertices and 1500 triangles, so it fits in one message. An element sends as many pieces as it needs,
one material colour per piece:
* `rgba` is 0..1
* `a` is 1 − the material's transparency

No normals are sent: the hologram shades from the triangles themselves.

A changed element arrives as `holo-del` for its id, followed by its new `holo-mesh` and `holo-meta`
messages. All of these carry the current `rev`; anything with an older `rev` is ignored.

## The Revit add-in (office PC)

* It listens on 127.0.0.1 only: on port 7316, or a free port if that is taken (`revit.json` gives the port).
* It writes `%LOCALAPPDATA%\ClaudeSkydive\revit.json` (`{"port":7316,"secret":"<random>","pid":N}`).
* skydived connects to it and sends `{"t":"auth","secret":"..."}` as its first line. The add-in drops any
  connection that gets the secret wrong.
* The add-in reads Revit only through `ExternalEvent`s and Revit's own events, since the API cannot be
  called from another thread.
* A model bigger than `max_tris` is cut off at that number: the end message says `truncated`, and the
  largest elements are sent first.
* It is `src/ClaudeSkydive.Revit` (an `IExternalApplication`). The message types, the geometry encoding
  and the loopback server are in `src/ClaudeSkydive.Holo` (no Revit API, tested in
  `tests/ClaudeSkydive.Holo.Tests`), which the Mac side can reuse to decode.
* Details:
  * "Largest first" means the longest bounding-box diagonal in the view. `bbox` and `origin` come from
    the elements' boxes in the view.
  * Exports and change batches run in slices of about 120 ms on Revit's thread, so Revit stays usable.
    The socket is written by a background thread.
  * Changes are sent once a burst settles (300 ms). A new client that authenticates replaces the old
    one, and a disconnect stops streaming.
  * A long `holo-del` is split into several messages. A `holo-selected` keeps the first ids that fit
    in one message.
  * Changing only a material's colour does not resend the elements that use it.
* Its log is `%LOCALAPPDATA%\ClaudeSkydive\revit.log`.

> **Status: compiled only (on macOS, against the Revit API reference assemblies). Not yet run in Revit.**

### Install

1. Build: `dotnet build src/ClaudeSkydive.Revit -c Release`. It builds anywhere, but it only runs in
   Revit on Windows.
   * `bin/Release/net48/` is for Revit 2023 and 2024.
   * `bin/Release/net8.0-windows/` is for Revit 2025 and 2026.
2. Copy `ClaudeSkydive.Revit.dll`, `ClaudeSkydive.Holo.dll` and `ClaudeSkydive.Revit.addin` from the
   folder for your Revit into `%APPDATA%\Autodesk\Revit\Addins\<year>\` (for example `...\Addins\2025\`).
   To keep the dlls somewhere else, put their absolute path in the manifest's `<Assembly>`.
3. Start Revit and choose **Always Load** when it asks about the unsigned add-in. Then check that
   `%LOCALAPPDATA%\ClaudeSkydive\revit.json` exists.
