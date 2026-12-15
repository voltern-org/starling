# Audio and video elements

`<audio>` and `<video>` play WAV, MP3, AVI, WebM and MP4 on the page's frame clock. See [video decoding and presentation](video.md). An undecodable resource fails with `MEDIA_ERR_SRC_NOT_SUPPORTED`.

## Formats

| Content | `canPlayType` | Decodes |
|---|---|---|
| `audio/wav`, `audio/wave`, `audio/x-wav`, `audio/vnd.wave` | `maybe`; `probably` with `codecs` 1 or 3 | RIFF WAVE with integer PCM of 8, 16, 24 or 32 bits, or float of 32 or 64 bits. `WAVE_FORMAT_EXTENSIBLE` uses its sub-format. |
| `video/x-msvideo`, `video/avi`, `video/msvideo` | `maybe`; empty string with a `codecs` parameter | Motion JPEG in AVI, with PCM or float audio. See [video decoding and presentation](video.md). |
| `audio/mpeg`, `audio/mp3` | `maybe`; `probably` with `codecs` mp3 | MPEG-1, MPEG-2 and MPEG-2.5 audio, Layers I, II and III, with constant or variable bitrate. Starling removes the encoder delay and padding that a LAME or Xing header states. Free-format bitrates do not decode. |
| `audio/webm`, `video/webm` | `maybe`; `probably` with supported codecs | Opus audio and 8-bit VP9 profile 0 video (`vp9`, `vp9.0`, or `vp09.00.LL.08` with a supported level). |
| `audio/mp4`, `video/mp4` | `maybe`; `probably` with supported codecs | AAC-LC (`mp4a.40.2`) and 8-bit H.264 (`avc1` with Baseline, Main or High profile and a six-digit hexadecimal suffix). |
| Anything else | empty string | No |

Starling sniffs a resource by its bytes, not its `Content-Type`. An MP3 resource must start with an ID3v2 tag or with two consecutive Layer III frame headers, as the WHATWG MIME Sniffing Standard intends. `Starling.Common.Media.MediaFormats` holds the one table that `canPlayType` reads. Each resource may decode to at most 256 MiB of 32-bit float samples.

WebM and MP4 use managed Mediana decoders. See [segmented playback](media-source.md) and [Clear Key](encrypted-media.md) for the supported subsets.

## Loading

A media element runs the WHATWG HTML media element load algorithm when its `src` changes, when `load()` runs, or when a `<source>` child is inserted into an element without a resource. Resource selection takes `src`, or each `<source>` child in order. It skips a source whose `type` `canPlayType` answers with the empty string, and a source whose fetch or decode fails, with `error` at that `<source>`. When the candidates run out, the element waits for another `<source>` child.

