#!/bin/sh
# Install the macOS virtual mouse driver (one HID mouse per Claude Skydive hand).
# Run from the package folder (it holds "ClaudeSkydive Driver.app"), or after driver/mac/build.sh.
set -e
HERE="$(cd "$(dirname "$0")" && pwd)"
APP="$HERE/ClaudeSkydive Driver.app"
[ -d "$APP" ] || APP="$HERE/../driver/mac/build/Build/Products/Release/ClaudeSkydive Driver.app"
[ -d "$APP" ] || { echo "ClaudeSkydive Driver.app not found: build it with driver/mac/build.sh"; exit 1; }
echo "Copying the driver's app to /Applications (macOS only installs drivers from there)..."
sudo rm -rf "/Applications/ClaudeSkydive Driver.app"
sudo cp -R "$APP" /Applications/
xattr -dr com.apple.quarantine "/Applications/ClaudeSkydive Driver.app" 2>/dev/null || true
"/Applications/ClaudeSkydive Driver.app/Contents/MacOS/ClaudeSkydive Driver" activate || true
echo
echo "If it asked for approval: System Settings > General > Login Items & Extensions > Driver Extensions,"
echo "turn on ClaudeSkydive Driver, then restart skydived. Check with: skydived --selftest"
echo "Signing: see docs/mac-driver.md (an Apple developer team, or SIP off for development)."
