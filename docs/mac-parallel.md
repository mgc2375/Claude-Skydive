# Several hands in one window on a Mac

## What controls it

On Windows, many hands can share one window because `mchook.dll` runs inside the app and gives each
hand its own cursor, capture and key state (see the win32k notes in `CLAUDE.md`). The Mac has the
same single serial point (one main thread per app), but in different places.

1. **WindowServer.** It owns the one real cursor, hit-tests real events and sends each to the window
   under it. Events posted with `CGEventPostToPid` skip the cursor and the hit-test: they go into
   that process's event queue with whatever location and window number they carry. That is why
   `libskydive` sets `kCGMouseEventWindowUnderMousePointer` on every event it sends to an app.
2. **AppKit, in the app.** Two parts:
   - `-[NSApplication sendEvent:]` gives a mouse event to the `NSWindow` named in it. The window then
     hit-tests the event's own `locationInWindow` to choose a view.
   - Drags and button presses are *tracking loops*: the view pulls events itself with
     `nextEventMatchingMask:` until the button comes up. While one hand's drag is in that loop, any
     other hand's events in the same app are swallowed by it.
3. **Global state that apps read.** `+[NSEvent mouseLocation]` and `+[NSEvent pressedMouseButtons]`
   report the *real* cursor and buttons, not the event's. Most AppKit controls read the event
   instead, but custom views (canvases, CAD views) often read the global.

## What the daemon does with that

- **Different apps:** fully parallel. `PidInput` sends each hand's events into its own app.
- **One app:** hands take turns per gesture, which takes microseconds for a click. A hand holding a
  button keeps the app's turn until it lets go, so a drag is never broken. This matches what the
  app's single tracking loop can take.
- **Many hands in one window at the same moment:** through the accessibility layer (`ui` steps). AX
  calls go to the app's accessibility server, not through events or tracking loops, so there is no
  turn-taking at all. Pressing buttons, setting fields and sliders, ticking boxes, picking rows and
  opening menus all work this way.

## What would take it further, and what blocks it

The Windows route works by putting code inside the app. On a Mac that means a library loaded into
the app (`DYLD_INSERT_LIBRARIES`, or a scripting addition). For apps built with the hardened runtime,
which covers almost every notarised app, System Integrity Protection blocks that unless the app was
signed with `com.apple.security.cs.allow-dyld-environment-variables`. So, without turning SIP off,
per-hand cursors inside one app are possible only for apps that allow it. The same applies to
replacing `mouseLocation` per hand.

Open questions for a real Mac (the self test probes the first two):

- Does each app accept `CGEventPostToPid` clicks while it is in the background? AppKit apps
  generally do. Some (Electron, games) only listen while frontmost.
- Do canvases that read `+[NSEvent mouseLocation]` aim correctly? If not, they need the real cursor
  for clicks there (the `auto` route falls back to it when the app refuses).
- Which of the user's own apps ship without the hardened runtime: those could host an in-app helper
  like `mchook.dll`.
