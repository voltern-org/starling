# Media Source Extensions

Script can stream MPEG audio, WebM and fragmented MP4 into an `<audio>` or `<video>` element. Starling implements a subset of [Media Source Extensions](https://www.w3.org/TR/media-source-2/) (MSE).

## Supported types

| Type | `isTypeSupported()` |
| --- | --- |
| `audio/mpeg`, in any letter case | `true` |
| `audio/mpeg` with any parameter, such as `codecs="mp3"` | `false`. The byte stream format forbids the `codecs` parameter. |
| `audio/webm; codecs="opus"`, `audio/mp4; codecs="mp4a.40.2"` | `true` |
| `video/webm; codecs="vp9"` or `video/webm; codecs="vp9, opus"` | `true`. VP9 profile 0 strings such as `vp09.00.10.08` also work. |
| `video/mp4; codecs="avc1.42C00A"` or `video/mp4; codecs="avc1.42C00A, mp4a.40.2"` | `true`. Use a supported H.264 profile and level. |
| WebM and MP4 without explicit codecs, raw AAC, WAV | `false` |

`navigator.mediaCapabilities.decodingInfo()` with `type: "media-source"` answers from the same check. See [media capabilities](media-capabilities.md).

## Attach a source

```js
const ms = new MediaSource();
audio.src = URL.createObjectURL(ms);
ms.addEventListener('sourceopen', () => {
  const sb = ms.addSourceBuffer('audio/mpeg');
  sb.appendBuffer(bytes);
});
```

- `URL.createObjectURL(mediaSource)` adds a `blob:` URL that only a media element resolves. `fetch()` of that URL fails with a network error.
- `video.srcObject = mediaSource` attaches a window's source without a URL. Setting `srcObject` to another value or null closes it.
- A media element that loads the URL attaches the source and fires `sourceopen`. A source that is already attached fails the load with `MEDIA_ERR_SRC_NOT_SUPPORTED`.
- When the element loads another resource, the source closes and fires `sourceclose`.

## Stream from a dedicated worker

```js
// worker.js
const ms = new MediaSource();
postMessage(ms.handle, [ms.handle]);
ms.addEventListener('sourceopen', () => ms.addSourceBuffer('audio/mpeg').appendBuffer(bytes));

// page
worker.onmessage = (e) => { audio.srcObject = e.data; };
```

- `MediaSource.canConstructInDedicatedWorker` is `true`. `MediaSource`, `SourceBuffer`, `SourceBufferList` and `MediaSourceHandle` exist in dedicated workers. `handle` exists only on a worker's `MediaSource` and returns the same object on every read.
- A `MediaSourceHandle` can be transferred with `postMessage`, once. Transferring it again, or after it was assigned to `srcObject`, throws `DataCloneError`. Cloning it without transfer also throws `DataCloneError`.
- A worker's source attaches only through its handle and only once. A worker source's object URL, or a handle that was transferred away or already used, fails the load with `MEDIA_ERR_SRC_NOT_SUPPORTED`.
- The source's events and buffer work run on the worker's thread. The element reads the buffered ranges, duration and decoded tracks that the worker publishes after each change. The worker reads a copy of the element's error state and playback position, taken on the element's thread after each change. Eviction can therefore keep frames up to one append older than the current position.
- A worker's `SourceBuffer.buffered` returns a `TimeRanges` with `length`, `start()` and `end()`. The HTML Standard exposes `TimeRanges` only in windows, so a worker has no `TimeRanges` global.
- A notification that the worker sent before the element dropped its source does not reach the element's next resource.
- When the worker is terminated or closes, the element's `buffered` and `seekable` become empty. Its ready state, network state and error stay as they were, as Chromium does; MSE Issue 277 leaves this open.
- A `MediaSourceHandle` posted to a service worker throws `DataCloneError`.
- A handle deserializes only in its agent cluster, as HTML keys it: the site of the window, or its origin when `originAgentCluster` is true. A dedicated worker is in its owner's cluster. A window or port of another cluster, such as a sandboxed frame or a cross-site frame, gets `messageerror`. The handle is then used up.

## How appended bytes play

### WebM and fragmented MP4

Append the initialization segment before media segments. An append can split a header or payload. Starling waits for a complete media segment before it decodes samples.

- [WebM Byte Stream Format §§3–4](https://www.w3.org/TR/mse-byte-stream-format-webm/): append the EBML header, Segment header, Info and Tracks. Each media segment is one known-size Cluster. Its timestamp uses the scale in Info.
- [ISO BMFF Byte Stream Format §§3–4](https://www.w3.org/TR/mse-byte-stream-format-isobmff/): append `ftyp` and `moov` with `mvex`. Each fragment requires a `moof` and one `mdat`. Use movie-fragment-relative addressing. Starling scales each `tfdt` by its track timescale and uses the earliest decode time as the fragment origin.
- Use unencrypted, independently decodable segments. Include every declared track in each segment. Start video segments with a key frame. Starling does not carry decoder state across segments. Audio pre-skip, padding and composition offsets can affect timing at joins. Buffered ranges merge gaps of up to 10 ms.
- The initial mode is `"segments"`. `timestampOffset` shifts segment times. In `"sequence"` mode the next segment starts at the previous group end. `changeType()` requires a new initialization segment with the same track kinds.
- The initialization segment activates the buffer and supplies metadata. WebM can supply a duration. Otherwise the initial duration is `Infinity`. The element can seek within buffered data. For combined audio and video, `buffered` reports the intersection of their ranges.

### [MPEG audio](https://www.w3.org/TR/mse-byte-stream-format-mpeg-audio/)

- Each MPEG-1, MPEG-2 or MPEG-2.5 Layer I, II or III frame is decoded as it is appended. Free-format frames do not parse.
- ID3v1 tags, ID3v2 tags and Icecast `ICY` headers are skipped, also when an append splits them.
- Frames carry no timestamps, so `mode` is always `"sequence"`. Setting `"segments"` throws `TypeError`.
- The first frame sets `duration` to `Infinity`, makes the buffer active and moves the element to `HAVE_METADATA`.
- `endOfStream()` sets `duration` to the buffered end. Playback that waits at that end then fires `ended`.
- Each change of `duration` after `loadedmetadata` fires one `durationchange` at the element. A worker source's element reads the latest duration that the worker published, so changes that arrive together fire one event.
- Playback stops at the end of the buffered range with `waiting`, and resumes with `playing` when more frames arrive.
- Bytes that are not a frame or metadata run the append error algorithm: `error` and `updateend` at the buffer, then end of stream with a decode error. The element gets `MEDIA_ERR_DECODE`, or `MEDIA_ERR_SRC_NOT_SUPPORTED` before metadata.
- `timestampOffset`, `appendWindowStart`, `appendWindowEnd`, `abort()`, `remove()` and `changeType("audio/mpeg")` follow the MSE algorithms.

## Audio tracks

An initialization segment with audio creates one audio track (MSE §5.5.7). For MPEG audio, the first frame header serves as that segment.

- The track has a unique numeric `id`, `kind` `"main"`, and is enabled. `addtrack` fires at the buffer's `audioTracks` and at the element's `audioTracks`. At the element's list it fires before `loadedmetadata`.
- In a window, both lists hold the same `AudioTrack`, and its `sourceBuffer` is the buffer.
- Disabling the only track of an audio-only buffer removes it from `activeSourceBuffers` with `removesourcebuffer`. Enabling it adds the buffer back with `addsourcebuffer`. A buffer with video remains active.
- `removeSourceBuffer()` sets the track's `sourceBuffer` to null and removes it from both lists. Each list fires `removetrack`, then `change` when the track was enabled.
- A worker's `SourceBuffer` has no `audioTracks`, as the IDL exposes it only in windows. The element's track is created in the window, with `sourceBuffer` null. Toggling it silences or restores the element's audio, but does not change the worker's `activeSourceBuffers`.

## Limits

- A `MediaSource` holds one `SourceBuffer`. A second `addSourceBuffer()` throws `QuotaExceededError`.
- The pending container input limit is 64 MiB. Above 32 Mi decoded audio samples or 64 Mi video pixels, the next `appendBuffer()` evicts frames before playback. If the buffer still exceeds either limit, it throws `QuotaExceededError`. Removal and eviction use decoded pictures and audio blocks of up to 20 ms for containers.
- A LAME or ffmpeg Xing/Info frame plays as one frame of silence, and encoder delay and padding are not trimmed. A whole-file MP3 load trims them, so an MSE stream can be about 30 to 75 ms longer.
- A handle sent through a `MessagePort` that reaches a service worker arrives as `messageerror`, because the port's receiver is unknown when the message is sent.
- Shared and service workers have no `MediaSource`.
- `SourceBuffer.videoTracks` and `textTracks`, `ManagedMediaSource` and `ManagedSourceBuffer` are absent.
