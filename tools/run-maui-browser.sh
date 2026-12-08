#!/usr/bin/env bash
# tools/run-maui-browser.sh — run the Native AOT build of the MAUI browser sample
# on Mac Catalyst. Publishes it first when it is missing or older than its sources.
#
# Usage: tools/run-maui-browser.sh
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/samples/MauiBrowser/MauiBrowser.csproj"
out="$root/artifacts/maui-browser"
app="$out/Starling.app"
exe="$app/Contents/MacOS/Starling.MauiBrowser"
stamp="$out/.published"
# Outside $out, which a publish deletes.
lock="$root/artifacts/maui-browser.lock"

# Hold the lock from the staleness check through the publish, so a second run
# neither deletes a publish in progress nor starts a duplicate one.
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
            echo "Waiting for another run to finish publishing..."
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

# Any build input newer than the last successful publish makes it stale.
stale() {
    [[ -x "$exe" && -f "$stamp" ]] || return 0
    local changed
    changed="$(find \
        "$root/samples/MauiBrowser" "$root/src" \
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
    echo "Publishing the MAUI browser sample with Native AOT..."
    # Mark the start so edits made during the publish still count as newer.
    started="$(mktemp)"
    # A plain build writes a CoreCLR bundle to the project's bin folder.
    # Publish into a fresh folder so no files from that bundle remain.
    rm -rf "$out"
    dotnet publish "$project" -c Release \
        -p:CreatePackage=false \
        -p:OutputPath="$out/" \
        -p:AppendTargetFrameworkToOutputPath=false \
        -p:AppendRuntimeIdentifierToOutputPath=false
    mv "$started" "$stamp"
fi
release_lock

exec "$exe"
