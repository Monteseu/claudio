#!/bin/bash
# Builds ClaudioNative.bundle and installs it into Assets/Plugins/macOS.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
PROJECT_ROOT="$(cd "$HERE/.." && pwd)"
OUT_DIR="$PROJECT_ROOT/Assets/Plugins/macOS"
BUNDLE="$OUT_DIR/ClaudioNative.bundle"
BIN_DIR="$BUNDLE/Contents/MacOS"

echo "Building ClaudioNative (universal arm64 + x86_64)..."
mkdir -p "$BIN_DIR"

clang -bundle \
  -arch arm64 -arch x86_64 \
  -mmacosx-version-min=11.0 \
  -fobjc-arc \
  -framework Foundation \
  -framework AppKit \
  -framework CoreGraphics \
  -framework ApplicationServices \
  -framework ImageIO \
  -framework Carbon \
  -o "$BIN_DIR/ClaudioNative" \
  "$HERE/ClaudioNative.m"

# Info.plist for the bundle
cat > "$BUNDLE/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key><string>en</string>
    <key>CFBundleExecutable</key><string>ClaudioNative</string>
    <key>CFBundleIdentifier</key><string>io.madbox.claudio.native</string>
    <key>CFBundleName</key><string>ClaudioNative</string>
    <key>CFBundlePackageType</key><string>BNDL</string>
    <key>CFBundleShortVersionString</key><string>1.0</string>
    <key>CFBundleVersion</key><string>1</string>
</dict>
</plist>
PLIST

echo "Built: $BUNDLE"
echo "Exported symbols:"
nm -gU "$BIN_DIR/ClaudioNative" | grep Claudio_ | head -50
