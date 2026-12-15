# Media capture

Page script can capture a `<canvas>` or a host camera as a video track and read its frames back. Starling follows [Media Capture and Streams](https://w3c.github.io/mediacapture-main/), [Media Capture from DOM Elements](https://w3c.github.io/mediacapture-fromelement/) and [MediaStream Image Capture](https://w3c.github.io/mediacapture-image/) for the members below. A host offers cameras only by opt-in. There is no microphone, screen or audio source, and no media element plays a stream.

## Capture a canvas

`canvas.captureStream(frameRequestRate)` returns a `MediaStream` with one `CanvasCaptureMediaStreamTrack`. Each rendering update of the page loop paints the captured canvases after the animation frame callbacks. A paint adds a frame when the canvas bitmap changed and the track requests a frame.

| Rate | When the track requests a frame |
| --- | --- |
| Omitted | At every paint |
| `0` | At creation and after each `requestFrame()` |
| Positive | At creation and each `1 / rate` seconds of page loop time |
| Negative | `captureStream` throws `NotSupportedError` |

- **Origin-clean:** a canvas with content from another origin throws `SecurityError`. A canvas that becomes unclean after capture mutes its tracks and fires `mute`. It adds no frame until a new bitmap makes it clean.
- **Disabled tracks:** with `enabled` false, each frame is opaque black at the canvas size.
- **Context kinds:** frames come from the context's bitmap snapshot. Only the 2D context reports an origin-clean flag. Other contexts count as clean.
- **Pixel budget:** the newest frame of each track is charged to the page's pixel budget. A frame that does not fit is dropped.

## Offer cameras from a host

A page sees no device by default. To offer cameras to the top-level page, set `RenderOptions.MediaCapture` to a `MediaCaptureHost`:

- `VideoInputs` lists the cameras, each a `VideoInputDevice` with a host id, a label and a `VideoCaptureSource`.
- `RequestConsentAsync` asks the user. It receives the page's serialized origin and the device. A false, faulted or canceled task denies the request.
- Call `VideoCaptureSource.PushFrame` from any thread with straight RGBA8 pixels. Starling keeps the image while a page shows it, so do not change or dispose it. Each rendering update gives each live track the newest frame.
- `VideoCaptureSource.InUse` is true while a live track captures the source. `InUseChanged` runs on the script thread, so the host can start and stop the camera.

Frame windows get no cameras. `navigator.mediaDevices` exists only in a secure context.

When the page's script session is disposed, at navigation or when the host closes the page:
- Starling cancels the token of each pending `RequestConsentAsync`.
- It ends every live track without an `ended` event. Script reactions to pending `grabFrame()` calls never run.
- A consent that arrives afterwards opens no camera, even when the host ignores the token.

A frame window that goes away ends its canvas tracks the same way. `InUse` stays true until every clone of a camera track has ended. A clone of an ended track never counts as a user.

| Page call | Result |
| --- | --- |
| `enumerateDevices()` before consent | One `videoinput` with empty `deviceId`, `label` and `groupId` when the host offers a camera, otherwise none |
| `enumerateDevices()` after consent | Every camera, with its label. Ids are keyed hashes of the origin and the host id. The key is random for each `MediaCaptureHost` instance, so neither two origins nor two separate hosts give the same ids. One host instance gives stable ids across navigations. |
| `getUserMedia()` with neither `audio` nor `video` | `TypeError` |
| `getUserMedia({ audio })` | `NotFoundError`: there is no microphone |
| `getUserMedia({ video })` with no camera | `NotFoundError` |
| `getUserMedia({ video: { deviceId: { exact } } })` with no match | A `DOMException` named `OverconstrainedError` |
| Consent denied | `NotAllowedError` |
| Consent granted | A stream with one live video track of the camera. Another `deviceId` value, or `ideal`, prefers the camera and falls back to the first one. |

[Permissions Policy](permissions-policy.md) gates both calls. A blocked `camera` hides cameras and makes `getUserMedia` reject with `NotAllowedError` before the host is asked. The `microphone` policy applies to audio requests.

## Read frames

`new ImageCapture(track).grabFrame()` resolves with an `ImageBitmap` of the newest frame. Without a frame, it waits for the next one. It rejects with `InvalidStateError` for an ended track and with `UnknownError` when the track ends first. `ImageCapture` exists only in a secure context. `takePhoto`, `getPhotoCapabilities` and `getPhotoSettings` are absent.

An engine host reads frames from `Starling.Html.MediaCapture.MediaStreamTrack`. `Frame` gives the newest `VideoTrackFrame`. `FrameAdded` runs on the page's script thread after each new frame. A frame's `DecodedImage` is straight RGBA8 and immutable. Do not dispose it.

## Streams and tracks

- `MediaStream` takes no argument, another stream or a sequence of tracks. `addTrack`, `removeTrack`, `getTrackById`, `getTracks`, `getVideoTracks`, `getAudioTracks`, `clone` and `active` follow §4.2. `addTrack` and `removeTrack` fire no event.
- `MediaStreamTrack.stop()` ends the track without an `ended` event. `clone()` gives a new track of the same canvas.
- `getSettings()` reports `width` and `height` of the bitmap and `frameRate` when a rate was given for a canvas track. For a camera track, it reports `deviceId` and the size of the newest frame. `getCapabilities()` and `getConstraints()` return empty objects. `applyConstraints()` resolves without a change.

## Next work

- Microphones, `devicechange`, `MediaStreamTrackEvent` and the `OverconstrainedError` interface.
- Constraints other than `deviceId`.
- `HTMLMediaElement.captureStream()` and `srcObject` wait for media playback.
