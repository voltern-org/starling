# Media capture

Page script can capture a `<canvas>` as a video track and read its frames back. Starling follows [Media Capture and Streams](https://w3c.github.io/mediacapture-main/), [Media Capture from DOM Elements](https://w3c.github.io/mediacapture-fromelement/) and [MediaStream Image Capture](https://w3c.github.io/mediacapture-image/) for the members below. There is no camera, microphone, screen or audio source, and no media element plays a stream.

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

## Read frames

`new ImageCapture(track).grabFrame()` resolves with an `ImageBitmap` of the newest frame. Without a frame, it waits for the next one. It rejects with `InvalidStateError` for an ended track and with `UnknownError` when the track ends first. `ImageCapture` exists only in a secure context. `takePhoto`, `getPhotoCapabilities` and `getPhotoSettings` are absent.

An engine host reads frames from `Starling.Html.MediaCapture.MediaStreamTrack`. `Frame` gives the newest `VideoTrackFrame`. `FrameAdded` runs on the page's script thread after each new frame. A frame's `DecodedImage` is straight RGBA8 and immutable. Do not dispose it.

## Streams and tracks

- `MediaStream` takes no argument, another stream or a sequence of tracks. `addTrack`, `removeTrack`, `getTrackById`, `getTracks`, `getVideoTracks`, `getAudioTracks`, `clone` and `active` follow §4.2. `addTrack` and `removeTrack` fire no event.
- `MediaStreamTrack.stop()` ends the track without an `ended` event. `clone()` gives a new track of the same canvas.
- `getSettings()` reports `width` and `height` of the bitmap and `frameRate` when a rate was given. `getCapabilities()` and `getConstraints()` return empty objects. `applyConstraints()` resolves without a change.

## Next work

- `navigator.mediaDevices`, `MediaStreamTrackEvent` and `OverconstrainedError`.
- `HTMLMediaElement.captureStream()` and `srcObject` wait for media playback.
