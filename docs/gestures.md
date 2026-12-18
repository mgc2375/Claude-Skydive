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
PC's firewall asks, allow skydived on private networks. **Or use the Cloudflare relay** (below), which
needs no open port or VPN at all.

## Through your Cloudflare account (the relay)

Both machines connect out to a small Worker in your Cloudflare account over HTTPS on port 443, so
office firewalls do not get in the way. The Worker passes messages between them. They stay encrypted
end to end with the pairing code, so Cloudflare only ever carries ciphertext, and the room name is
derived from the code's slow key, so it does not reveal the code.

1. **Deploy the Worker from git.** In the Cloudflare dashboard, go to Workers & Pages > Create >
   Import a repository, choose the Claude-Skydive repository, and set:
   - **Root directory:** `relay`
   - **Deploy command:** `npx wrangler deploy` (the default)

   Every push to `main` redeploys it. Its address is `https://claude-skydive-relay.<your-subdomain>.workers.dev`.

   **Or deploy from GitHub instead:** add the repository secrets `CLOUDFLARE_API_TOKEN` (use the
   "Edit Cloudflare Workers" token template) and `CLOUDFLARE_ACCOUNT_ID`. The `relay-deploy` workflow
   then deploys on every change to `relay/`, or on demand from Actions > relay-deploy > Run workflow,
   and prints the `wss://` address to use.
   Optional: in the Worker's Settings > Variables and Secrets, add a secret `RELAY_TOKEN`; the relay
   then refuses connections without it.
2. **On the office PC:** start `skydived --gestures --gestures-relay wss://claude-skydive-relay.<your-subdomain>.workers.dev`.
   The relay is saved in `gestures.json`, so `--gestures` alone is enough after that. With a token,
   also put `"relay_token": "..."` in `gestures.json`.
3. **On the Mac:** `skydived --gestures-send wss://claude-skydive-relay.<your-subdomain>.workers.dev --code K7QDM-2XPRT`
   (plus `--relay-token ...` if you set one).

Measured with the Worker running locally (`wrangler dev`): connected and paired in about 0.3 s, and
each gesture through the relay in about 20 ms. Over the internet, add the trip to Cloudflare's nearest
edge from each machine, usually 10 to 40 ms. Durable Objects with WebSocket hibernation keep idle
rooms almost free; this fits the Workers free plan for one person's use.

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

## Laser pointer mode

Hold a **rock sign** (index and pinky up, middle and ring folded) for under a second to switch the
laser on or off, or start the Mac with `--laser`. In the glasses app it starts on and the rock sign only ever
turns it on; **Hands > Pointer** switches.

| gesture | does |
|---|---|
| point with your index | the mouse goes where your **fingertip** points, with a red laser dot on it and a glowing trail that fades in about 0.6 s |
| quick pinch (thumb + index) | taps: a click where you pointed. Twice quickly is a double click |
| pinch and move | pushes the page with your finger, any direction; let go while moving and it glides on. Touch again to stop it |
| pinch, hold still half a second, then move | picks up and drags (windows, text, sliders) |
| pinch, hold still, let go | long press: right click |
| pinch thumb + middle | draws red ink while you hold it (instead of a right click). Ink fades about 4 s after you let go, so it is good for circling things. |
| open palm, fist, held | pause and stop, as in mouse mode |

A ring closes round the dot while you touch, and opens wide once you have held long enough to drag.
Both ends need this version for pushing the page; an older receiver ignores it.

The laser is the mouse pointer with a dot on it, so agents wait while you move it, as they do for the mouse. It is drawn
on the controlled machine:
- **Windows:** a click-through window with real transparency.
- **macOS:** a click-through panel drawn by libskydive.

It appears in Claude's screenshots, so a brain can see what you circle.

## With AR glasses: look and pinch

Add `--gaze` on the Mac and run rokid-spatial's Remote PC mode. Your head then aims the pointer and
your hand fine-tunes it and clicks. See `look-and-pinch.md`.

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
