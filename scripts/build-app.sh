#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/build"
APP_BUNDLE="$BUILD_DIR/zdmcpterm.app"
CONTENTS="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS/MacOS"
HELPERS_DIR="$CONTENTS/Helpers"
RESOURCES_DIR="$CONTENTS/Resources"

APP_VERSION="${APP_VERSION:-1.2.0}"
APP_BUILD="${APP_BUILD:-3}"
ARCH="${ARCH:-host}"

# Auto-detect Developer ID Application identity if SIGN_IDENTITY is not explicitly set.
# Prefer login.keychain-db so codesign never hits a locked System.keychain or duplicate-identity ambiguity.
SIGN_KEYCHAIN_FLAGS=()
LOGIN_KC="$HOME/Library/Keychains/login.keychain-db"
if [ -z "${SIGN_IDENTITY:-}" ]; then
  LOGIN_ID=""
  if [ -f "$LOGIN_KC" ]; then
    LOGIN_ID="$(security find-identity -v -p codesigning "$LOGIN_KC" 2>/dev/null \
      | awk -F'"' '/Developer ID Application:/ { print $2; exit }')"
  fi
  if [ -n "$LOGIN_ID" ]; then
    SIGN_IDENTITY="$LOGIN_ID"
    SIGN_KEYCHAIN_FLAGS=(--keychain "$LOGIN_KC")
    echo "==> Auto-detected signing identity in login keychain: $SIGN_IDENTITY"
  else
    DETECTED_ID="$(security find-identity -v -p codesigning 2>/dev/null \
      | awk -F'"' '/Developer ID Application:/ { print $2; exit }')"
    if [ -n "$DETECTED_ID" ]; then
      SIGN_IDENTITY="$DETECTED_ID"
      echo "==> Auto-detected signing identity: $SIGN_IDENTITY"
    else
      SIGN_IDENTITY="-"
    fi
  fi
elif [ "$SIGN_IDENTITY" != "-" ] && [ -f "$LOGIN_KC" ]; then
  if security find-identity -v -p codesigning "$LOGIN_KC" 2>/dev/null | grep -Fq "$SIGN_IDENTITY"; then
    SIGN_KEYCHAIN_FLAGS=(--keychain "$LOGIN_KC")
  fi
fi

SWIFT_BUILD_FLAGS=(-c release)
case "$ARCH" in
  host)
    ;;
  arm64|x86_64)
    SWIFT_BUILD_FLAGS+=(--arch "$ARCH")
    ;;
  universal)
    SWIFT_BUILD_FLAGS+=(--arch arm64 --arch x86_64)
    ;;
  *)
    echo "ERROR: Unsupported ARCH='$ARCH' (expected: host, arm64, x86_64, universal)" >&2
    exit 1
    ;;
esac

echo "==> Building zdmcpterm v${APP_VERSION} (${APP_BUILD}) [arch=${ARCH}]..."
cd "$ROOT_DIR"
swift build "${SWIFT_BUILD_FLAGS[@]}" --product zdmcpterm
swift build "${SWIFT_BUILD_FLAGS[@]}" --product zdmcpterm-mcp

BIN_PATH="$(swift build "${SWIFT_BUILD_FLAGS[@]}" --show-bin-path)"
echo "==> Binary output path: $BIN_PATH"

rm -rf "$APP_BUNDLE" "$BUILD_DIR/MCPTerm.app"
mkdir -p "$MACOS_DIR" "$HELPERS_DIR" "$RESOURCES_DIR"

cp "$BIN_PATH/zdmcpterm" "$MACOS_DIR/zdmcpterm"
cp "$BIN_PATH/zdmcpterm-mcp" "$HELPERS_DIR/zdmcpterm-mcp"
chmod +x "$MACOS_DIR/zdmcpterm" "$HELPERS_DIR/zdmcpterm-mcp"

