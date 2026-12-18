# Voice dictation

Hold a key, talk, let go: what you said is typed where you are. While you hold the key, a small caption at the
bottom of the screen shows the words as they are heard. Turning speech into text is done by NVIDIA's free hosted
speech models with your NVIDIA key, so nothing heavy runs on your machine. English only.

```
hold the key -> microphone -> NVIDIA (live, or short uploads) -> caption while you talk
let go       -> the final text -> typed at the keyboard focus (or on the paired PC)
```

## Turning it on

- **Windows:** `skydived --voice`. The talk key is **right Ctrl**.
- **Mac:** `skydived --voice`. The talk keys are **fn** (the globe key) for the Claude app and **right option** for typing (see below). If fn opens the emoji picker or Apple's
  dictation, set System Settings > Keyboard > "Press globe key to" to "Do Nothing". The first time, macOS asks for
  the microphone, and for Input Monitoring (to see the key) for the app or terminal it runs in.
- **In the glasses app:** it is on with **Hand control** (**Hands > Voice typing**), and typed where the hand works: this
  Mac or the office PC. The key comes from your shell's `NVIDIA_API_KEY`, or `nvidia.json`.
- **Talk on the Mac, typed on the office PC:** the PC runs `skydived --gestures` (as for webcam gestures) and the
  Mac runs `skydived --voice-send <office-pc> --code <pairing code>`. Use a `wss://...` relay address instead of
  the PC's name to go through your Cloudflare relay. With webcam gestures too, add `--voice` to
  `skydived --gestures-send ...` and both share one link.

The NVIDIA key is the one the NVIDIA layer uses: `NVIDIA_API_KEY`, or `api_key` in `nvidia.json`.

**Hands-free:** tap the talk key twice quickly and it keeps listening without you holding it ("hands-free" in the
caption); tap it once more to finish. It stops by itself after 5 minutes.

**Checking a machine:** `skydived --voice-check` records 4 seconds, then tries both ways of reaching NVIDIA with it
and says which one works on this network, how fast, and what it heard (PASS / FAIL lines; nothing is typed).

## How it hears you

Two ways to reach NVIDIA, picked by itself each time you start talking:

| | Model | How | What you see |
|---|---|---|---|
| **Live** (first choice) | nemotron-asr-streaming | One open connection (gRPC): audio goes up every 100 ms, words come back as they are heard | Words as you say them |
| **Short uploads** (fallback) | parakeet-ctc-1.1b-asr | Everything said so far is uploaded every half second (HTTPS) | Words about half a second behind |

If live cannot connect within 3 seconds (some networks and proxies block that kind of connection), the uploads are
used, and live is tried again after 5 minutes. If live breaks while you are talking, or has not settled the text
5 seconds after you stop, everything you said is handed to
the uploads, so nothing is lost. An upload that fails for a passing reason is tried again twice, and if the uploads
fail too, everything you said is played to a fresh live connection before it gives up.

Measured with the uploads, on a 10.4 s recording with known words: every word right, with punctuation; words on
screen about every 0.8 s while it played; the full text about 1.5 s after it ended. Live could not be measured from
where this was built (its network does not carry gRPC); it has its own tests against a stand-in service.

The free tier allows about 40 requests a minute for a key. Live uses one per dictation. The uploads use about two a
second while you talk, so on long dictations the on-screen words update less often; the final text always has room
(three requests are kept back for it). Once you have talked for 6 seconds, each real pause (a third of a second or
more) settles everything before it, so when you let go only the last bit is still to be heard; talking for 20 seconds
without a pause is cut at its quietest moment.

## A key for the Claude app (Mac)

With `skydived --voice` on a Mac, and in the glasses app when the hand works this Mac, **fn** sends what you say to
the chat that is open in the Claude app, from wherever you are: Claude can stay behind other windows. Typing where
you are moves to **right option**.

- **Hold fn**, talk, let go: sent.
- **Tap fn twice** and it keeps listening. Each time you pause for about a second, what you said is sent. Tap fn again
  or say "stop listening" to stop; after 15 minutes without a word it stops by itself. Between the things you say,
  nothing goes to NVIDIA. Anyone in the room is heard too, and what they say is sent.
- A draft in the message box is put back after your message has gone. If there is no Claude window with a message box,
  the caption says so and nothing is sent.

It goes through the app's accessibility layer (the box labelled "Prompt" and its Send button), so a change in the Claude
app can break it. Set `claude_key` to another key, or to `""` for none (fn then types, as before).

## Talking to Claude

