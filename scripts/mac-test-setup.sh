#!/bin/sh
# Set up a Mac to TEST claude-skydive with the unsigned virtual mouse driver (no Apple signing).
# Run from the unpacked package folder (the CI artifact claude-skydive-mac-arm64), or from the repo.
# What it cannot do for you: turn System Integrity Protection off (macOS allows that only from Recovery).
# Turn SIP back on when you are done testing: see the end of this script's output.
#
# Optional: CERT="<name of your Code Signing certificate>" ./mac-test-setup.sh
#   Make one in Keychain Access > Certificate Assistant > Create a Certificate (Identity Type: Leaf,
#   Certificate Type: Code Signing). Signing with it keeps one identity across rebuilds, so macOS
#   remembers the Accessibility / Screen Recording / Input Monitoring permissions you grant. It does not
#   replace Apple's DriverKit signing: SIP still has to be off for the driver.
set -e
SIGNER="${CERT:--}"
sign() { # sign <path> [entitlements]: with the certificate (or ad hoc), then check it
  if [ -n "$2" ]; then codesign --force --sign "$SIGNER" --entitlements "$2" "$1"; else codesign --force --sign "$SIGNER" "$1"; fi
  codesign -v "$1" && echo "  signed: $1"
}
if [ "$SIGNER" != "-" ] && ! security find-identity -v -p codesigning | grep -q "$SIGNER"; then
  echo "No code-signing certificate named '$SIGNER' in your keychain (security find-identity -v -p codesigning)."
  exit 1
fi
HERE="$(cd "$(dirname "$0")" && pwd)"
say() { printf '\n== %s\n' "$1"; }

say "1. System Integrity Protection"
if csrutil status | grep -q "enabled"; then
  cat <<'TXT'
SIP is ON, so macOS will not load an unsigned driver. Turn it off once:
  - Apple silicon: shut down, hold the power button until "Loading startup options", choose Options,
    then in Recovery open Utilities > Terminal.
  - Intel: restart holding Cmd+R, then Utilities > Terminal.
  - Type:  csrutil disable   then restart and run this script again.
Everything except the driver works with SIP on: run skydived without it in the meantime.
TXT
  exit 1
fi
echo "SIP is off: OK for testing."

say "2. Developer mode for system extensions"
sudo systemextensionsctl developer on || true

say "3. The driver app"
APP="$HERE/ClaudeSkydive Driver.app"
if [ ! -d "$APP" ] && [ -x "$HERE/../driver/mac/build.sh" ]; then
  echo "Building it (needs Xcode and: brew install xcodegen)..."
  "$HERE/../driver/mac/build.sh"
  APP="$HERE/../driver/mac/build/Build/Products/Release/ClaudeSkydive Driver.app"
fi
[ -d "$APP" ] || { echo "ClaudeSkydive Driver.app not found next to this script."; exit 1; }
DEXT="$APP/Contents/Library/SystemExtensions/com.claudeskydive.driver.hid.dext"
ENT_DIR="$(mktemp -d)"
cat > "$ENT_DIR/dext.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>com.apple.developer.driverkit</key><true/>
<key>com.apple.developer.driverkit.family.hid.device</key><true/>
<key>com.apple.developer.driverkit.family.hid.eventservice</key><true/>
<key>com.apple.developer.driverkit.transport.hid</key><true/>
<key>com.apple.developer.driverkit.allow-any-userclient-access</key><true/>
</dict></plist>
PLIST
cat > "$ENT_DIR/app.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>com.apple.developer.system-extension.install</key><true/></dict></plist>
PLIST
if [ "$SIGNER" = "-" ]; then echo "Signing it for this Mac only (ad hoc; set CERT=... to use your certificate)..."; else echo "Signing it with '$SIGNER'..."; fi
xattr -dr com.apple.quarantine "$APP" 2>/dev/null || true
sign "$DEXT" "$ENT_DIR/dext.plist"
sign "$APP" "$ENT_DIR/app.plist"
sudo rm -rf "/Applications/ClaudeSkydive Driver.app"
sudo cp -R "$APP" /Applications/

say "4. Load the driver"
if "/Applications/ClaudeSkydive Driver.app/Contents/MacOS/ClaudeSkydive Driver" activate; then
  echo "Driver loaded."
else
  cat <<'TXT'
If it asked for approval: System Settings > General > Login Items & Extensions > Driver Extensions,
turn on "ClaudeSkydive Driver", then run this script again.
If it says the signature or entitlements are invalid, macOS's code-signing checks (AMFI) still block
ad-hoc drivers on this version. For testing only:
  sudo nvram boot-args="amfi_get_out_of_my_way=1"     then restart and run this script again.
TXT
fi
systemextensionsctl list | grep -i claudeskydive || true

say "5. Install and check the daemon"
if [ -x "$HERE/install-mac.sh" ]; then "$HERE/install-mac.sh"; fi
DAEMON="$HOME/Applications/claude-skydive/skydived"
[ -x "$DAEMON" ] || DAEMON="$HERE/skydived"
# The same identity on the daemon and its helper: macOS keeps the permissions you grant across updates.
if [ -x "$DAEMON" ]; then
  DIR="$(dirname "$DAEMON")"
  for f in "$DIR/libskydive.dylib" "$DIR/claude-skydive-mcp" "$DAEMON"; do [ -e "$f" ] && sign "$f"; done
fi
if [ -x "$DAEMON" ]; then
  echo "Running the self test (leave the mouse alone for ~20 s; allow Accessibility / Screen Recording if asked)..."
  "$DAEMON" --selftest || true
fi

cat <<'TXT'

== When you are done testing
  sudo systemextensionsctl developer off
  sudo nvram -d boot-args            (only if you set amfi_get_out_of_my_way)
  Recovery > Terminal:  csrutil enable   then restart.
TXT
