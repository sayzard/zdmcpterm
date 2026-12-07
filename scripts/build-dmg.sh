#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/build"

APP_VERSION="${APP_VERSION:-1.2.0}"
APP_BUILD="${APP_BUILD:-3}"
ARCH="${ARCH:-universal}"
SKIP_APP_BUILD="${SKIP_APP_BUILD:-0}"
NOTARY_PROFILE="${NOTARY_PROFILE:-}"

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
      echo "==> No Developer ID Application identity found; falling back to ad-hoc signing (-)."
    fi
  fi
elif [ "$SIGN_IDENTITY" != "-" ] && [ -f "$LOGIN_KC" ]; then
  if security find-identity -v -p codesigning "$LOGIN_KC" 2>/dev/null | grep -Fq "$SIGN_IDENTITY"; then
    SIGN_KEYCHAIN_FLAGS=(--keychain "$LOGIN_KC")
  fi
fi

APP_BUNDLE="$BUILD_DIR/zdmcpterm.app"
VOL_NAME="zdmcpterm ${APP_VERSION}"
DMG_NAME="zdmcpterm-${APP_VERSION}-${ARCH}.dmg"
DMG_PATH="$BUILD_DIR/$DMG_NAME"
RW_DMG_PATH="$BUILD_DIR/zdmcpterm-${APP_VERSION}-${ARCH}-rw.dmg"
STAGING_DIR="$BUILD_DIR/dmg-staging"
MOUNT_POINT="/Volumes/$VOL_NAME"

if [ "$SKIP_APP_BUILD" != "1" ]; then
  APP_VERSION="$APP_VERSION" \
  APP_BUILD="$APP_BUILD" \
  ARCH="$ARCH" \
  SIGN_IDENTITY="$SIGN_IDENTITY" \
    "$ROOT_DIR/scripts/build-app.sh"
fi

if [ ! -d "$APP_BUNDLE" ]; then
  echo "ERROR: App bundle not found at $APP_BUNDLE" >&2
  exit 1
fi

echo "==> Preparing DMG staging directory..."
rm -rf "$STAGING_DIR" "$RW_DMG_PATH" "$DMG_PATH" "${DMG_PATH}.sha256"
mkdir -p "$STAGING_DIR/.background"

# Copy signed app bundle preserving code signatures and metadata
ditto "$APP_BUNDLE" "$STAGING_DIR/zdmcpterm.app"
ln -s /Applications "$STAGING_DIR/Applications"

# Copy app icon as DMG volume icon
if [ -f "$APP_BUNDLE/Contents/Resources/AppIcon.icns" ]; then
  cp "$APP_BUNDLE/Contents/Resources/AppIcon.icns" "$STAGING_DIR/.VolumeIcon.icns"
fi

# Generate crisp 1x + 2x Retina multi-resolution TIFF Finder installer background
echo "==> Generating DMG installer background..."
swift - "$STAGING_DIR/.background" "$APP_VERSION" <<'SWIFT'
import AppKit
import Foundation

let outDir = CommandLine.arguments[1]
let version = CommandLine.arguments[2]

