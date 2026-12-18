#!/bin/sh
# Build libskydive.dylib (universal: Apple silicon + Intel). Needs Xcode's command line tools.
set -e
cd "$(dirname "$0")"
clang -fobjc-arc -dynamiclib -O2 -Wall -Wextra -Werror -Wno-unused-parameter \
  -arch arm64 -arch x86_64 -mmacosx-version-min=13.0 \
  -framework Cocoa -framework ApplicationServices -framework ScreenCaptureKit \
  -framework Vision -framework ImageIO -framework UniformTypeIdentifiers -framework IOKit \
  -framework QuartzCore -framework AVFoundation -framework CoreMedia -framework CoreVideo \
  -install_name @rpath/libskydive.dylib -o libskydive.dylib skydive_mac.m
echo "built $(pwd)/libskydive.dylib"