Start with **"Claude, ..."** and what you say goes to the agents as your instruction instead of being typed:
"Claude, tag all the doors on this level", "Hey Claude, open the door schedule". The caption shows
"To Claude: ...". The agents see it in their next look as a `said` event, with a sharp close-up of where your mouse
was, so "this one" and "here" mean something. An agent with nothing to do can wait for you: a look with
`until [{type: said}]` and a long timeout returns the moment you speak (or `text` to wait for particular words).

Claude can answer in the same caption (the `tell_user` tool, shown with an orange dot): "Done: 14 doors tagged on
Level 2", or a quick question you answer by talking. A message never covers your own dictation.

It works across machines too: talk on the Mac, and the agents on the office PC hear it (the PC needs the live
pipeline on, which it is unless started with `--no-live`). Anything not starting with Claude's name is typed as before.
The models sometimes hear "Claude" as "clawed" or "cloud": those count ("cloud" only with a pause after it, since it
starts ordinary sentences). Turn it off with `"talk_to_claude": false`.

## Your words

Names and terms the models do not know (people, projects, "FD30S"):

- `words`: live favours these as it listens (and always "Claude").
- `replace`: fixes for what still comes out wrong, as whole words in any case, used by both ways of hearing:
  `{"rebit": "Revit", "fd 30 s": "FD30S"}`.

## What it types

- Spoken commands: "new line", "new paragraph", and "scratch that" at the end (drops that whole dictation).
- A space after each dictation, so the next one joins on.
- A tap shorter than 0.25 s, or the talk key used in a shortcut (right Ctrl + C), sends nothing and types nothing.
- Silence is not sent at all; if the whole stretch was silent, the log says the microphone may be muted or not allowed.
- Typing happens as you: agents wait while it types, as they do for your own keyboard.

## Privacy

Audio leaves the machine only while you hold the key (or, listening on, while there is a voice), and only to NVIDIA. The microphone stays open for 20 seconds
after you let go (so the next start is instant, and the moment before you press is kept so the first word is not cut
off); nothing is sent in that time. Set `keep_mic_seconds` to 0 to close it at once.

## voice.json

Next to `daemon.json`. Everything is optional:

```json
{
  "mode": "auto",                 // auto | live | chunks
  "key": "right_ctrl",            // Windows: right_ctrl right_alt right_shift caps_lock scroll_lock pause insert menu f13-f20
                                  // Mac: fn right_option left_option right_cmd right_ctrl right_shift f13-f19
  "claude_key": "fn",             // Mac: sends to the chat open in the Claude app; "" = none
  "pause_ms": 1200,               // listening on: a pause this long sends
  "listen_minutes": 15,           // listening on stops after this long without a word
  "language": "en-US",
  "chunk_interval_ms": 500,
  "requests_per_minute": 35,
  "live_connect_timeout_ms": 3000,
  "live_finish_timeout_ms": 5000,
  "live_lead_ms": 300,            // silence before your voice, so live hears the first word
  "min_hold_ms": 250,
  "tail_ms": 250,                 // still listen this long after you let go
  "keep_mic_seconds": 20,
  "commands": true,
  "trailing_space": true,
  "caption": true,
  "talk_to_claude": true,
  "words": ["Revit", "FD30S"],
  "word_boost": 20,
  "replace": { "rebit": "Revit" },
  "live_function_id": "bb0837de-8c7b-481f-9ec8-ef5663e9c1fa",
  "chunk_function_id": "1598d209-5e27-4d3c-8079-4751568b1081"
}
```

The function ids are NVIDIA's hosted models. If NVIDIA moves a model, put its new id here.

## Code

- `src/ClaudeSkydive.Voice`: `LiveSpeech` (Riva gRPC streaming), `ChunkSpeech` (uploads), `AutoSpeech` (picks and
  falls back), `Dictation` (the hold-to-talk flow), `Spoken` (commands), `Pcm` (audio format). Platform-neutral.
- `src/ClaudeSkydive.Host/VoiceHost.cs`: engines from `voice.json`, typing as you, the link message.
- Windows: `src/ClaudeSkydive.Daemon/Voice/WindowsVoice.cs` (waveIn microphone, keyboard hook, caption).
- Mac: `native/mac/skydive_mac.m` (`sd_mic_*`, `sd_talk_key`, `sd_caption`) and `src/ClaudeSkydive.Mac/MacVoice.cs`.
- Tests: `tests/ClaudeSkydive.Voice.Tests`, including a stand-in Riva service on localhost. With `VOICE_SAMPLE` (a
  16 kHz mono WAV) and `NVIDIA_API_KEY` set, one test also runs the uploads against NVIDIA itself.
