# Android host

A Kotlin app that shows one page drawn by the Starling engine on Android 11 or later, on arm64. It calls the engine through the C interface in [starling.h](../../src/Starling.Native/starling.h).

The app has an address field and back, forward, reload and stop buttons. A tap clicks, a drag scrolls and a fling coasts on Android's own fling curve. The keyboard button shows the soft keyboard for the page. The engine does not report which element has focus, so the app cannot show the keyboard by itself. A hardware keyboard types into the page too. The system back gesture goes back in the page's history first. The page ends at the keyboard, so the viewport is the part of the page the user sees.

## Run with the script

You need the .NET SDK, an Android SDK with platform 35, an Android NDK, and JDK 17 or 21. Start an arm64 emulator or connect an arm64 device, then run from the repository root:

```bash
ANDROID_HOME=~/Library/Android/sdk ANDROID_NDK_HOME=<ndk folder> JAVA_HOME=<jdk folder> \
    tools/run-android-browser.sh https://example.com/
```

The URL is optional. Set `ANDROID_SERIAL` when more than one device is connected.

The script publishes the engine library, compiles the JNI library, builds a debug APK with Gradle, installs it and starts it. All output goes to `artifacts/android-browser`. The script republishes the engine library when engine source or root build settings change.

Engine errors go to the Android log with the tag `Starling`:

```bash
adb logcat -s Starling
```

## How the app is put together

| Part | File | Job |
|---|---|---|
| Engine library | `libStarling.Native.so` | `src/Starling.Native`, published with Native AOT for `android-arm64`. |
| JNI library | [starling_jni.c](app/src/main/cpp/starling_jni.c) | One JNI function for each `starling.h` call the app uses. |
| Session | [EngineSession.kt](app/src/main/kotlin/dev/starling/androidhost/EngineSession.kt) | Applies a list of inputs, advances the page and renders a frame into a `Bitmap`. |
| Page view | [PageView.kt](app/src/main/kotlin/dev/starling/androidhost/PageView.kt) | Owns the engine thread. Sends touch and keyboard input and draws the frames. |
| Activity | [MainActivity.kt](app/src/main/kotlin/dev/starling/androidhost/MainActivity.kt) | The toolbar and the load state. |

Every engine call blocks, so the page view makes them on one background thread. It makes one call per 16 ms frame while the activity is started. Input that arrives during a slow call waits and merges, so a burst of scroll events costs one call.

The engine paints straight-alpha RGBA. Android draws only premultiplied bitmaps, so the JNI library premultiplies each frame in place.

## What an Android host must do

- Load `libStarling.Native.so` by name with `System.loadLibrary` before any library that depends on it. Android then calls the engine's `JNI_OnLoad`, which gives .NET the Java VM. .NET uses Java classes for TLS and other cryptography on Android.
- Add `libSystem.Security.Cryptography.Native.Android.jar` to the app. The publish step writes it beside the engine library. .NET calls its classes during a TLS handshake.
- Declare the `android.permission.INTERNET` permission.
- Put the NDK's `clang` and `llvm-objcopy` first on `PATH` for `dotnet publish`, and pass `-p:PublishAotUsingRuntimePack=true -p:ObjCopyName=llvm-objcopy`.

## Limits

- Pages have no `WebAssembly` global. The Wasmtime package has no Android library.
- AVIF images do not decode, and an image over the full-size decode limit does not either. Starling has no Android image decoder for them.
- The app has no copy and paste, no MCP server and no plugins.
- The app is built for `arm64-v8a` only.
