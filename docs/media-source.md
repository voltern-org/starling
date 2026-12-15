# Media Source Extensions

Script can stream MPEG audio (`audio/mpeg`) into an `<audio>` or `<video>` element through `MediaSource` and `SourceBuffer`. This follows the [Media Source Extensions](https://www.w3.org/TR/media-source-2/) (MSE) specification and the [MPEG Audio Byte Stream Format](https://www.w3.org/TR/mse-byte-stream-format-mpeg-audio/). No other byte stream format is supported, so `MediaSource.isTypeSupported()` returns true only for `audio/mpeg`.

## Supported types

| Type | `isTypeSupported()` |
| --- | --- |
| `audio/mpeg`, in any letter case | `true` |
| `audio/mpeg` with any parameter, such as `codecs="mp3"` | `false`. The byte stream format forbids the `codecs` parameter. |
| Every other type, including `audio/mp4`, `audio/webm`, `audio/aac` and `audio/wav` | `false` |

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
- A media element that loads the URL attaches the source and fires `sourceopen`. A source that is already attached fails the load with `MEDIA_ERR_SRC_NOT_SUPPORTED`.
- When the element loads another resource, the source closes and fires `sourceclose`.

## How appended bytes play

- Each MPEG-1, MPEG-2 or MPEG-2.5 Layer I, II or III frame is decoded as it is appended. Free-format frames do not parse.
- ID3v1 tags, ID3v2 tags and Icecast `ICY` headers are skipped, also when an append splits them.
- Frames carry no timestamps, so `mode` is always `"sequence"`. Setting `"segments"` throws `TypeError`.
- The first frame sets `duration` to `Infinity`, makes the buffer active and moves the element to `HAVE_METADATA`.
- `endOfStream()` sets `duration` to the buffered end. Playback that waits at that end then fires `ended`.
- Playback stops at the end of the buffered range with `waiting`, and resumes with `playing` when more frames arrive.
- Bytes that are not a frame or metadata run the append error algorithm: `error` and `updateend` at the buffer, then end of stream with a decode error. The element gets `MEDIA_ERR_DECODE`, or `MEDIA_ERR_SRC_NOT_SUPPORTED` before metadata.
- `timestampOffset`, `appendWindowStart`, `appendWindowEnd`, `abort()`, `remove()` and `changeType("audio/mpeg")` follow the MSE algorithms.

## Limits

- A `MediaSource` holds one `SourceBuffer`. A second `addSourceBuffer()` throws `QuotaExceededError`.
- A buffer holds about 32 million decoded samples, about six minutes of 48 kHz stereo. Above that, `appendBuffer()` first evicts frames before the playback position, then throws `QuotaExceededError`.
- A LAME or ffmpeg Xing/Info frame plays as one frame of silence, and encoder delay and padding are not trimmed. A whole-file MP3 load trims them, so an MSE stream can be about 30 to 75 ms longer.
- `MediaSource`, `SourceBuffer` and `SourceBufferList` exist on `Window` only. Dedicated workers have no `MediaSource`, `MediaSource.handle` and `canConstructInDedicatedWorker` are absent, and there is no `MediaSourceHandle`.
- `SourceBuffer.audioTracks`, `videoTracks` and `textTracks`, `ManagedMediaSource` and `ManagedSourceBuffer` are absent.
