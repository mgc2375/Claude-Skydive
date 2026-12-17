#!/bin/sh
# Install claude-skydive on this Mac from a built package folder (the CI artifact, or dist/ after
# publishing): copies it to ~/Applications/claude-skydive and registers the MCP server with Claude
# Code and Claude Desktop. Run from inside the package folder.
set -e
HERE="$(cd "$(dirname "$0")" && pwd)"
DEST="$HOME/Applications/claude-skydive"
mkdir -p "$DEST"
cp -R "$HERE"/. "$DEST"/
# Downloaded files are quarantined; these are yours now.
xattr -dr com.apple.quarantine "$DEST" 2>/dev/null || true
chmod +x "$DEST/skydived" "$DEST/claude-skydive-mcp"

if command -v claude >/dev/null 2>&1; then
  claude mcp add --scope user claude-skydive -- "$DEST/claude-skydive-mcp" || true
fi
"$DEST/skydived" --register-desktop "$DEST/claude-skydive-mcp" || true

echo "Installed to $DEST."
echo "Start it with:  $DEST/skydived"
echo "macOS will ask for Accessibility, Screen Recording and Input Monitoring the first time."
echo "Check everything with:  $DEST/skydived --selftest"
