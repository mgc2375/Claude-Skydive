#!/bin/sh
# Build the macOS driver and its installer app (needs Xcode and XcodeGen: brew install xcodegen).
# Unsigned by default; pass TEAM=<your Apple team id> to sign with your team (see docs/mac-driver.md).
set -e
cd "$(dirname "$0")"
xcodegen generate --quiet
if [ -n "$TEAM" ]; then SIGN="DEVELOPMENT_TEAM=$TEAM"; else SIGN="CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO"; fi
xcodebuild -quiet -project ClaudeSkydiveDriver.xcodeproj -scheme ClaudeSkydiveDriver -configuration Release \
  -destination 'generic/platform=macOS' -derivedDataPath build $SIGN build
APP="build/Build/Products/Release/ClaudeSkydive Driver.app"
DEXT="$APP/Contents/Library/SystemExtensions/com.claudeskydive.driver.hid.dext"
if [ ! -d "$DEXT" ]; then
  # Older XcodeGen versions do not embed driver extensions: put it where macOS looks.
  mkdir -p "$APP/Contents/Library/SystemExtensions"
  cp -R build/Build/Products/Release/com.claudeskydive.driver.hid.dext "$APP/Contents/Library/SystemExtensions/"
fi
echo "built $(pwd)/$APP"
