#!/bin/bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="$root/artifacts/macos"

if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
    printf '%s\n' 'Build this package on an Apple silicon Mac with Xcode.' >&2
    exit 1
fi
if [[ -n "${WINDOCEAN_NOTARY_PROFILE:-}" && -z "${WINDOCEAN_MAC_SIGN_IDENTITY:-}" ]]; then
    printf '%s\n' 'Set WINDOCEAN_MAC_SIGN_IDENTITY to notarize a signed release.' >&2
    exit 1
fi

version="$(plutil -extract version raw -o - "$root/frontend/package.json")"
if [[ ! "$version" =~ ^(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]?)\.(0|[1-9][0-9]?)$ ]]; then
    printf '%s\n' 'The macOS bundle needs a three-part release version.' >&2
    exit 1
fi
IFS=. read -r major minor patch <<< "$version"
if (( major >= 9999 )); then
    printf '%s\n' 'The macOS bundle build number exceeds the supported range.' >&2
    exit 1
fi
build_version="$((major + 1)).$minor.$patch"

swift build --package-path "$root/macos" --configuration release --arch arm64 --product WindoceanMac
products="$(swift build --package-path "$root/macos" --configuration release --arch arm64 --show-bin-path)"
mkdir -p "$output"
work="$(mktemp -d "$output/.package-XXXXXXXX")"
previous="$work/previous.app"
previous_image="$work/previous.dmg"
cleanup() {
    if [[ -e "$previous" || -L "$previous" || -e "$previous_image" || -L "$previous_image" ]]; then
        printf 'Previous release files are available in %s\n' "$work" >&2
    else
        rm -rf -- "$work"
    fi
}
trap cleanup EXIT
app="$work/Windocean Clean.app"
image="$work/Windocean-Clean-macos-arm64.dmg"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
install -m 755 "$products/WindoceanMac" "$app/Contents/MacOS/WindoceanMac"
install -m 644 "$root/macos/Info.plist" "$app/Contents/Info.plist"
plutil -replace CFBundleShortVersionString -string "$version" "$app/Contents/Info.plist"
plutil -replace CFBundleVersion -string "$build_version" "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"

iconset="$work/Windocean.iconset"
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
    # Sign any added nested helpers before signing the enclosing app bundle.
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
    spctl --assess --type open --context context:primary-signature "$image"
fi
app_output="$output/$(basename "$app")"
image_output="$output/$(basename "$image")"
replace_release() {
    if [[ -e "$app_output" || -L "$app_output" ]]; then mv "$app_output" "$previous" || return 1; fi
    if [[ -e "$image_output" || -L "$image_output" ]]; then mv "$image_output" "$previous_image" || return 1; fi
    mv "$app" "$app_output" || return 1
    mv "$image" "$image_output"
}
if ! replace_release; then
    if [[ ! -e "$app" && -e "$app_output" ]]; then mv "$app_output" "$app" || true; fi
    if [[ -e "$previous" || -L "$previous" ]]; then mv "$previous" "$app_output" || true; fi
    if [[ -e "$previous_image" || -L "$previous_image" ]]; then mv "$previous_image" "$image_output" || true; fi
    exit 1
fi
rm -rf -- "$previous" "$previous_image"
printf '%s\n' "$app_output" "$image_output"
