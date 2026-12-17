# Look and pinch, through AR glasses

Wear Rokid Max glasses on the Mac and see the office PC's remote-desktop window (GoToMyPC) as a
large screen pinned in the room. Your head aims the pointer, and your hand fine-tunes and clicks.
Skydive itself runs only on the office PC; the Mac runs the webcam end and the glasses app.

```
Mac                                                                     Office PC
rokid-spatial: glasses IMU -> head ray -> gaze (127.0.0.1:7312) ─┐
skydived --gestures-send ... --gaze: webcam -> hand -> gestures ─┴─ look and pinch ─> relay ─> skydived --gestures
        └─ aim (127.0.0.1:7313) -> rokid-spatial draws the aim dot at once
rokid-spatial <── GoToMyPC window (cropped to the PC's picture) <── remote-desktop video <───────────┘
```

Because rokid-spatial shows only the PC's picture, the place the head ray meets the floating screen
is already a 0..1 position on the PC's screen: the same coordinates every gesture carries. The office
PC needs no changes.

## Setting it up

1. **Office PC:** unchanged: `skydived --gestures --gestures-relay wss://...` (see `gestures.md`).
2. **Mac:** open your GoToMyPC session. Full screen or a large window both work.
3. **Mac:** in rokid-spatial, pick **Glasses only**, tick **Remote PC window** (app `GoToMyPC`) and
   **Look and pinch**, then press **Start**.
4. **Mac:** `skydived --gestures-send wss://claude-skydive-relay.<you>.workers.dev --code XXXXX-XXXXX --gaze`

## How it behaves

| you | the PC's pointer |
|---|---|
| look at something, hand in view | goes where you look |
| move your hand a little | nudges it (35% of the hand's travel), for small targets |
| keep your head still | stays put: head tremor inside about 1.2% of the screen is ignored |
| pinch | presses exactly where you aimed; while you hold it, a drag follows only the hand |
| look around with no hand in view | nothing moves and nothing is sent, so looking never pauses the agents |
| look off the screen, or glasses not running | the plain hand mapping, as without the glasses |

All the other gestures are unchanged: right-click, scroll, palm (pause), fist (stop), point (show
Claude) and the laser. The mapper only rewrites each event's X and Y, so every safety rule still holds:
a lost hand still lets go of the button.

The glasses draw an aim dot where the pointer is going, before the remote-desktop video shows the PC's
cursor:
* white ring: hovering
* blue: pressed
* red: laser
* faint ring: where your head points while no hand is in view

## The screen

In a Remote PC session, rokid-spatial:
* captures only the GoToMyPC window
* cuts off the title bar (an extra toolbar strip can be set in **Toolbar crop**) and any black
  letterbox bars
* pins the screen in the room, curves it and fades its edges into the room (**Edge fade**)
* shows no Mac cursor

Set **Size** large, for example 2.5–3 m at 2.5 m distance, so the screen is wider than your view and
you turn your head to look across it. Recentre with the usual hotkey.

**Keep the Mac's own mouse off the GoToMyPC window while you gesture:** GoToMyPC forwards it to the
PC as well.

## Holo mode

For the Revit model itself as a hologram you turn with your hands, see `holo.md`.