- Requests use the `audio` or `video` request destination, the element's `crossorigin` state and the element's referrer policy.
- WAV, MP3 and [Motion JPEG AVI video without audio](video.md#http-video-plays-while-it-loads) decode as they arrive over HTTP(S). Playback can start once the first audio is in: see [media resources set readiness](#media-resources-set-readiness). The 256 MiB limit applies to the whole stream.
  - The WAV duration comes from the data chunk's size. A size of 0 or 0xFFFFFFFF makes the duration infinite until the fetch ends.
  - The MP3 duration comes from a Xing, Info or VBRI frame count. Without one, the duration is infinite until the fetch ends.
  - While the duration is infinite, `seekable` is the data that arrived.
- A WAV resource of known length is seekable to its whole duration. A seek outside the arrived data ends the part being read and sends an HTTP range request (`Range: bytes=a-b`) from the seek position. When a part ends, the next range request fills the first gap that remains. A server that answers with `200` instead of `206` sends the whole resource again, and the seek waits until that download reaches the position. For other streams, a seek past the arrived data waits for the download.
- Other resources and all `file:`, `data:` and `blob:` URLs decode whole after the fetch ends. The element then goes from `HAVE_NOTHING` to `HAVE_METADATA` to `HAVE_ENOUGH_DATA` in one step. `buffered` and `seekable` are the whole duration. A whole resource keeps whether its response was opaque.
- A streamed fetch that fails after the first audio sets `MEDIA_ERR_NETWORK`, and bad data sets `MEDIA_ERR_DECODE`. Both fire `error` and keep the audio that arrived.
- The load algorithm cancels the fetch of the resource it drops.
- The events are `loadstart`, `durationchange`, `loadedmetadata`, `loadeddata`, `canplay`, `canplaythrough`, `progress` and `suspend`, in that order.
- A media fetch delays the document's `load` event until its first audio is in. `PageSession.Stop` aborts it with `MEDIA_ERR_ABORTED` and fires `abort`.
- After `load`, a live page's settle waits up to 2 s for a stream that has not reached `HAVE_ENOUGH_DATA`, as it waits for `fetch()`. `PageSession.WhenLoadedAsync` then usually returns after `canplaythrough`. A stream that the server holds open returns after those 2 s and keeps loading as the host pumps the page.
- `new Audio(url)` creates an `<audio preload=auto>` element and starts its load.

## Playback follows the frame clock

`play()`, `pause()`, `currentTime`, `playbackRate`, `defaultPlaybackRate`, `volume`, `muted`, `loop`, `autoplay`, `ended`, `played`, `seeking` and `fastSeek()` behave as the WHATWG HTML Standard specifies.

- Each frame moves the position of each playing element by the frame time that passed, times `playbackRate`. The position moves before the frame's animation frame callbacks, so they read the frame's position.
- Playback starts at the first frame after `play()`. Between frames the position does not change.
- The position derives from the frame time and position where playback last started, with elapsed time in whole microseconds. Seeks, loops and rate changes start it again, so frame times do not add rounding error.
- On a `ManualPageClock`, playback moves only when `AdvanceAsync` runs a frame. A stepped session moves page time by at most one second per call, and so does playback. Page time also moves while a stepped load settles, so autoplay media can advance during the load.
- `timeupdate` fires at most every 250 ms of frame time, and at pauses, seeks and the end.
- At the end, a `loop` element seeks to the start. Any other element pauses and fires `ended`.
- A seek to buffered data completes in the next task: `seeking` is true until `timeupdate` and `seeked` fire. A seek outside the buffered data waits at `HAVE_METADATA` until data at the new position arrives, as the WHATWG HTML Standard seek algorithm step 12 requires. A later seek replaces a seek that waits.
- A media element removed from its document pauses.
- `playbackRate` accepts rates from −16 to 16 and throws `NotSupportedError` outside that range.

## Media in frames plays with the page

The media elements of an `iframe` or `<object>` document load and play as the page's do, at every frame depth that Starling paints.

- A frame document fetches its media with its own origin, referrer policy and service worker, as it fetches its images.
- Playback follows the page's frame clock, so a stepped host moves frame media with the page's media.
- `PageSession.Audio` mixes the voices of the page and of each frame document.
- Frame media delays the frame window's `load` event, and so the frame element's `load` and the page's `load`, until its first audio is in, as the WHATWG HTML Standard "the end" step 7 requires. A frame without media, or whose media already has data, fires `load` as before. Removing or navigating the frame ends the wait.
- `PageSession.Stop` aborts frame media fetches as it aborts the page's, with `MEDIA_ERR_ABORTED` and `abort`.
- Removing a frame element, or navigating the frame to another document, follows the WHATWG HTML Standard "destroy a child navigable". By the next frame, the old document's media leaves the mix, its fetches are cancelled, and its elements run no more media tasks.

## Hosts play the audio

Starling plays no sound itself. The host's audio callback pulls the mix with `PageSession.Audio.Read(buffer, sampleRate, channels)`. The buffer is interleaved 32-bit float frames in the device's format, from −1 to 1. Silence fills the parts where no element plays.

```csharp
// In the audio device's callback, on its thread.
session.Audio.Read(interleaved, deviceSampleRate, deviceChannels);
```

- Each frame publishes the elements that play forwards with audio, a volume above 0, `muted` false and an enabled audio track. Pause, mute, a stall and the end take effect at the next frame.
- Between frames, each element's audio continues from where the last read stopped. A cursor more than `PageAudio.ResyncSeconds` (0.25 s) from the element's frame position jumps to it, as after a seek or a loop. A host whose device and frame clocks drift apart hears such a jump.
- `Read` resamples by linear interpolation. Mono plays on every output channel, and stereo becomes mono as the average of both channels. Other channel counts map channel to channel.
- `volume` scales the amplitude linearly. The mix clamps to −1 to 1.
- A `playbackRate` other than 1 changes the pitch: `preservesPitch` has no effect. A negative rate is silent.
- `Read` is safe on any thread. Calls are serialized.

## Captures read the decoded audio

`HtmlMediaElements.CaptureAudio(element, target)` returns a `MediaElementAudioCapture` for the audio track of `captureStream()` (W3C Media Capture from DOM Elements). The caller creates the `AudioCaptureSource` target and disposes the capture.

- Each page frame pushes the frame clock time since the last frame into the target, at the target's sample rate and channel count. The frames hold the media interval the element played in that frame, so `playbackRate` 2 pushes two seconds of media per second.
- `muted` and `volume` do not apply.
- The frames are silent while the element does not play forwards, while no audio track is enabled, and while the resource is not CORS-same-origin. A progressive resource is not CORS-same-origin from the first audio of an opaque response on, also of a range response after a seek. Media Source Extensions and `srcObject` resources are CORS-same-origin.
- One frame pushes at most the target's capacity. After a longer clock gap, only the newest frames are pushed.

## Audio tracks

`audioTracks` lists the audio tracks of the element's resource, as the WHATWG HTML Standard section "Media resources with multiple media tracks" specifies. `AudioTrack`, `AudioTrackList` and `TrackEvent` are exposed in windows.

- A resource with audio has one track. It joins the list before `loadedmetadata`, enabled, and `addtrack` fires at the list with a `TrackEvent`. A Media Source Extensions source lists the track its buffer creates instead; see [Media Source Extensions](media-source.md#audio-tracks).
- The track's `kind` is `"main"`. Its `id`, `label` and `language` are empty, because the supported audio formats carry none.
- Setting `enabled` to a new value fires `change` at the list. With no track enabled, the element plays on in silence from the next frame.
- The load algorithm empties the list without `removetrack`. A track removed this way keeps its `enabled` value.
- A `srcObject` stream exposes each microphone track with its original ID and label. Adding or removing a track fires `addtrack` or `removetrack` on the list. Disabling a track on one element silences it there without changing the source track.
- For `videoTracks`, see [the selected video track](video.md#the-selected-video-track-supplies-the-frames). For `textTracks`, see [Text tracks](text-tracks.md).

## Controls play, seek and mute

An `<audio>` or `<video>` element with a `controls` attribute paints a bar of controls along the bottom of its content box, as the WHATWG HTML Standard section "User interface" allows. Without `controls`, an `<audio>` element is not rendered and a `<video>` element paints no bar.

| Part | Press | Paints |
|---|---|---|
| Play button, at the left | Plays a paused or ended element, or pauses a playing one | A triangle while paused, two bars while playing |
| Timeline, between the buttons | Seeks to the pressed fraction of a finite duration. A drag seeks with each move until the release. | The track, the buffered ranges, the played part in the accent colour and a thumb at the position |
| Readout, after the timeline | Nothing | The elapsed time and the duration, such as `0:05 / 1:30`, or `H:MM:SS` from an hour. Only the elapsed time while the duration is infinite. |
| Mute button, at the right | Mutes or unmutes | A speaker with a sound wave, or with a cross when muted or at volume 0 |

- The bar is 40 CSS px high, or the content box's height when that is lower. A box too narrow for both buttons paints no bar. The readout is 96 CSS px wide and shows only when the timeline keeps 80 CSS px beside it, so a 300 px audio element shows it and a 220 px one does not. A video bar is translucent black over the picture. An audio bar is a light grey pill.
- A press on a video's picture above the bar plays or pauses. A press on the controls selects no text. A `mousedown` listener that calls `preventDefault()` cancels the action.
- Presses and drags reach the controls of media in an `iframe`, through the frame's position and transforms.
- Media with `controls` is focusable and is in the sequential focus order. At the focused element, Space plays or pauses, ArrowLeft and ArrowRight seek 5 s, ArrowUp and ArrowDown change `volume` by 0.1, and M mutes or unmutes, as in Chrome and Firefox. The arrows do not seek at `HAVE_NOTHING`. Keys with Ctrl, Alt or Meta have no action.
- Each action runs the same steps as the matching IDL member, so the element fires the same events.
- The frame paints again when the play state, output volume, duration, buffered data or the position, to a quarter second, changes. The readout moves by whole seconds within that.

## Media resources set readiness

`Starling.Dom.Media.MediaResource` is the one source of an element's duration, `buffered`, `seekable`, decoded audio, audio track and video size. `MediaResource.HasAudioTrack` defaults to true when decoded audio exists at metadata time. A whole fetch gives a `LoadedMedia`. A source that grows, such as a Media Source Extensions source, subclasses `MediaResource`, attaches through `HtmlMediaElements.AttachResource` and calls `HtmlMediaElements.ResourceChanged` after each change. See [Media Source Extensions](media-source.md).

- The ready state follows the WHATWG HTML Standard ready states from the buffered range that holds the position. Five seconds of data past the position, or data to the end of a complete resource, is `HAVE_ENOUGH_DATA`.
- Playback stops at the edge of that range. The element fires `timeupdate` and `waiting`, holds its position and stays unpaused. When data arrives, it fires `canplay` and `playing` and continues.
- Playback ends only when `MediaResource.IsComplete` is true.
- A seek outside the seekable ranges moves to the nearest boundary. A tie favors the current playback position. If no range is seekable, the position stays unchanged.
- If the target is outside the buffered ranges, the element calls `MediaResource.RequestData` and waits for `ResourceChanged`.
- The load algorithm calls `MediaResource.Detach` on the resource it drops.

## Streams from srcObject

`HtmlMediaElements.SetSrcObject(Element, IMediaStreamProvider?)` assigns a live stream, such as a `MediaStream`, as the media provider object and runs the load algorithm. Resource selection then uses the stream instead of `src` and `<source>` children. The host calls `HtmlMediaElements.NoteStreamChanged` when the stream gains a frame or a track, or loses a track. The element follows the Media Capture and Streams specification, section "MediaStreams in Media Elements":

- `currentSrc` is empty, and the stream does not delay the document's `load` event.
- An audio element waits for a live audio track. A video element waits for an active stream and, if it has a video track, a first frame. The element then fires `durationchange`, `resize` for a video, `loadedmetadata`, `loadeddata`, `canplay` and `canplaythrough`, and reaches `HAVE_ENOUGH_DATA`.
- `duration` is positive infinity. `buffered` and `seekable` are empty. `played` is one range from 0 to the position.
- The position moves with the frame clock while the element plays. Writes to `currentTime`, `playbackRate` and `defaultPlaybackRate` are ignored, and both rates read 1.
- `videoWidth` and `videoHeight` are the size of the selected video track's newest frame. A new size fires `resize` and lays the element out again.
- A video ends when the stream becomes inactive. Audio ends when no live audio track remains, even if a video track continues. The element fires `timeupdate`, `pause` if it played, then `ended`. When a live track returns, `autoplay` or a new `play()` call resumes playback.
- Assigning null loads `src` or the `<source>` children again.

`PageSession.Audio` mixes [live microphone tracks](media-capture.md#give-a-stream-to-a-media-element). `preload` and `loop` reflect their attributes, although a stream uses neither.
