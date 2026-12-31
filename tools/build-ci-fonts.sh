#!/usr/bin/env bash
set -euo pipefail

case "$RUNNER_OS-$RUNNER_ARCH" in
    Linux-X64)
        asset=linux-x86_64.tar.gz
        hash=0c5e90877eda2a174500dbe02f37b35b0c5e771a7e60919b3eb42cb517fd7e84
        library=libstarling_fonts.so ;;
    Linux-ARM64)
        asset=linux-arm64.tar.gz
        hash=68a0dd09f4386ee8a39c4120857e015fc94afa1830ca98341bb7a0fb294b2249
        library=libstarling_fonts.so ;;
    macOS-ARM64)
        asset=macos-arm64.tar.gz
        hash=d480f13c805a11a829297fd5dcc9cb0cef71fbcbbacae87725dd3edaabdbe566
        library=libstarling_fonts.dylib ;;
    Windows-X64)
        asset=windows-x86_64.zip
        hash=5a1b0c39c73243f5371d05e60f9f9880255f1d8e3b5069a86c4c77f4bf81b914
        library=starling_fonts.dll ;;
    *) echo "Unsupported runner: $RUNNER_OS-$RUNNER_ARCH" >&2; exit 1 ;;
esac

dir=$(cd "$RUNNER_TEMP" && mktemp -d "$PWD/blood.XXXXXXXX")
(
    cd "$dir"
    curl -fsSL --retry 3 "https://github.com/anomalyco/blood/releases/download/v0.0.25/blood-0.0.25-$asset" -o "$asset"
    if [[ $RUNNER_OS == macOS ]]; then
        echo "$hash  $asset" | shasum -a 256 -c -
    else
        echo "$hash  $asset" | sha256sum -c -
    fi
    if [[ $asset == *.zip ]]; then unzip -q "$asset"; else tar xzf "$asset"; fi
)
PATH="$dir:$PATH" sh src/Starling.Paint/BloodFonts/build.sh "$dir/$library"
if [[ $RUNNER_OS == Windows ]]; then dir=$(cygpath -w "$dir"); fi
echo "StarlingFontLibrary=$dir/$library" >> "$GITHUB_ENV"
