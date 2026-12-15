# Audio and video elements

`<audio>` and `<video>` elements load, decode and play WAV and MP3 audio. Playback time follows the page's frame clock. Video elements decode Motion JPEG in AVI and paint its frames. See [video decoding and presentation](video.md). An undecodable resource fails with `MEDIA_ERR_SRC_NOT_SUPPORTED`.

## Formats

| Content | `canPlayType` | Decodes |
|---|---|---|
| `audio/wav`, `audio/wave`, `audio/x-wav`, `audio/vnd.wave` | `maybe`; `probably` with `codecs` 1 or 3 | RIFF WAVE with integer PCM of 8, 16, 24 or 32 bits, or float of 32 or 64 bits. `WAVE_FORMAT_EXTENSIBLE` uses its sub-format. |
| `video/x-msvideo`, `video/avi`, `video/msvideo` | `maybe`; empty string with a `codecs` parameter | Motion JPEG in AVI. See [video decoding and presentation](video.md). |
| `audio/mpeg`, `audio/mp3` | `maybe`; `probably` with `codecs` mp3 | MPEG-1, MPEG-2 and MPEG-2.5 audio, Layers I, II and III, with constant or variable bitrate. Starling removes the encoder delay and padding that a LAME or Xing header states. Free-format bitrates do not decode. |
| Anything else | empty string | No |

Starling sniffs a resource by its bytes, not its `Content-Type`. An MP3 resource must start with an ID3v2 tag or with two consecutive Layer III frame headers, as the WHATWG MIME Sniffing Standard intends. `Starling.Common.Media.MediaFormats` holds the one table that `canPlayType` reads. Each resource may decode to at most 256 MiB of 32-bit float samples.

## Loading

A media element runs the WHATWG HTML media element load algorithm when its `src` changes, when `load()` runs, or when a `<source>` child is inserted into an element without a resource. Resource selection takes `src`, or each `<source>` child in order. It skips a source whose `type` `canPlayType` answers with the empty string, and a source whose fetch or decode fails, with `error` at that `<source>`. When the candidates run out, the element waits for another `<source>` child.

- Requests use the `audio` or `video` request destination, the element's `crossorigin` state and the element's referrer policy.
- Starling fetches the whole resource before it decodes. The element then goes from `HAVE_NOTHING` to `HAVE_METADATA` to `HAVE_ENOUGH_DATA` in one step. `buffered` and `seekable` are the whole duration.
- The events are `loadstart`, `durationchange`, `loadedmetadata`, `loadeddata`, `canplay`, `canplaythrough`, `progress` and `suspend`, in that order.
- A media fetch in flight delays the document's `load` event. `PageSession.Stop` aborts it with `MEDIA_ERR_ABORTED` and fires `abort`.
- `new Audio(url)` creates an `<audio preload=auto>` element and starts its load.

## Playback follows the frame clock

`play()`, `pause()`, `currentTime`, `playbackRate`, `defaultPlaybackRate`, `volume`, `muted`, `loop`, `autoplay`, `ended`, `played`, `seeking` and `fastSeek()` behave as the WHATWG HTML Standard specifies.

- Each frame moves the position of each playing element by the frame time that passed, times `playbackRate`. The position moves before the frame's animation frame callbacks, so they read the frame's position.
- Playback starts at the first frame after `play()`. Between frames the position does not change.
- The position derives from the frame time and position where playback last started, with elapsed time in whole microseconds. Seeks, loops and rate changes start it again, so frame times do not add rounding error.
- On a `ManualPageClock`, playback moves only when `AdvanceAsync` runs a frame. A stepped session moves page time by at most one second per call, and so does playback. Page time also moves while a stepped load settles, so autoplay media can advance during the load.
- `timeupdate` fires at most every 250 ms of frame time, and at pauses, seeks and the end.
- At the end, a `loop` element seeks to the start. Any other element pauses and fires `ended`.
- A seek completes in the next task: `seeking` is true until `timeupdate` and `seeked` fire.
- A media element removed from its document pauses.
- `playbackRate` accepts rates from −16 to 16 and throws `NotSupportedError` outside that range.

## Hosts play the audio

Starling plays no sound itself. The host's audio callback pulls the mix with `PageSession.Audio.Read(buffer, sampleRate, channels)`. The buffer is interleaved 32-bit float frames in the device's format, from −1 to 1. Silence fills the parts where no element plays.

```csharp
// In the audio device's callback, on its thread.
session.Audio.Read(interleaved, deviceSampleRate, deviceChannels);
```

- Each frame publishes the elements that play forwards with audio, a volume above 0 and `muted` false. Pause, mute, a stall and the end take effect at the next frame.
- Between frames, each element's audio continues from where the last read stopped. A cursor more than `PageAudio.ResyncSeconds` (0.25 s) from the element's frame position jumps to it, as after a seek or a loop. A host whose device and frame clocks drift apart hears such a jump.
- `Read` resamples by linear interpolation. Mono plays on every output channel, and stereo becomes mono as the average of both channels. Other channel counts map channel to channel.
- `volume` scales the amplitude linearly. The mix clamps to −1 to 1.
- A `playbackRate` other than 1 changes the pitch: `preservesPitch` has no effect. A negative rate is silent.
- `Read` is safe on any thread. Calls are serialized.

## Media resources set readiness

`Starling.Dom.Media.MediaResource` is the one source of an element's duration, `buffered`, `seekable`, decoded audio and video size. A whole fetch gives a `LoadedMedia`. A source that grows, such as a Media Source Extensions source, subclasses `MediaResource`, attaches through `HtmlMediaElements.AttachResource` and calls `HtmlMediaElements.ResourceChanged` after each change. See [Media Source Extensions](media-source.md).

- The ready state follows the WHATWG HTML Standard ready states from the buffered range that holds the position. Five seconds of data past the position, or data to the end of a complete resource, is `HAVE_ENOUGH_DATA`.
- Playback stops at the edge of that range. The element fires `timeupdate` and `waiting`, holds its position and stays unpaused. When data arrives, it fires `canplay` and `playing` and continues.
- Playback ends only when `MediaResource.IsComplete` is true.
- A seek clamps to the end of the last seekable range.
- The load algorithm calls `MediaResource.Detach` on the resource it drops.