func renderBackground(scale: CGFloat, filename: String) {
    let ptW: CGFloat = 660
    let ptH: CGFloat = 420
    let pxW = Int(ptW * scale)
    let pxH = Int(ptH * scale)

    let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil,
        pixelsWide: pxW,
        pixelsHigh: pxH,
        bitsPerSample: 8,
        samplesPerPixel: 4,
        hasAlpha: true,
        isPlanar: false,
        colorSpaceName: .deviceRGB,
        bytesPerRow: 0,
        bitsPerPixel: 0
    )!
    rep.size = NSSize(width: ptW, height: ptH)

    NSGraphicsContext.saveGraphicsState()
    let ctx = NSGraphicsContext(bitmapImageRep: rep)!
    NSGraphicsContext.current = ctx
    let cg = ctx.cgContext
    cg.scaleBy(x: scale, y: scale)

    // Deep navy slate vertical gradient background
    let bgColors = [
        NSColor(srgbRed: 0.06, green: 0.08, blue: 0.14, alpha: 1.0).cgColor,
        NSColor(srgbRed: 0.03, green: 0.05, blue: 0.09, alpha: 1.0).cgColor,
    ] as CFArray
    let bgGrad = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: bgColors, locations: [0.0, 1.0])!
    cg.drawLinearGradient(bgGrad, start: CGPoint(x: 0, y: ptH), end: CGPoint(x: ptW, y: 0), options: [])

    // Subtle ambient glow behind app icon and arrow
    let glowColors = [
        NSColor(srgbRed: 0.20, green: 0.83, blue: 0.60, alpha: 0.12).cgColor,
        NSColor(srgbRed: 0.20, green: 0.83, blue: 0.60, alpha: 0.0).cgColor,
    ] as CFArray
    let glowGrad = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: glowColors, locations: [0.0, 1.0])!
    cg.drawRadialGradient(glowGrad, startCenter: CGPoint(x: 180, y: 210), startRadius: 10, endCenter: CGPoint(x: 180, y: 210), endRadius: 160, options: [])

    let blueGlowColors = [
        NSColor(srgbRed: 0.37, green: 0.62, blue: 1.0, alpha: 0.12).cgColor,
        NSColor(srgbRed: 0.37, green: 0.62, blue: 1.0, alpha: 0.0).cgColor,
    ] as CFArray
    let blueGlow = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: blueGlowColors, locations: [0.0, 1.0])!
    cg.drawRadialGradient(blueGlow, startCenter: CGPoint(x: 480, y: 210), startRadius: 10, endCenter: CGPoint(x: 480, y: 210), endRadius: 160, options: [])

    // Subtle card outlines around left/right icon drop zones (CoreGraphics y=0 is bottom, Finder y=0 is top)
    for cx in [CGFloat(180), CGFloat(480)] {
        let box = CGRect(x: cx - 78, y: 122, width: 156, height: 176)
        let rpath = CGPath(roundedRect: box, cornerWidth: 20, cornerHeight: 20, transform: nil)
        cg.saveGState()
        cg.addPath(rpath)
        cg.setFillColor(NSColor(srgbRed: 1, green: 1, blue: 1, alpha: 0.035).cgColor)
        cg.fillPath()
        cg.addPath(rpath)
        cg.setStrokeColor(NSColor(srgbRed: 0.45, green: 0.65, blue: 1.0, alpha: cx == 480 ? 0.32 : 0.22).cgColor)
        cg.setLineWidth(1.25)
        if cx == 480 {
            cg.setLineDash(phase: 0, lengths: [6, 5])
        }
        cg.strokePath()
        cg.restoreGState()
    }

    // Crisp emerald install arrow between the two slots
    cg.saveGState()
    cg.setLineCap(.round)
    cg.setLineJoin(.round)
    cg.setStrokeColor(NSColor(srgbRed: 0.20, green: 0.83, blue: 0.60, alpha: 0.90).cgColor)
    cg.setLineWidth(4.0)
    cg.beginPath()
    cg.move(to: CGPoint(x: 286, y: 216))
    cg.addLine(to: CGPoint(x: 372, y: 216))
    cg.strokePath()

    cg.beginPath()
    cg.move(to: CGPoint(x: 356, y: 230))
    cg.addLine(to: CGPoint(x: 374, y: 216))
    cg.addLine(to: CGPoint(x: 356, y: 202))
    cg.strokePath()
    cg.restoreGState()

    // Title at top
    let titleStyle = NSMutableParagraphStyle()
    titleStyle.alignment = .center
    let titleAttrs: [NSAttributedString.Key: Any] = [
        .font: NSFont.systemFont(ofSize: 22, weight: .bold),
        .foregroundColor: NSColor(srgbRed: 0.95, green: 0.97, blue: 1.0, alpha: 1.0),
        .paragraphStyle: titleStyle,
    ]
    NSAttributedString(string: "zdmcpterm \(version)", attributes: titleAttrs)
        .draw(in: CGRect(x: 0, y: 356, width: ptW, height: 32))

    let subAttrs: [NSAttributedString.Key: Any] = [
        .font: NSFont.monospacedSystemFont(ofSize: 12, weight: .medium),
        .foregroundColor: NSColor(srgbRed: 0.62, green: 0.72, blue: 0.86, alpha: 0.90),
        .paragraphStyle: titleStyle,
    ]
    NSAttributedString(string: "Native macOS Ghostty Metal Terminal · OpenSSH · MCP", attributes: subAttrs)
        .draw(in: CGRect(x: 0, y: 332, width: ptW, height: 20))

    // Footer install hint
    let footerAttrs: [NSAttributedString.Key: Any] = [
        .font: NSFont.systemFont(ofSize: 13, weight: .medium),
        .foregroundColor: NSColor(srgbRed: 0.76, green: 0.83, blue: 0.94, alpha: 0.88),
        .paragraphStyle: titleStyle,
    ]
    NSAttributedString(string: "Drag zdmcpterm to Applications to install", attributes: footerAttrs)
        .draw(in: CGRect(x: 0, y: 42, width: ptW, height: 22))

    NSGraphicsContext.restoreGraphicsState()

    let outURL = URL(fileURLWithPath: outDir).appendingPathComponent(filename)
    try! rep.representation(using: .png, properties: [:])!.write(to: outURL)
}

