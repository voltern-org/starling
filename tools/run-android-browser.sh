#!/usr/bin/env bash
# tools/run-android-browser.sh — run the Kotlin sample on an arm64 Android device or emulator.
# Publishes the engine library when it is missing or older than its sources, then builds, installs and starts the app.
#
# Usage: ANDROID_HOME=<sdk> ANDROID_NDK_HOME=<ndk> tools/run-android-browser.sh [url]
#   Engine library (Native AOT)  artifacts/android-browser/jniLibs/arm64-v8a/libStarling.Native.so
#   App (Gradle debug build)     artifacts/android-browser/build/outputs/apk/debug/app-debug.apk
# Set ANDROID_SERIAL to pick one of several devices. Gradle needs JDK 17 or 21 in JAVA_HOME.
set -euo pipefail

if (( $# > 1 )) || [[ "${1:-}" == -* ]]; then
    echo "Usage: ANDROID_HOME=<sdk> ANDROID_NDK_HOME=<ndk> $0 [url]" >&2
    exit 2
fi
: "${ANDROID_HOME:?Set ANDROID_HOME to the Android SDK folder.}"
: "${ANDROID_NDK_HOME:?Set ANDROID_NDK_HOME to an Android NDK folder.}"

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
sample="$root/samples/AndroidHost"
out="$root/artifacts/android-browser"
publish="$out/publish"
jni="$out/jniLibs/arm64-v8a"
lib_stamp="$out/.lib-built"
apk="$out/build/outputs/apk/debug/app-debug.apk"
package="dev.starling.androidhost"

toolchain="$(echo "$ANDROID_NDK_HOME"/toolchains/llvm/prebuilt/*/bin)"
if [[ ! -x "$toolchain/clang" ]]; then
    echo "No clang in $ANDROID_NDK_HOME/toolchains/llvm/prebuilt." >&2
    exit 1
fi
adb="$ANDROID_HOME/platform-tools/adb"
[[ -x "$adb" ]] || adb=adb

mkdir -p "$jni" "$out/libs"

stale="$(find "$root/src" "$root/Directory.Build.props" "$root/Directory.Packages.props" \
    "$root/global.json" "$root/nuget.config" "$root/sixlabors.lic" \
    \( -name bin -o -name obj \) -prune -o -type f -newer "$lib_stamp" -print -quit 2>/dev/null || true)"
if [[ ! -f "$jni/libStarling.Native.so" || ! -f "$lib_stamp" || -n "$stale" ]]; then
    # Mark the start so edits made during the build still count as newer.
    started="$(mktemp)"
    # Publish into a fresh folder so no files from an earlier publish remain.
    rm -rf "$publish"
    echo "Publishing the engine library with Native AOT..."
    # A project with no Android target framework compiles for Android only from the runtime pack.
    # Native AOT links with the clang and llvm-objcopy on PATH, which must be the NDK's.
    PATH="$toolchain:$PATH" dotnet publish "$root/src/Starling.Native" -c Release -r android-arm64 \
        -p:PublishAotUsingRuntimePack=true -p:ObjCopyName=llvm-objcopy \
        --artifacts-path "$out/dotnet" -o "$publish"
    cp "$publish/libStarling.Native.so" "$jni/"
    cp "$publish/libSystem.Security.Cryptography.Native.Android.jar" "$out/libs/"
    mv "$started" "$lib_stamp"
fi

# The JNI library links the engine library and compiles against starling.h.
source="$sample/app/src/main/cpp/starling_jni.c"
if [[ ! -f "$jni/libstarling_jni.so" || "$source" -nt "$jni/libstarling_jni.so" \
    || "$lib_stamp" -nt "$jni/libstarling_jni.so" ]]; then
    "$toolchain/clang" --target=aarch64-linux-android30 -shared -fPIC -O2 -Wall -Wextra -Wno-unused-parameter \
        -I "$root/src/Starling.Native" "$source" -o "$jni/libstarling_jni.so" \
        -L "$jni" -lStarling.Native -ljnigraphics \
        -Wl,-soname,libstarling_jni.so -Wl,-z,max-page-size=16384
fi

"$sample/gradlew" --project-dir "$sample" --quiet assembleDebug

"$adb" install -r "$apk"
# adb joins its arguments into one line for the device shell, so quote the URL for that shell.
url="${1:-}"
"$adb" shell am start -S -n "$package/.MainActivity" ${url:+-d "'${url//\'/\'\\\'\'}'"}
