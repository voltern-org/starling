#!/usr/bin/env bash
set -euo pipefail

# Local packs can contain only the host library.
if [[ -z ${StarlingFontAssets:-} ]]; then exit 0; fi

deps=$1
for rid in linux-x64 linux-arm64 osx-arm64 win-x64; do
    case "$rid" in
        linux-*) name=libstarling_fonts.so ;;
        osx-*) name=libstarling_fonts.dylib ;;
        win-*) name=starling_fonts.dll ;;
    esac
    path="runtimes/$rid/native/$name"
    cmp "$StarlingFontAssets/$rid/$name" "$(dirname "$deps")/$path"
    jq -e --arg path "$path" --arg rid "$rid" \
        'any(.targets[][] | .runtimeTargets[$path]; .rid == $rid and .assetType == "native")' "$deps" >/dev/null
done
