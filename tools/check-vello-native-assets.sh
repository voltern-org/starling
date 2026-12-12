#!/usr/bin/env bash
# Checks that the Starling.Engine and Starling.any packages carry the
# starling_vello native library for every platform in
# StarlingVelloRuntimeIdentifiers, and that Starling.any's deps.json lists each
# one, so the .NET host loads it.
#
# Usage: tools/check-vello-native-assets.sh <packages-dir> <version>
set -euo pipefail

packages=$1
version=$2
root=$(cd "$(dirname "$0")/.." && pwd)
rids=$(dotnet msbuild "$root/src/Starling.Paint/Starling.Paint.csproj" -getProperty:StarlingVelloRuntimeIdentifiers)

library() {
  case "$1" in
    win-*) echo starling_vello.dll ;;
    osx-*) echo libstarling_vello.dylib ;;
    *) echo libstarling_vello.so ;;
  esac
}

engine="$packages/Starling.Engine.$version.nupkg"
tool="$packages/Starling.any.$version.nupkg"
engine_files=$(unzip -Z1 "$engine")
tool_files=$(unzip -Z1 "$tool")
deps=$(unzip -p "$tool" 'tools/*/any/starling.deps.json')
failed=0

for rid in ${rids//;/ }; do
  file=$(library "$rid")
  if ! grep -qxF "runtimes/$rid/native/$file" <<<"$engine_files"; then
    echo "::error::$(basename "$engine") has no runtimes/$rid/native/$file"
    failed=1
  fi
  if ! grep -qE "^tools/[^/]+/any/runtimes/$rid/native/${file//./\\.}\$" <<<"$tool_files"; then
    echo "::error::$(basename "$tool") has no runtimes/$rid/native/$file"
    failed=1
  fi
  if ! jq -e --arg path "runtimes/$rid/native/$file" --arg rid "$rid" \
      '[.targets[][] | .runtimeTargets? // {} | .[$path]? | select(.rid == $rid and .assetType == "native")] | length == 1' \
      <<<"$deps" >/dev/null; then
    echo "::error::starling.deps.json in $(basename "$tool") does not list runtimes/$rid/native/$file"
    failed=1
  fi
done

if [ "$failed" -ne 0 ]; then
  exit 1
fi
echo "starling_vello is in both packages for: ${rids//;/, }"
