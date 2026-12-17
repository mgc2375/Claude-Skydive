# Webcam head tracking and local anchors (rokid-spatial)

The Rokid Max only has an IMU: it knows which way your head is turned since the last re-centre, and its yaw slowly
drifts. The Mac's webcam does not move, so it gives the glasses a fixed frame to work in.

```
webcam -> skydived --head-track (Apple Vision face rectangles) -> 127.0.0.1:7314 -> rokid-spatial
```

Loopback UDP only. No camera image leaves skydived, and nothing goes to the network or any cloud.

## Running it

```bash
skydived --head-track
```

Or run `skydived --gestures-send ... --gaze`, which tracks your head from the same camera alongside your hands. Then
start rokid-spatial. On the first run, turn your head left and right once. The app works out which way the webcam's
yaw reading runs and remembers it ("Re-learn the webcam" in Settings > Anchors makes it work this out again).

## What it does

* **Drift fix.** While your face is in view (turned less than about 35 degrees from the camera), the IMU's heading
  is eased onto the camera's. When you look away, the IMU carries on by itself.
* **World = camera frame.** When the lock is on, re-centring moves the screen in front of you but does not move the
  world. Anchors saved this way stay in the same place next session with no re-centring.
* **Parallax.** The face box also gives your head's position (its depth comes from the face width, set in Settings).
  Things fixed in the room (the anchored screen, pinned windows, the holo model) stay where they are while you lean.

## Anchors (Settings > Anchors, all saved in `~/Library/Application Support/RokidSpatial/anchors.json`)

| key | does |
|---|---|
| ⌃⌥A | save where the screen is as a spot (in holo mode: save where the model sits, restored next time) |
| ⌃⌥N | move the screen to the next saved spot |
| ⌃⌥P | pin the app you last clicked (its window, captured on its own) where you are looking |
| ⌃⌥U | unpin the window you are looking at |

An anchor saved without the webcam lock is marked "IMU". It comes back in the right place if you re-centre facing
the same way as when you saved it.

## Line format

`H <seq> <cx> <cy> <w> <h> <yaw> <pitch> <roll> <conf>`. These are the biggest face's centre and size as fractions
of the raw (unmirrored) image, with the origin at the top left. Yaw, pitch and roll are in radians as Vision reports
them (`nan` when unknown). `H <seq> -1` means no face. The geometry is in rokid-spatial's `RokidKit/CameraHead.swift`
(unit-tested).