renderBackground(scale: 1.0, filename: "bg-1x.png")
renderBackground(scale: 2.0, filename: "bg-2x.png")
SWIFT

if command -v tiffutil >/dev/null 2>&1; then
  tiffutil -cathidpicheck \
    "$STAGING_DIR/.background/bg-1x.png" \
    "$STAGING_DIR/.background/bg-2x.png" \
    -out "$STAGING_DIR/.background/background.tiff"
  rm -f "$STAGING_DIR/.background/bg-1x.png" "$STAGING_DIR/.background/bg-2x.png"
  BG_FILE="background.tiff"
else
  mv "$STAGING_DIR/.background/bg-1x.png" "$STAGING_DIR/.background/background.png"
  rm -f "$STAGING_DIR/.background/bg-2x.png"
  BG_FILE="background.png"
fi

# Detach any previously mounted volume with the same name
if [ -d "$MOUNT_POINT" ]; then
  hdiutil detach "$MOUNT_POINT" -force >/dev/null 2>&1 || true
fi

# Calculate required DMG size (app size + 40 MB headroom)
STAGING_MB="$(du -sm "$STAGING_DIR" | awk '{print $1}')"
DMG_SIZE_MB="$((STAGING_MB + 40))"

echo "==> Creating writable DMG (${DMG_SIZE_MB} MB)..."
hdiutil create \
  -srcfolder "$STAGING_DIR" \
  -volname "$VOL_NAME" \
  -fs HFS+ \
  -fsargs "-c c=64,a=16,e=16" \
  -format UDRW \
  -size "${DMG_SIZE_MB}m" \
  "$RW_DMG_PATH"

echo "==> Mounting writable DMG to configure Finder layout..."
ATTACH_OUTPUT="$(hdiutil attach -readwrite -noverify -noautoopen "$RW_DMG_PATH")"
DEVICE="$(echo "$ATTACH_OUTPUT" | awk '/\/Volumes\// {print $1; exit}')"
MOUNTED_VOL="$(echo "$ATTACH_OUTPUT" | awk -F'\t' '/\/Volumes\// {print $NF; exit}')"

if [ -z "$DEVICE" ] || [ -z "$MOUNTED_VOL" ]; then
  echo "ERROR: Failed to mount $RW_DMG_PATH" >&2
  exit 1
fi

# Enable custom volume icon bit if SetFile is available
if command -v SetFile >/dev/null 2>&1 && [ -f "$MOUNTED_VOL/.VolumeIcon.icns" ]; then
  SetFile -a C "$MOUNTED_VOL" || true
  SetFile -a V "$MOUNTED_VOL/.VolumeIcon.icns" || true
