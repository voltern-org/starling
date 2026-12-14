#!/usr/bin/env bash
# tools/run-ios-browser.sh — run the Swift UIKit sample on an iPhone or iPad.
# Publishes the engine library when it is missing or older than its sources, then builds, installs and starts the app.
#
# Usage: STARLING_IOS_TEAM=<team id> STARLING_IOS_DEVICE=<name or identifier> tools/run-ios-browser.sh [url | --cube [url ...] | --sphere [url ...] | --hyperbolic [url ...]]
#   --cube shows a rotating cube with a page on each side, in place of the browser. --sphere shows a sphere.
#   --hyperbolic flies through hyperbolic space with the pages on the walls of its cells.
#   Engine library (Native AOT)  artifacts/ios-browser/lib
#   App (Xcode release build)    artifacts/ios-browser/build/Build/Products/Release-iphoneos/Starling.app
set -euo pipefail

if [[ "${1:-}" != --cube && "${1:-}" != --sphere && "${1:-}" != --hyperbolic ]] && { (( $# > 1 )) || [[ "${1:-}" == -* ]]; }; then
    echo "Usage: STARLING_IOS_TEAM=<team id> STARLING_IOS_DEVICE=<name or identifier> $0 [url | --cube [url ...] | --sphere [url ...] | --hyperbolic [url ...]]" >&2
    exit 2
fi
: "${STARLING_IOS_TEAM:?Set STARLING_IOS_TEAM to an Apple developer team ID.}"
: "${STARLING_IOS_DEVICE:?Set STARLING_IOS_DEVICE to a device name or identifier from: xcrun devicectl list devices}"

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
sample="$root/samples/IOSHost"
out="$root/artifacts/ios-browser"
lib="$out/lib"
lib_stamp="$out/.lib-built"
app="$out/build/Build/Products/Release-iphoneos/Starling.app"
bundle_id="dev.starling.ioshost"

mkdir -p "$out"

stale="$(find "$root/src" "$root/Directory.Build.props" "$root/Directory.Packages.props" \
    "$root/global.json" "$root/nuget.config" "$root/sixlabors.lic" \
    \( -name bin -o -name obj \) -prune -o -type f -newer "$lib_stamp" -print -quit 2>/dev/null || true)"
if [[ ! -f "$lib/libStarling.Native.dylib" || ! -f "$lib_stamp" || -n "$stale" ]]; then
    # Mark the start so edits made during the build still count as newer.
    started="$(mktemp)"
    # Publish into a fresh folder so no files from an earlier publish remain.
    rm -rf "$lib"
    # A project with no iOS target framework compiles for iOS only from the runtime pack.
    dotnet publish "$root/src/Starling.Native" -c Release -r ios-arm64 \
        -p:PublishAotUsingRuntimePack=true -o "$lib"
    mv "$started" "$lib_stamp"
fi

xcodegen generate --spec "$sample/project.yml" --quiet
xcodebuild -project "$sample/IOSHost.xcodeproj" -scheme IOSHost -configuration Release \
    -destination generic/platform=iOS -derivedDataPath "$out/build" \
    STARLING_LIB_DIR="$lib" DEVELOPMENT_TEAM="$STARLING_IOS_TEAM" \
    -allowProvisioningUpdates -quiet build

xcrun devicectl device install app --device "$STARLING_IOS_DEVICE" "$app"
xcrun devicectl device process launch --device "$STARLING_IOS_DEVICE" --terminate-existing \
    "$bundle_id" "$@"
