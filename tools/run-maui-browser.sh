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
        -newer "$stamp" -print -quit 2>/dev/null)"
    [[ -n "$changed" ]]
}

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

exec "$exe"