fi

# Configure Finder window appearance (non-fatal if GUI automation is restricted)
echo "==> Configuring Finder window layout..."
osascript <<APPLESCRIPT || echo "WARN: Finder AppleScript layout skipped (DMG contents remain intact)."
tell application "Finder"
  tell disk "$VOL_NAME"
    open
    set current view of container window to icon view
    set toolbar visible of container window to false
    set statusbar visible of container window to false
    set the bounds of container window to {180, 140, 840, 560}
    set viewOptions to the icon view options of container window
    set arrangement of viewOptions to not arranged
    set icon size of viewOptions to 112
    set text size of viewOptions to 13
    set background picture of viewOptions to file ".background:${BG_FILE}"
    set position of item "zdmcpterm.app" of container window to {180, 210}
    set position of item "Applications" of container window to {480, 210}
    close
    open
    update without registering applications
    delay 1
    close
  end tell
end tell
APPLESCRIPT

sync
sleep 1
echo "==> Detaching $DEVICE..."
hdiutil detach "$DEVICE" || hdiutil detach "$DEVICE" -force

echo "==> Compressing final read-only DMG ($DMG_PATH)..."
hdiutil convert "$RW_DMG_PATH" \
  -format UDZO \
  -imagekey zlib-level=9 \
  -o "$DMG_PATH"

rm -rf "$RW_DMG_PATH" "$STAGING_DIR"

if [ "$SIGN_IDENTITY" != "-" ]; then
  echo "==> Signing DMG with Developer ID..."
  DMG_SIGN_FLAGS=(--force --timestamp)
  if [ "${#SIGN_KEYCHAIN_FLAGS[@]}" -gt 0 ]; then
    DMG_SIGN_FLAGS+=("${SIGN_KEYCHAIN_FLAGS[@]}")
  fi
  codesign "${DMG_SIGN_FLAGS[@]}" --sign "$SIGN_IDENTITY" "$DMG_PATH"
  codesign --verify --verbose=2 "$DMG_PATH"
fi

if [ -n "$NOTARY_PROFILE" ]; then
  echo "==> Submitting DMG to Apple Notary Service (profile: $NOTARY_PROFILE)..."
  xcrun notarytool submit "$DMG_PATH" --keychain-profile "$NOTARY_PROFILE" --wait
  echo "==> Stapling notarization ticket to DMG..."
  xcrun stapler staple "$DMG_PATH"
  xcrun stapler validate "$DMG_PATH"
  echo "==> Verifying Gatekeeper assessment..."
  spctl -a -vv -t open --context context:primary-signature "$DMG_PATH"
elif [ -n "${APPLE_ID:-}" ] && [ -n "${APPLE_TEAM_ID:-}" ] && [ -n "${APPLE_APP_PASSWORD:-}" ]; then
  echo "==> Submitting DMG to Apple Notary Service (Apple ID env vars)..."
  xcrun notarytool submit "$DMG_PATH" \
    --apple-id "$APPLE_ID" \
    --team-id "$APPLE_TEAM_ID" \
    --password "$APPLE_APP_PASSWORD" \
    --wait
  echo "==> Stapling notarization ticket to DMG..."
  xcrun stapler staple "$DMG_PATH"
  xcrun stapler validate "$DMG_PATH"
  echo "==> Verifying Gatekeeper assessment..."
  spctl -a -vv -t open --context context:primary-signature "$DMG_PATH"
else
  echo "==> Skipping notarization (set NOTARY_PROFILE or APPLE_ID/APPLE_TEAM_ID/APPLE_APP_PASSWORD to notarize)."
fi

(cd "$BUILD_DIR" && shasum -a 256 "$DMG_NAME" > "${DMG_NAME}.sha256")
echo "==> SHA-256 checksum:"
cat "${DMG_PATH}.sha256"
echo "==> Finished DMG: $DMG_PATH ($(du -h "$DMG_PATH" | awk '{print $1}'))"
