# The macOS virtual mouse driver

The Windows driver (`driver/`) gives every hand its own HID mouse. `driver/mac` does the same on a
Mac with DriverKit, and both speak the same contract (`driver/mac/Shared/SkydiveHIDShared.h`, which
mirrors `driver/Public.h`).

- **The driver:**
  - `ClaudeSkydiveHIDRoot` starts with the system and serves the daemon's connection.
  - `ClaudeSkydivePointer` is one virtual mouse per hand: absolute X/Y, five buttons and two wheels.
    It uses the Windows driver's report descriptor byte for byte, vendor `0xF00D`, products
    `0x0C00 + n`.
- **The installer app:** `ClaudeSkydive Driver.app`. macOS only loads drivers that an app in
  `/Applications` asks for.
- **The daemon:**
  - `skydived` uses the driver when it is installed (`--backend auto|driver|coregraphics`).
  - It calibrates how macOS maps absolute pointers (whole desktop or main display) and corrects the
    last point after rounding, the same way the Windows backend does.
  - It tells a person's mouse from the hands' mice by vendor id, so touching your own mouse still
    pauses agents.

**What it changes:** each agent's input comes from its own real device. macOS and apps see real
mice, and input passes where synthetic events are refused. Like on Windows, macOS still merges every
mouse into one pointer, so the hands still take turns on it. Same-window parallel work goes through
the accessibility layer (`docs/mac-parallel.md`).

## Building and signing

`driver/mac/build.sh` needs Xcode and XcodeGen (`brew install xcodegen`) and builds unsigned. CI
does the same on every push, to check that it compiles.

macOS loads a driver only when it is signed with Apple's DriverKit permissions:

- **With a paid Apple developer team:** request the DriverKit entitlements in the developer portal.
  They are listed in `driver/mac/ClaudeSkydiveHID/ClaudeSkydiveHID.entitlements`; the HID family
  ones are offered for development, and distribution needs Apple's approval. Then build with
  `TEAM=<team id> driver/mac/build.sh`. Running it with SIP on requires notarising.
- **For testing without signing:** `scripts/mac-test-setup.sh` (it is in the Mac package). It checks
  SIP and says how to turn it off from Recovery, which is the one step it cannot do. Then it turns
  on developer mode, signs the driver ad hoc for that Mac, installs and loads it, installs the
  daemon and runs the self test. At the end it prints how to put everything back.
  With `CERT="<your certificate>"` it signs everything with a self-signed Code Signing certificate
  from Keychain Access (Certificate Assistant: Identity Type Leaf, Certificate Type Code Signing)
  instead of ad hoc, and checks each signature with `codesign -v`. That keeps one identity across
  rebuilds, so macOS remembers the permissions you grant. SIP still has to be off for the driver.

Without the driver, everything still works: hands use CoreGraphics events, and `skydived --selftest`
says which one is in use.
