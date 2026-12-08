#!/usr/bin/env bash
# tools/run-maui-browser.sh — run the MAUI browser sample on Mac Catalyst.
# Builds it first when it is missing or older than its sources.
#
# Usage: tools/run-maui-browser.sh [--aot]
#   (default)  Release build on CoreCLR, into artifacts/maui-browser/coreclr
#   --aot      Native AOT publish, into artifacts/maui-browser/aot
set -euo pipefail

aot=false
for arg in "$@"; do
    case "$arg" in
        --aot) aot=true ;;
        *) echo "Usage: $0 [--aot]" >&2; exit 2 ;;
    esac
done

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/samples/MauiBrowser/MauiBrowser.csproj"
if $aot; then
    out="$root/artifacts/maui-browser/aot"
else
    out="$root/artifacts/maui-browser/coreclr"
fi
app="$out/Starling.app"
exe="$app/Contents/MacOS/Starling.MauiBrowser"
stamp="$out/.built"
# Outside $out, which a build deletes. Both modes share one lock because they
# share the project's obj folder.
lock="$root/artifacts/maui-browser.lock"

# Hold the lock from the staleness check through the build, so a second run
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

# Any build input newer than the last successful build makes it stale.
stale() {
    [[ -x "$exe" && -f "$stamp" ]] || return 0
    local changed
    changed="$(find \
        "$root/samples/MauiBrowser" "$root/samples/BrowserInput" "$root/src" \
        \( -name bin -o -name obj \) -prune -o \
        -type f -newer "$stamp" -print -quit)"
    [[ -n "$changed" ]] && return 0
    changed="$(find \
        "$root/Directory.Build.props" "$root/Directory.Packages.props" \
        "$root/global.json" "$root/nuget.config" "$root/sixlabors.lic" \
        -newer "$stamp" -print -quit 2>/dev/null || true)"
    [[ -n "$changed" ]]
}

acquire_lock
if stale; then
    # Mark the start so edits made during the build still count as newer.
    started="$(mktemp)"
    # Build into a fresh folder so no files from an earlier bundle remain.
    rm -rf "$out"
    output=(
        -p:OutputPath="$out/"
        -p:AppendTargetFrameworkToOutputPath=false
        -p:AppendRuntimeIdentifierToOutputPath=false
    )
    if $aot; then
        echo "Publishing the MAUI browser sample with Native AOT..."
        dotnet publish "$project" -c Release -p:CreatePackage=false "${output[@]}"
    else
        echo "Building the MAUI browser sample..."
        dotnet build "$project" -c Release "${output[@]}"
    fi
    mv "$started" "$stamp"
fi
release_lock

exec "$exe"
