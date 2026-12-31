#!/usr/bin/env bash
# tools/run-goo-browser.sh — run the Goo browser sample.
# Builds it first when it is missing or older than its sources.
#
# Usage: tools/run-goo-browser.sh [--aot]
#   (default)  Release build on CoreCLR, into artifacts/goo-browser/coreclr
#   --aot      Native AOT publish, into artifacts/goo-browser/aot
set -euo pipefail

aot=false
for arg in "$@"; do
    case "$arg" in
        --aot) aot=true ;;
        *) echo "Usage: $0 [--aot]" >&2; exit 2 ;;
    esac
done

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/samples/GooBrowser/GooBrowser.csproj"
if $aot; then
    out="$root/artifacts/goo-browser/aot"
else
    out="$root/artifacts/goo-browser/coreclr"
fi
exe="$out/Starling.GooBrowser"
stamp="$out/.built"
metal="$root/artifacts/goo-metal/source/Goo/bin/Release/net11.0/Goo.dll"
# Outside $out, which a build deletes. Both modes share one lock because they
# share the project's obj folder.
lock="$root/artifacts/goo-browser.lock"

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
    if [[ "$OSTYPE" == darwin* && -f "$metal" ]]; then
        [[ -f "$out/.local-metal" && ! "$metal" -nt "$stamp" ]] || return 0
    elif [[ -f "$out/.local-metal" ]]; then
        return 0
    fi
    local changed dirs=() dir
    for dir in "$root/samples/GooBrowser" "$root/samples/BrowserInput" "$root/src"; do
        [[ -d "$dir" ]] && dirs+=("$dir")
    done
    changed="$(find "${dirs[@]}" \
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
    # Build into a fresh folder so no files from an earlier build remain.
    rm -rf "$out"
    if $aot; then
        echo "Publishing the Goo browser sample with Native AOT..."
        dotnet publish "$project" -c Release -p:PublishAot=true -o "$out"
    else
        echo "Building the Goo browser sample..."
        dotnet build "$project" -c Release -o "$out"
    fi
    if [[ "$OSTYPE" == darwin* && -f "$metal" ]]; then
        touch "$out/.local-metal"
    fi
    mv "$started" "$stamp"
fi
release_lock

exec "$exe"
