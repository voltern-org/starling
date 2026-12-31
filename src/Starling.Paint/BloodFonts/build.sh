#!/bin/sh
set -eu

case "$(blood version)" in
    'blood 0.0.25 '*) ;;
    *) echo 'Install Blood 0.0.25 or set StarlingFontLibrary. See docs/development.md.' >&2; exit 1 ;;
esac

src=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$(dirname "$1")"
output=$(cd "$(dirname "$1")" && pwd)/$(basename "$1")
work=$(mktemp -d "$(dirname "$output")/build.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
cd "$work"
cp -R "$src/bridge" "$src/workspace.blood" "$src/package.lock" "$src/"*.patch .

git clone -q https://tangled.org/rockorager.dev/fibrin fibrin
git -C fibrin checkout -q --detach ae37ad24cc92e8dc81012828b6f8009e7d03afa7
git -C fibrin apply ../fibrin.patch
mv fibrin/workspace.blood fibrin/workspace.orig
git clone -q https://github.com/adonm/blood-font-raster.git raster
git -C raster checkout -q --detach b82c91bd1d6804e1a27742519d367b1ade93e523
git -C raster apply ../raster.patch
mv raster/package.lock raster/orig.lock
blood pkg fetch
cmp package.lock "$src/package.lock"
library=$(basename "$output")
BLOOD_CPU=generic blood build bridge --release --emit cdylib -o "$library"
mv "$library" "$output"
