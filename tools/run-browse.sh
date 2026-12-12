#!/usr/bin/env bash
# tools/run-browse.sh — open a page in the terminal with `starling browse`.
# Publishes the tool when it is missing or older than its sources.
#
# Usage: tools/run-browse.sh <url-or-file> [--allow-local-files]
#   url-or-file          URL or file path to open
#   --allow-local-files  let a file: page load files from its own folder
#   Self-contained composite ReadyToRun on CoreCLR, into artifacts/browse
set -euo pipefail

if (( $# == 0 )); then
    echo "Usage: $0 <url-or-file> [--allow-local-files]" >&2
    exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/src/Starling.Headless/Starling.Headless.csproj"
out="$root/artifacts/browse"
exe="$out/starling"
stamp="$out/.composite"
# Outside $out, which a build deletes.
lock="$root/artifacts/browse.lock"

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
    [[ -x "$exe" && -f "$out/starling.r2r.dll" && -f "$stamp" ]] || return 0
    local changed
    changed="$(find "$root/src" \
        \( -name bin -o -name obj \) -prune -o \
        -type f -newer "$stamp" -print -quit)"
    [[ -n "$changed" ]] && return 0
    changed="$(find \
        "$root/tools/run-browse.sh" \
        "$root/Directory.Build.props" "$root/Directory.Packages.props" \
        "$root/global.json" "$root/nuget.config" "$root/sixlabors.lic" \
        "$root/LICENSE" "$root/NOTICE" "$root/THIRD_PARTY_NOTICES.md" \
        -newer "$stamp" -print -quit 2>/dev/null || true)"
    [[ -n "$changed" ]]
}

acquire_lock
if stale; then
    # Mark the start so edits made during the build still count as newer.
    started="$(mktemp)"
    # Build into a fresh folder so no files from an earlier build remain.
    rm -rf "$out"
    echo "Publishing starling with composite ReadyToRun..."
    dotnet publish "$project" -c Release --use-current-runtime --self-contained true \
        -p:PublishAot=false -p:PublishReadyToRun=true -p:PublishReadyToRunComposite=true \
        -p:PublishReadyToRunCrossgen2CompositeExtraArgs=--instruction-set:native \
        -p:ServerGarbageCollection=true -o "$out"
    mv "$started" "$stamp"
fi
release_lock

exec "$exe" browse "$@"
