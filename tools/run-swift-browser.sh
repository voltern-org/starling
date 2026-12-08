#!/usr/bin/env bash
# tools/run-swift-browser.sh — run the Swift AppKit sample on macOS arm64.
# Publishes the engine library, the bookmark plugin and the app first when any is missing or older than its sources.
# The sidebar shows the bookmark plugin unless STARLING_PLUGIN_URL or STARLING_PLUGIN_WASM is set.
# Set STARLING_PLUGIN_WASM to the empty string for no sidebar.
#
# Usage: tools/run-swift-browser.sh [url]
#   Engine library (Native AOT)  artifacts/swift-browser/lib
#   Bookmark plugin              samples/WasmDirectPlugin/Plugin/bin/Release/net10.0-netwasm/publish/WasmDirectPlugin.wasm
#   App (Swift release build)    artifacts/swift-browser/build/release/SwiftHost
set -euo pipefail

if (( $# > 1 )) || [[ "${1:-}" == -* ]]; then
    echo "Usage: $0 [url]" >&2
    exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
package="$root/samples/SwiftHost"
out="$root/artifacts/swift-browser"
lib="$out/lib"
build="$out/build"
exe="$build/release/SwiftHost"
lib_stamp="$out/.lib-built"
app_stamp="$out/.app-built"
plugin_project="$root/samples/WasmDirectPlugin/Plugin"
plugin_wasm="$plugin_project/bin/Release/net10.0-netwasm/publish/WasmDirectPlugin.wasm"
plugin_stamp="$out/.plugin-built"
# Outside the folders a build deletes.
lock="$root/artifacts/swift-browser.lock"

# Hold the lock from the staleness checks through the build, so a second run
# neither deletes a build in progress nor starts a duplicate one.
acquire_lock() {
    mkdir -p "$root/artifacts"
    local waiting=false holder
    until mkdir "$lock" 2>/dev/null; do
        holder="$(cat "$lock/pid" 2>/dev/null || true)"
        # The holder writes its pid just after mkdir, so an empty pid is not yet stale.
        if [[ -n "$holder" ]] && ! kill -0 "$holder" 2>/dev/null; then
            # A run that died left the lock. Rename it first so only one run removes it.
            mv "$lock" "$lock.stale.$$" 2>/dev/null && rm -rf "$lock.stale.$$"
            continue
        fi
        if ! $waiting; then
            echo "Waiting for another run to finish building..."
            waiting=true
        fi
        sleep 1
    done
    echo $$ > "$lock/pid"
    trap release_lock EXIT
    trap 'exit 130' INT TERM
}

release_lock() {
    rm -rf "$lock"
    trap - EXIT
}

# True when the stamp is missing or any listed file, or file under a listed folder, is newer.
newer_than() {
    local stamp="$1" changed
    shift
    [[ -f "$stamp" ]] || return 0
    changed="$(find "$@" \( -name bin -o -name obj -o -name .build \) -prune -o \
        -type f -newer "$stamp" -print -quit 2>/dev/null || true)"
    [[ -n "$changed" ]]
}

acquire_lock
mkdir -p "$out"

if [[ ! -f "$lib/libStarling.Native.dylib" ]] || newer_than "$lib_stamp" "$root/src" \
    "$root/Directory.Build.props" "$root/Directory.Packages.props" \
    "$root/global.json" "$root/nuget.config" "$root/sixlabors.lic"; then
    # Mark the start so edits made during the build still count as newer.
    started="$(mktemp)"
    # Publish into a fresh folder so no files from an earlier publish remain.
    rm -rf "$lib"
    echo "Publishing the engine library with Native AOT..."
    dotnet publish "$root/src/Starling.Native" -c Release -r osx-arm64 -o "$lib"
    mv "$started" "$lib_stamp"
fi

# The app links the library and compiles against starling.h, so a new library rebuilds it too.
if [[ ! -x "$exe" ]] || newer_than "$app_stamp" "$package/Sources" "$package/Package.swift" "$lib_stamp"; then
    started="$(mktemp)"
    echo "Building the Swift sample..."
    STARLING_LIB_DIR="$lib" swift build -c release --package-path "$package" --scratch-path "$build"
    mv "$started" "$app_stamp"
fi

default_plugin=false
if [[ -z "${STARLING_PLUGIN_URL+set}" && -z "${STARLING_PLUGIN_WASM+set}" ]]; then
    default_plugin=true
fi
if $default_plugin && { [[ ! -f "$plugin_wasm" ]] || newer_than "$plugin_stamp" "$plugin_project"; }; then
    started="$(mktemp)"
    echo "Publishing the bookmark plugin..."
    dotnet publish "$plugin_project" -c Release
    mv "$started" "$plugin_stamp"
fi
release_lock

if $default_plugin; then
    export STARLING_PLUGIN_WASM="$plugin_wasm"
elif [[ -z "${STARLING_PLUGIN_WASM-unset}" ]]; then
    unset STARLING_PLUGIN_WASM
fi

exec "$exe" "$@"
