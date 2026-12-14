# iOS host

A UIKit app for iOS that shows one page drawn by the Starling engine. It calls the engine through the C interface in [starling.h](../../src/Starling.Native/starling.h), and shares `EngineSession.swift` and `FrameLayer.swift` with the [Swift host](../SwiftHost) for macOS.

The toolbar at the bottom of the screen has Back, Forward, an address field, Reload and a keyboard button. Reload becomes Stop while a page loads. The app calls the engine once per frame, every 33 ms, and draws when the page changed.

| Touch | What the page receives |
| --- | --- |
| Tap | A mouse move, press and release at the point |
| Drag | A scroll by the distance the finger moved, which coasts after the finger lifts |
| Keyboard button | Shows or hides the software keyboard. Typed text goes to the focused element. |

The engine does not report when a text field takes focus, so the keyboard does not open by itself. The toolbar moves up with the keyboard, and the page ends above the toolbar.

The app does not have the plugin sidebar, the Model Context Protocol panel or the clipboard commands of the Swift host. A page cannot use `WebAssembly`, because Wasmtime ships no iOS library.

## Show pages on a rotating cube

Start the app with `--cube` to show a rotating cube with one live page on each side, in place of the browser. URLs after `--cube` go to the six sides in turn and repeat. Without URLs, the cube shows six default pages.

| Touch | Result |
| --- | --- |
| Drag | Turns the cube. A thrown cube slows to its own slow rotation. |
| Tap a side | Stops the cube with that side facing you, and pauses the other five pages |
| Drag on the held side | Scrolls its page, which coasts after the finger lifts |
| Tap on the held side | A mouse move, press and release at the point |
| Tap or drag outside the held side | Releases the cube. A coasting page scrolls until it stops, and the paused pages resume. |

```bash
STARLING_IOS_TEAM=<team id> STARLING_IOS_DEVICE=<name or identifier> tools/run-ios-browser.sh --cube https://example.com/ https://www.iana.org/
```

Start the app with `--sphere` in place of `--cube` to show the six pages on a sphere. Each page covers one sixth of the sphere, and the touches are the same.

Both shapes have three effects. The solid bends like jelly when its rate of turn changes or a tap holds or releases it. Flames rise from the borders of the sides. A released page burns away from the bottom and grows back.

Each side is a separate engine session, 400 CSS pixels square. SceneKit draws the cube with each page's latest frame as a texture.

## Fly through hyperbolic space

Start the app with `--hyperbolic` to fly through hyperbolic 3-space. The space is filled with right-angled dodecahedra, eight at each corner, which Euclidean space cannot hold. Each cell has the six live pages on its twelve walls, and orange lines mark its edges. URLs after `--hyperbolic` replace the default pages, as for `--cube`.

| Touch | Result |
| --- | --- |
| Drag | Turns the camera |
| Spread or close two fingers | Flies forward or back |
| Tap | Stops or resumes the slow forward drift |

The pages do not receive touches. The app draws the Klein model of the space, where hyperbolic lines are straight, from a camera at its centre. When the camera leaves a cell, a reflection makes the next cell the central one, so the flight has no end.

## Requirements

- Xcode with the iOS platform, and [XcodeGen](https://github.com/yonaskolb/XcodeGen)
- An Apple developer team that can sign for the device
- A paired device with iOS 17 or later and Developer Mode on

## Run with the script

From the repository root, publish the engine library, build the app, install it and start it:

```bash
STARLING_IOS_TEAM=<team id> STARLING_IOS_DEVICE=<name or identifier> tools/run-ios-browser.sh https://example.com/
```

The URL is optional. `xcrun devicectl list devices` lists device names and identifiers. Unlock the device first.

The library goes to `artifacts/ios-browser/lib` and the app to `artifacts/ios-browser/build`. The script republishes the library when engine source or root build settings change. It generates `IOSHost.xcodeproj` from [project.yml](project.yml) on each run. Xcode signs the app with automatic signing, which can create a provisioning profile in the team's account.

## Build the library yourself

```bash
dotnet publish src/Starling.Native -c Release -r ios-arm64 -p:PublishAotUsingRuntimePack=true -o artifacts/ios-browser/lib
```

`Starling.Native` targets `net11.0`, with no iOS target framework. `PublishAotUsingRuntimePack` lets Native AOT compile such a project for iOS without the iOS workload. The app embeds `libStarling.Native.dylib` in its `Frameworks` folder.