# Copy SwiftPM resource bundles (Ghostty terminfo & localization assets) into Contents/Resources
for bundle in "$BIN_PATH"/*.bundle; do
  if [ -d "$bundle" ]; then
    base="$(basename "$bundle")"
    case "$base" in
      MCPTerm_*.bundle) continue ;;
    esac
    echo "==> Embedding resource bundle: $base"
    cp -R "$bundle" "$RESOURCES_DIR/"
  fi
done

# Generate macOS AppIcon.icns using CoreGraphics via swift
ICONSET_DIR="$BUILD_DIR/AppIcon.iconset"
rm -rf "$ICONSET_DIR"
mkdir -p "$ICONSET_DIR"

swift - "$ICONSET_DIR" <<'SWIFT'
import AppKit
import Foundation

let iconsetPath = CommandLine.arguments[1]
let sizes: [(Int, String)] = [
    (16, "icon_16x16.png"),
    (32, "icon_16x16@2x.png"),
    (32, "icon_32x32.png"),
    (64, "icon_32x32@2x.png"),
    (128, "icon_128x128.png"),
    (256, "icon_128x128@2x.png"),
    (256, "icon_256x256.png"),
    (512, "icon_256x256@2x.png"),
    (512, "icon_512x512.png"),
    (1024, "icon_512x512@2x.png"),
]

for (px, filename) in sizes {
    let size = CGFloat(px)
    let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil,
        pixelsWide: px,
        pixelsHigh: px,
        bitsPerSample: 8,
        samplesPerPixel: 4,
        hasAlpha: true,
        isPlanar: false,
        colorSpaceName: .deviceRGB,
        bytesPerRow: 0,
        bitsPerPixel: 0
    )!
    NSGraphicsContext.saveGraphicsState()
    let ctx = NSGraphicsContext(bitmapImageRep: rep)!
    NSGraphicsContext.current = ctx
    let cg = ctx.cgContext

    let rect = CGRect(x: size * 0.08, y: size * 0.08, width: size * 0.84, height: size * 0.84)
    let corner = size * 0.20
    let path = CGPath(roundedRect: rect, cornerWidth: corner, cornerHeight: corner, transform: nil)

    cg.saveGState()
    cg.addPath(path)
    cg.clip()
    let gradColors = [
        NSColor(srgbRed: 0.10, green: 0.12, blue: 0.20, alpha: 1.0).cgColor,
        NSColor(srgbRed: 0.05, green: 0.07, blue: 0.13, alpha: 1.0).cgColor,
    ] as CFArray
    let grad = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: gradColors, locations: [0.0, 1.0])!
    cg.drawLinearGradient(grad, start: CGPoint(x: 0, y: size), end: CGPoint(x: size, y: 0), options: [])
    cg.restoreGState()

    // Subtle border
    cg.addPath(path)
    cg.setStrokeColor(NSColor(srgbRed: 0.37, green: 0.62, blue: 1.0, alpha: 0.55).cgColor)
    cg.setLineWidth(max(1.0, size * 0.018))
    cg.strokePath()

    // Terminal chevron ">_"
    cg.setLineCap(.round)
    cg.setLineJoin(.round)
    cg.setStrokeColor(NSColor(srgbRed: 0.20, green: 0.83, blue: 0.60, alpha: 1.0).cgColor)
    cg.setLineWidth(max(2.0, size * 0.065))
    cg.beginPath()
    cg.move(to: CGPoint(x: size * 0.26, y: size * 0.64))
    cg.addLine(to: CGPoint(x: size * 0.44, y: size * 0.50))
    cg.addLine(to: CGPoint(x: size * 0.26, y: size * 0.36))
    cg.strokePath()

    // Prompt bar "_"
    cg.setStrokeColor(NSColor(srgbRed: 0.37, green: 0.62, blue: 1.0, alpha: 1.0).cgColor)
    cg.beginPath()
    cg.move(to: CGPoint(x: size * 0.50, y: size * 0.36))
    cg.addLine(to: CGPoint(x: size * 0.72, y: size * 0.36))
    cg.strokePath()

    // MCP connection node dot (top right)
    let dotRadius = size * 0.042
    let dotCenter = CGPoint(x: size * 0.72, y: size * 0.68)
    cg.setFillColor(NSColor(srgbRed: 0.96, green: 0.62, blue: 0.04, alpha: 1.0).cgColor)
    cg.fillEllipse(in: CGRect(x: dotCenter.x - dotRadius, y: dotCenter.y - dotRadius, width: dotRadius * 2, height: dotRadius * 2))

    NSGraphicsContext.restoreGraphicsState()

    let outURL = URL(fileURLWithPath: iconsetPath).appendingPathComponent(filename)
    try! rep.representation(using: .png, properties: [:])!.write(to: outURL)
}
SWIFT

iconutil -c icns "$ICONSET_DIR" -o "$RESOURCES_DIR/AppIcon.icns"
rm -rf "$ICONSET_DIR"

cat > "$CONTENTS/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleLocalizations</key>
    <array>
        <string>en</string>
        <string>ko</string>
    </array>
    <key>CFBundleDisplayName</key>
    <string>zdmcpterm</string>
    <key>CFBundleExecutable</key>
    <string>zdmcpterm</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundleIdentifier</key>
    <string>dev.zdmcpterm.app</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>zdmcpterm</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${APP_VERSION}</string>
    <key>CFBundleVersion</key>
    <string>${APP_BUILD}</string>
    <key>FocusContextCommand</key>
    <array>
        <string>Helpers/zdmcpterm-mcp</string>
        <string>focus-context</string>
    </array>
    <key>LSApplicationCategoryType</key>
    <string>public.app-category.developer-tools</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSLocalNetworkUsageDescription</key>
    <string>Terminal sessions and SSH connections in zdmcpterm access devices and services on your local network.</string>
    <key>NSAppTransportSecurity</key>
    <dict>
        <key>NSAllowsLocalNetworking</key>
        <true/>
    </dict>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
    <key>NSSupportsAutomaticGraphicsSwitching</key>
    <true/>
</dict>
</plist>
PLIST

# Localized InfoPlist.strings for macOS LaunchServices / Local Network permission prompts
mkdir -p "$RESOURCES_DIR/en.lproj" "$RESOURCES_DIR/ko.lproj"
cat > "$RESOURCES_DIR/en.lproj/InfoPlist.strings" <<'STRINGS_EN'
"CFBundleDisplayName" = "zdmcpterm";
"CFBundleName" = "zdmcpterm";
"NSLocalNetworkUsageDescription" = "Terminal sessions and SSH connections in zdmcpterm access devices and services on your local network.";
STRINGS_EN

cat > "$RESOURCES_DIR/ko.lproj/InfoPlist.strings" <<'STRINGS_KO'
"CFBundleDisplayName" = "zdmcpterm";
"CFBundleName" = "zdmcpterm";
"NSLocalNetworkUsageDescription" = "zdmcpterm의 로컬 셸 및 SSH 세션에서 로컬 네트워크의 서버와 기기에 연결하기 위해 권한이 필요합니다.";
STRINGS_KO

# Strip Finder/quarantine metadata before signing
xattr -cr "$APP_BUNDLE"

CODESIGN_FLAGS=(--force --options runtime)
if [ "${#SIGN_KEYCHAIN_FLAGS[@]}" -gt 0 ]; then
  CODESIGN_FLAGS+=("${SIGN_KEYCHAIN_FLAGS[@]}")
fi
if [ "$SIGN_IDENTITY" = "-" ]; then
  echo "==> Ad-hoc code signing zdmcpterm.app (Hardened Runtime)..."
else
  echo "==> Code signing zdmcpterm.app with Developer ID (Hardened Runtime + Timestamp)..."
  CODESIGN_FLAGS+=(--timestamp)
fi

# Inside-out signing: helper executable first, then main app bundle
# (signing $APP_BUNDLE automatically signs Contents/MacOS/zdmcpterm)
codesign "${CODESIGN_FLAGS[@]}" --sign "$SIGN_IDENTITY" "$HELPERS_DIR/zdmcpterm-mcp"
codesign "${CODESIGN_FLAGS[@]}" --sign "$SIGN_IDENTITY" "$APP_BUNDLE"

echo "==> Verifying bundle signature..."
codesign --verify --deep --strict --verbose=2 "$APP_BUNDLE"

echo "==> Binary architectures:"
lipo -info "$MACOS_DIR/zdmcpterm" "$HELPERS_DIR/zdmcpterm-mcp"

echo "==> Done! Launch with: open \"$APP_BUNDLE\""
