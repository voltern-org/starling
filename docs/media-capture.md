# Media capture

Page script can capture a `<canvas>` or a host camera as a video track, or a host microphone as an audio track. Starling follows [Media Capture and Streams](https://w3c.github.io/mediacapture-main/), [Media Capture from DOM Elements](https://w3c.github.io/mediacapture-fromelement/) and [MediaStream Image Capture](https://w3c.github.io/mediacapture-image/) for the members below. A host offers cameras and microphones only by opt-in. Media elements can play streams through `srcObject`. There is no screen source.

## Capture media playback

`video.captureStream()` returns an empty stream before metadata arrives. It adds a track for the selected video, even if the element is hidden. Pausing or seeking mutes the track and keeps its last frame. A cross-origin video without CORS approval supplies no frames. Deselecting the video track, replacing the source or ending playback ends the captured track and its clones before the stream removes the track. Selecting a track again or replaying the video adds a new track.

`audio.captureStream()` and `video.captureStream()` capture enabled decoded audio as 48 kHz stereo. Playback rate changes the timing by linear resampling. Volume and muting on the element affect only its speakers. Paused, stalled, reversed and opaque resources supply silence. Disabling an audio track ends its captured track. Enabling it again adds a new one. Audio from a `MediaStream` provider is not captured.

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

## Offer cameras and microphones from a host

A page sees no device by default. To offer devices to the top-level page, set `RenderOptions.MediaCapture` to a `MediaCaptureHost`:

- `VideoInputs` lists the cameras, each a `VideoInputDevice` with a host id, a label and a `VideoCaptureSource`.
- `AudioInputs` lists the microphones, each an `AudioInputDevice` whose `AudioCaptureSource` has a fixed sample rate, channel count and capacity in frames.
- `RequestConsentAsync` asks the user once per `getUserMedia()` call. Its request holds the page's serialized origin, and the `Camera` and `Microphone` the call asked for; at least one is set. A false, faulted or canceled task denies the whole request.
- Call `VideoCaptureSource.PushFrame` from any thread with straight RGBA8 pixels. Starling keeps the image while a page shows it, so do not change or dispose it. Each rendering update gives each live track the newest frame.
- Call `AudioCaptureSource.PushSamples` from any thread with whole frames of interleaved 32-bit floats from -1 to 1. The source keeps the newest frames up to its capacity.
- The host calls `End()` on a source, from any thread, when its device is gone for good. At the next rendering update, each live track of the source ends and fires a trusted `ended` event. A source never restarts, so a device that returns needs a new source.
- `InUse` on either source is true while a live track captures it. `InUseChanged` runs on the script thread, so the host can start and stop the camera.

Frame windows get no cameras. `navigator.mediaDevices` exists only in a secure context.

When the page's script session is disposed, at navigation or when the host closes the page:
- Starling cancels the token of each pending `RequestConsentAsync`.
- It ends every live track without an `ended` event. Script reactions to pending `grabFrame()` calls never run.
- A consent that arrives afterwards opens no camera, even when the host ignores the token.

A frame window that goes away ends its canvas tracks the same way. `InUse` stays true until every clone of a camera track has ended. A clone of an ended track never counts as a user.

| Page call | Result |
| --- | --- |
| `enumerateDevices()` before consent | Microphones, then cameras. For each kind the host offers, one entry with empty `deviceId`, `label` and `groupId` |
| `enumerateDevices()` after consent for a kind | Every device of that kind, with its label. Ids are keyed hashes of the origin and the host id. The key is random for each `MediaCaptureHost` instance, so neither two origins nor two separate hosts give the same ids. One host instance gives stable ids across navigations. |
| `getUserMedia()` with neither `audio` nor `video` | `TypeError` |
| `getUserMedia({ audio })` with no microphone | `NotFoundError` |
| `getUserMedia({ video })` with no camera | `NotFoundError` |
| Required constraints that no device of a kind meets | `OverconstrainedError`, whose `constraint` names a required constraint that every device failed |
| Consent denied | `NotAllowedError` |
| Consent granted | A stream with a live audio track, then a live video track, for each requested kind. Each kind gets the device that [constraints](#constraints) select. |

[Permissions Policy](permissions-policy.md) gates both calls. A blocked `camera` or `microphone` hides that kind and makes a `getUserMedia` call that asks for it reject with `NotAllowedError` before the host is asked.

`enumerateDevices()` and device selection for `getUserMedia()` wait until the document is visible. After consent, Starling waits for the host view to have system focus before opening the devices.

## Device changes

The host calls `MediaCaptureHost.NotifyDevicesChanged()` from any thread after `VideoInputs` or `AudioInputs` changes. Starling copies the device lists so the host can reuse them. Starling then runs the §9.2 device change notification steps in a task on each page's event loop:

- The page's list before and after the change is built as `enumerateDevices()` builds it now. When both lists are equal, nothing fires. So a change the page may not see fires nothing: a second camera before consent, or a kind that Permissions Policy blocks. Consent alone fires nothing too.
- Otherwise `navigator.mediaDevices` fires a trusted `DeviceChangeEvent` named `devicechange`. Its `devices` is the new list, as a frozen array that is the same object each time.
- `ondevicechange` and `new DeviceChangeEvent(type, { devices })` work as specified. `userInsertedDevices` is absent.
- A hidden page compares the current list with the last list when it becomes visible again. A page that went away gets no event.

## Constraints

Starling applies the Media Capture and Streams §3 constrainable pattern (Editor's Draft) to `deviceId`, `groupId`, `width`, `height`, `aspectRatio`, `frameRate`, `sampleRate`, `sampleSize` and `channelCount`. `getSupportedConstraints()` lists these. Other members are ignored, as the spec requires for unsupported properties, even when they are required.

- Each source has one settings dictionary. A camera's settings come from `VideoInputDevice.Format` (width, height and frame rate) when the host sets it, and otherwise from the size of the newest frame. A microphone's settings are its sample rate, its channel count and a sample size of 32. `deviceId` and `groupId` are the exposed ids.
- `getUserMedia` selects, for each kind, the first device with the smallest fitness distance. A device fails when a `min`, `max` or `exact` member does not hold, or when the setting is missing. Each `advanced` set that some remaining device meets narrows the choice, and bare values in it are exact. In the basic set, bare values are ideal.
- A constraint of the other kind, such as `frameRate` for audio, adds no distance unless it is required. A required one fails every device.
- `getSettings()` reports the settings, with `aspectRatio` rounded to ten decimal places. `getCapabilities()` reports each camera or microphone setting as a range of one value. A canvas track reports none. `InputDeviceInfo.getCapabilities()` reports the same after consent.
- `getConstraints()` returns the constraints the track started with or last applied, with only the supported members. A bare sequence of one string is returned as that string.
- `applyConstraints()` settles in a task. It resolves when the source meets the constraints, and the constraints then replace the current ones. The settings never change. Otherwise it rejects with `OverconstrainedError` and keeps the current constraints. On an ended track, it resolves and changes nothing.
- `new OverconstrainedError(constraint, message)` creates the error. It inherits from `DOMException` and exists only in windows.

## Read microphone samples

A host consumer, such as an audio mixer, finds the tracks with `MediaStreamTrack.TracksOf(document)`. It reads a `MicrophoneMediaStreamTrack` with `Read(Span<float>)`, which copies whole frames captured since the last read. `SampleRate` and `Channels` give the format. Each track, and each clone, reads from its own position, starting with the samples pushed after it started. A disabled track reads silence, and an ended track reads nothing. `getSettings()` reports the [constraint](#constraints) settings.

## Record an audio or video track

`MediaRecorder` records one live audio track as a 16-bit integer PCM WAVE file. The track can come from a media element or a microphone. Recording a microphone requires the host's `getUserMedia()` consent. See [MediaStream Recording](https://w3c.github.io/mediacapture-record/).

```js
const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
const recorder = new MediaRecorder(stream);
const chunks = [];
recorder.ondataavailable = (e) => chunks.push(e.data);
recorder.onstop = () => { audio.srcObject = new Blob(chunks, { type: recorder.mimeType }); };
recorder.start();
```

- **Formats:** `isTypeSupported()` returns true for `""`, `audio/wav`, `audio/wav;codecs=pcm` and `video/x-msvideo`. The constructor rejects WebM, Ogg and MP4. It defers codecs outside the synchronously exposed set to `start()`, which accepts integer PCM and Motion JPEG. Unsupported combinations fire `error` with `NotSupportedError`, then `stop`.
- **Tracks:** `start()` requires one live audio track, one live video track or one of each. Video recording needs the canvas JPEG encoder.
- **Video:** `video/x-msvideo;codecs=mjpeg` records Motion JPEG AVI at the track's frame rate or 30 fps by default. A cached frame starts at `start()`, not at its original capture time. Missing slots repeat the previous frame. Video-only recordings repeat at most 60 seconds per gap. Paused time contributes no frames. The first frame determines the header dimensions. A single Blob has exact sizes and frame counts. Multiple chunks use open sizes. The writer omits the `idx1` index.
- **Video with audio:** `video/x-msvideo;codecs="mjpeg,pcm"` adds a 16-bit PCM stream to the AVI. Audio starts with the first video frame. A timeslice uses the longer stream.
- **Audio only:** each Blob has the type `audio/wav;codecs=pcm` unless the page named a codec. The first Blob starts with the WAVE header at the track's sample rate and channel count. When the recording ends in one Blob, the header holds exact sizes. Otherwise its sizes are left open, and the Blobs joined in order form one WAVE file that Starling's decoder reads to its end.
- **Timing:** the recording starts with the samples pushed after `start()`. It reads the source at each rendering update, so it keeps up when the source's capacity covers one update. `timeslice` delivers a Blob at the first rendering update after that much audio. `timecode` is 0 for the first Blob and the recording time of its first sample after that.
- **Pause and mute:** the recorder drops samples captured while paused. It records silence while the track is disabled, even between rendering updates.
- **End:** `stop()`, the end of all recorded tracks, or a track set change ends the recording with a last `dataavailable` and `stop`. A track set change fires `error` with `InvalidModificationError` first. These events can arrive after another `start()` without stopping the new recording.
- **Bitrate:** `bitsPerSecond` overrides individual targets. A single track gets the full target. With both tracks, audio gets half up to 128000 bits per second. Video gets the rest. These targets do not change the PCM or Motion JPEG output.

## Read frames

`new ImageCapture(track).grabFrame()` resolves with an `ImageBitmap` of the newest frame. Without a frame, it waits for the next one. It rejects with `InvalidStateError` for an ended track and with `UnknownError` when the track ends first. `ImageCapture` exists only in a secure context. `takePhoto`, `getPhotoCapabilities` and `getPhotoSettings` are absent.

An engine host reads frames from `Starling.Html.MediaCapture.MediaStreamTrack`. `Frame` gives the newest `VideoTrackFrame`. `FrameAdded` runs on the page's script thread after each new frame. A frame's `DecodedImage` is straight RGBA8 and immutable. Do not dispose it.

## Give a stream to a media element

`video.srcObject` and `audio.srcObject` store a `MediaStream`, a `MediaSource`, a `MediaSourceHandle` or a `Blob`, or null. Another value throws `TypeError`. The getter returns the stored object. A `MediaSource` or `MediaSourceHandle` loads at once; see [Media Source Extensions](media-source.md).

- A `MediaStream` is the element's resource. [Streams from srcObject](media.md#streams-from-srcobject) describes how the element loads and plays it.
- The stream's frames, added and removed tracks and ended tracks update the element on the script thread. A `<video>` shows the newest frame of its [selected video track](video.md#the-selected-video-track-supplies-the-frames), which is the first video track unless script selects another. `videoWidth` and `videoHeight` give that frame's size, and keep the last size after the track ends.
- `MediaStreamElements.CurrentVideoFrame(stream)` gives an engine host the newest frame of the first live video track. `HasVideoTrack(stream)` tells whether a live video track exists.
- A `Blob` loads directly from its bytes. `currentSrc` stays empty. An unsupported format fails without loading `src`.
- `PageSession.Audio` mixes live, enabled microphone tracks at the element's volume. Each clone plays independently. After a track is enabled again, the first audio read starts at the newest sample. Paused or muted elements produce silence.

## Streams and tracks

- `MediaStream` takes no argument, another stream or a sequence of tracks. `addTrack`, `removeTrack`, `getTrackById`, `getTracks`, `getVideoTracks`, `getAudioTracks`, `clone` and `active` follow §4.2. `onaddtrack` and `onremovetrack` receive `MediaStreamTrackEvent` objects. Script calls to `addTrack` and `removeTrack` fire no event.
- `MediaStreamTrack.stop()` ends the track without an `ended` event. A track whose source ends fires `ended`. `onended`, `onmute` and `onunmute` work. `clone()` gives a new track of the same canvas.
- A canvas track's settings are the size of the bitmap, and `frameRate` when a rate was given. [Constraints](#constraints) describes the other members.

## Next work

- `DeviceChangeEvent.userInsertedDevices`.
- Script access to microphone samples, which needs Web Audio.
- Constraints on `facingMode`, `resizeMode`, `echoCancellation`, `autoGainControl`, `noiseSuppression` and `latency`, and sources with more than one settings dictionary.
- Recording multiple tracks of one kind, compressed audio and other video containers.
