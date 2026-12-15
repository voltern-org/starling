# Audio and video elements

`<audio>` and `<video>` elements load, decode and play WAV audio. Playback time follows the page's frame clock, so the host decides how fast media plays. Video elements decode Motion JPEG in AVI and paint its frames; see [video decoding and presentation](video.md). An undecodable resource fails with `MEDIA_ERR_SRC_NOT_SUPPORTED`.

## Formats

| Content | `canPlayType` | Decodes |
|---|---|---|
| `audio/wav`, `audio/wave`, `audio/x-wav`, `audio/vnd.wave` | `maybe`; `probably` with `codecs` 1 or 3 | RIFF WAVE with integer PCM of 8, 16, 24 or 32 bits, or float of 32 or 64 bits. `WAVE_FORMAT_EXTENSIBLE` uses its sub-format. |
| `video/x-msvideo`, `video/avi`, `video/msvideo` | `maybe`; empty string with a `codecs` parameter | Motion JPEG in AVI. See [video decoding and presentation](video.md). |
| Anything else | empty string | No |

Starling sniffs a resource by its bytes, not its `Content-Type`. `Starling.Common.Media.MediaFormats` holds the one table that `canPlayType` reads. Each resource may decode to at most 256 MiB of 32-bit float samples.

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
- On a `ManualPageClock`, playback moves only when `AdvanceAsync` runs a frame. A stepped session moves page time by at most one second per call, and so does playback. Page time also moves while a stepped load settles, so autoplay media can advance during the load.
- `timeupdate` fires at most every 250 ms of frame time, and at pauses, seeks and the end.
- At the end, a `loop` element seeks to the start. Any other element pauses and fires `ended`.
- A seek completes in the next task: `seeking` is true until `timeupdate` and `seeked` fire.
- A media element removed from its document pauses.
- `playbackRate` accepts rates from −16 to 16 and throws `NotSupportedError` outside that range.
