#!/bin/bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="$root/artifacts/macos"
app="$output/Windocean Clean.app"
image="$output/Windocean-Clean-macos-arm64.dmg"

if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
    printf '%s\n' 'Build this package on an Apple silicon Mac with Xcode.' >&2
    exit 1
fi
if [[ -n "${WINDOCEAN_NOTARY_PROFILE:-}" && -z "${WINDOCEAN_MAC_SIGN_IDENTITY:-}" ]]; then
    printf '%s\n' 'Set WINDOCEAN_MAC_SIGN_IDENTITY to notarize a signed release.' >&2
    exit 1
fi

version="$(plutil -extract version raw -o - "$root/frontend/package.json")"
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    printf '%s\n' 'The macOS bundle needs a three-part release version.' >&2
    exit 1
fi

swift build --package-path "$root/macos" --configuration release --arch arm64 --product WindoceanMac
products="$(swift build --package-path "$root/macos" --configuration release --arch arm64 --show-bin-path)"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
install -m 755 "$products/WindoceanMac" "$app/Contents/MacOS/WindoceanMac"
install -m 644 "$root/macos/Info.plist" "$app/Contents/Info.plist"
plutil -insert CFBundleShortVersionString -string "$version" "$app/Contents/Info.plist"
plutil -insert CFBundleVersion -string "$version" "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"

icon_work="$(mktemp -d)"
trap 'rm -rf "$icon_work"' EXIT
iconset="$icon_work/Windocean.iconset"
mkdir "$iconset"
for size in 16 32 128 256 512; do
    sips -z "$size" "$size" "$root/frontend/public/apple-touch-icon.png" \
        --out "$iconset/icon_${size}x${size}.png" >/dev/null
    double=$((size * 2))
    sips -z "$double" "$double" "$root/frontend/public/apple-touch-icon.png" \
        --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/Windocean.icns"
if [[ -n "${WINDOCEAN_MAC_SIGN_IDENTITY:-}" ]]; then
    codesign --force --options runtime --timestamp --sign "$WINDOCEAN_MAC_SIGN_IDENTITY" "$app"
else
    codesign --force --sign - "$app"
fi
codesign --verify --strict "$app"

hdiutil create -ov -srcfolder "$app" -volname "Windocean Clean" -format UDZO "$image"
if [[ -n "${WINDOCEAN_MAC_SIGN_IDENTITY:-}" ]]; then
    codesign --force --timestamp --sign "$WINDOCEAN_MAC_SIGN_IDENTITY" "$image"
fi
if [[ -n "${WINDOCEAN_NOTARY_PROFILE:-}" ]]; then
    xcrun notarytool submit "$image" --keychain-profile "$WINDOCEAN_NOTARY_PROFILE" --wait
    xcrun stapler staple "$image"
    xcrun stapler validate "$image"
fi
printf '%s\n' "$app" "$image"
