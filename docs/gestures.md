# Webcam gestures, across devices

Your hand in front of one machine's webcam controls another machine. For example, a Mac with a
camera controls the office PC that runs Revit. Everything happens on your two machines: camera frames
never leave the Mac, and only gestures (a few numbers each) cross the network, encrypted.

```
Mac (webcam)                                  Office PC
camera -> hand tracking -> gestures  ======>  skydived --gestures -> your cursor, clicks, pointing
          (MediaPipe models,          encrypted
           on this Mac)               link
```

## Setting it up

1. **On the office PC:**
   - Run `skydived --gesture-code`. It shows a pairing code like `K7QDM-2XPRT`, made once and kept in
     `gestures.json`.
   - Start the daemon with `--gestures`. It listens on port 7311.
2. **On the Mac:**
   - Run `skydived --gestures-send <office-pc>[:7311] --code K7QDM-2XPRT`. `<office-pc>` is the PC's
     name or address on your network or VPN: the same address your remote desktop connects to, or a
     Tailscale name.
   - The first time, it downloads the two hand models (about 8 MB) and asks for camera access.

The two machines need a network path for port 7311: same office network, VPN or Tailscale. If the
PC's firewall asks, allow skydived on private networks.

## Gestures

| gesture | does |
|---|---|
| move your hand (the knuckles) | moves the pointer. Knuckles stay put while you pinch, so clicks land where you aim. |
| pinch thumb + index | left button down. Let go to release; move while pinched to drag. |
| pinch thumb + middle finger | right click |
| index + middle finger up, move up / down | scroll |
| open palm, held 0.8 s | pause or resume every agent |
| fist, held 0.8 s | emergency stop |
| index pointing, held still 1 s | **show Claude**: the spot goes into the brains' next look as "the user is pointing here", with a sharp close-up |

If your hand leaves the camera, any held button is let go.

## How it behaves on the PC

- **person** (default, `"mode": "person"` in `gestures.json`): the gesture cursor is you. Agents
  wait while you gesture, exactly as when you touch the PC's own mouse, and your cursor is never held
  back by that pause.
- **hand** (`"mode": "hand"`): the gesture cursor works beside the agents as one more hand.
- `"monitor": 0` maps your hand to the primary monitor; `-1` maps it to the whole desktop.
- `"listen": "0.0.0.0"` accepts every network. Set a specific address (a VPN or Tailscale one) to
  narrow it.

## Security

- **The pairing code:** a key is derived from it (PBKDF2, slow on purpose). Every message is
  encrypted and authenticated with that key (AES-256-GCM).
- **Each connection:** it starts with a fresh random challenge, so a recorded session cannot be
  replayed.
- **Bad input:** a wrong code, a changed byte or an old message ends the connection.
- **Changing the code:** delete `gestures.json` and restart to make a new one.

## Speed

Hand tracking measured about 7 ms a frame on a CPU once a hand is found, and about 60 ms for the
first detection. On a Mac it runs through Core ML. Smoothing (a One Euro filter) keeps the pointer
steady when your hand is still and quick when it moves.
