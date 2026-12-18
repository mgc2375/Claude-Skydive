# Look and pinch, through AR glasses

Wear Rokid Max glasses on the Mac and see the office PC's remote-desktop window (GoToMyPC) as a
large screen pinned in the room. Your hand drives the pointer and clicks; your head only moves the
display. (With `--head-aim` the head aims too and the hand fine-tunes.)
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

Everything on the Mac is one app. Build and install it from this repository with
`glasses/rokid-spatial/Scripts/make-app.sh`; the hand tracker is carried inside it.

1. **Hands** tab: choose what the hand controls. **This Mac** needs nothing more. **Office PC** needs its
   address (`wss://claude-skydive-relay.<you>.workers.dev` or `host:port`) and pairing code; the PC runs
   `skydived --gestures --gestures-relay wss://...` (see `gestures.md`).
2. Switch on **Hand control**. Allow the camera and, for This Mac, Accessibility.
3. Press **Calibrate to my hand** and do the five gestures it asks for.
4. Adjust **Speed**, **Acceleration** and **Steadiness** while you move: they apply at once.
5. For the remote desktop: **Screen** tab, **Glasses only**, **Remote PC window**, **Look and pinch**, **Start**.

The tracker still runs on its own (`skydived --gestures-send ... --gaze`) and uses the same calibration,
saved in `hand.json` next to `daemon.json`.

## How it behaves

By default the hand alone drives the pointer: it sweeps like a trackpad (slow is fine, a quick flick
crosses the screen; the gain follows a smoothed hand speed, so it neither shakes nor runs past where
you stop). The head only looks around the pinned screen. The table below is for `--head-aim`:

| you | the PC's pointer (`--head-aim`) |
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

## Teaching it your gestures

In the glasses app, **Hands > Train my gestures** opens a window with the webcam and the tracked hand drawn on
it. It measures your hand, then asks for each of the eight gestures four times in a mixed order, including
"relaxed", so a hand doing nothing is recognized as that. Repetitions that do not match the others are asked for
again. The result is your own model (`gesture-model.json`, next to `hand.json`): hand shapes only, never a
picture. A gesture it tells apart less than 75% of the time is left to the built-in rules. **Practise** shows what
it sees and what it would do, without clicking anything.
