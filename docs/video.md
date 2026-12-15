# Video decoding and presentation

`<video>` paints the frame at the current playback position with CPU paint. See [audio and video elements](media.md#formats) for formats, seeking and playback rate.

## WebM and MP4 use presentation timestamps

Starling uses the first selected audio and video tracks on one clock. Frame callbacks report each picture's start time. Decoding pauses after five seconds of lead or 96 MiB of decoded data. The window rejects a step above 256 MiB. A single RGBA picture may use up to 64 MiB. The decoder has a separate 256 MiB buffer budget.

An uncompressed HTTP response with a known length can supply indexed reads. The decoder can request missing pages with HTTP byte ranges. A server that ignores a range can return the complete file. The index layout determines how much data playback needs before the first picture. Starling retains fetched bytes within the response size limit. Unknown-length responses and blobs load whole.

## Motion JPEG AVI

| Content | `canPlayType` | Decodes |
|---|---|---|
| `video/x-msvideo`, `video/avi`, `video/msvideo` | `maybe`; the empty string with any `codecs` parameter | RIFF AVI with OpenDML `AVIX` continuations. The first video stream must use the `MJPG` compression. The first audio stream may hold integer PCM or IEEE float samples. |

- `Starling.Codecs.AviDemuxer` reads the stream headers and the `movi` and `rec ` lists in managed code. Each frame is one JPEG image, which `Starling.Paint.RasterImageDecoder` decodes. The demuxer adds no native interop.
- A frame without Huffman tables gets the standard tables of ISO/IEC 10918-1 Annex K.3, as the OpenDML Motion JPEG format specifies.
- The frame rate comes from the stream header's `dwRate`/`dwScale`, else from the main header's microseconds per frame.
- An empty frame chunk is a dropped frame. It repeats the frame before it.
- A truncated file keeps its complete frames.
- The audio stream's chunks join in file order and decode as WAVE samples, within the same 256 MiB budget as WAV. The duration is the longer of the audio and the video; the last frame stays while audio continues.
- The first frame must decode. Its size is `videoWidth` and `videoHeight`. A later frame that does not decode keeps the frame before it on screen.
- A resource fails with `MEDIA_ERR_SRC_NOT_SUPPORTED` when it has no Motion JPEG stream, no frame, more than 216,000 frames, or a frame larger than the 256 MiB media budget as RGBA.

## HTTP video plays while it loads

An HTTP or HTTPS Motion JPEG AVI file without an audio stream plays before its fetch ends.

- `Starling.Codecs.MotionJpegReader` parses each chunk once, when it is complete, so demux work grows linearly with the file. Once the first frame arrives and decodes, the element reaches `HAVE_METADATA`, takes the frame's size and shows the frame.
- `buffered` runs from 0 to the end of the last complete frame. Playback waits there with `waiting` and continues when more frames arrive.
- `duration` is the stream header's `dwLength` frames until the fetch ends, then the frames that arrived. Without `dwLength`, it is positive infinity until then, and a seek may land only in the frames that arrived.
- A seek past the arrived frames waits for the download. Starling sends no HTTP range request for AVI.
- An AVI file with an audio stream, a `blob:` or `data:` URL, and a file whose first frame does not arrive before the end still load whole, as before.

## Presentation

- Starling holds the compressed file and decodes a frame when it first shows. It keeps one decoded frame per element.
- Once metadata loads, the element's natural size is the video size, so a `<video>` without a CSS size or `width`/`height` attributes is the video size, not 300x150.
- WHATWG HTML §4.8.9 decides what shows. Paused at the start with the show poster flag set, the element shows its poster, or the first frame without a poster. After `play()` or a seek, it shows the frame at the current position. After the end, the last frame stays.
- `object-fit` and `object-position` place the frame as they place an image. The UA style sheet sets `object-fit: contain`.
- `HtmlVideoFrames.ContentVersion` advances when an element moves to another frame or between its poster and its frames. `PageSession` frame outputs and frame documents read it, so `NeedsRenderAsync` turns true when a playing video changes frame.

## The selected video track supplies the frames

`videoTracks` lists the element's video tracks, as the WHATWG HTML Standard section "Media resources with multiple media tracks" specifies. `VideoTrack`, `VideoTrackList` and video tracks in `TrackEvent` are exposed in windows.

- A decoded resource has one track. It joins the list before `loadedmetadata`, selected, and `addtrack` fires at the list. Its `kind` is `"main"`; its `id`, `label` and `language` are empty.
- A `srcObject` stream lists each video `MediaStreamTrack` in track set order, with the track's `id` and `label`, as Media Capture and Streams §6 specifies. The first track is selected when no other is. Adding or removing a stream track fires `addtrack` or `removetrack`. Removing the selected track also fires `change`.
- At most one track is selected. Setting `selected` to true unselects the others. `selectedIndex` is the selected index, or -1.
- `change` fires at the list when a track becomes selected, or when the selected track is unselected with no replacement. It is queued before any `resize`.
- Frames come only from the selected track. With no track selected, the element shows its poster or nothing, canvas reads draw nothing and no video frame callbacks run. Selecting the track again shows the frame at the current position.
- For a stream, `videoWidth` and `videoHeight` follow the selected track's newest frame. Selecting a track with another size fires `resize`. Unselecting keeps the last size.
- The load algorithm empties the list without `removetrack`. `VideoTrack.sourceBuffer` is null, because Media Source Extensions source buffers create no video tracks.

## Canvas reads the current frame

`drawImage`, `createPattern`, `createImageBitmap` and WebGL `texImage2D` accept a `<video>`, as HTML §4.12.5.1.15 specifies.

- They read the frame at the current playback position, at the size `videoWidth` by `videoHeight`, even while the element shows its poster.
- Before the element reaches `HAVE_CURRENT_DATA`, or without a video track, `drawImage` draws nothing, `createPattern` returns null and `createImageBitmap` rejects with `InvalidStateError`.
- A video from an opaque response, such as a cross-origin fetch without `crossorigin`, makes the canvas not origin-clean, so `getImageData`, `toDataURL` and `toBlob` throw `SecurityError`.

## Streams show the selected track's newest frame

A `<video>` whose `srcObject` stream is assigned through `HtmlMediaElements.SetSrcObject` paints the newest frame of the stream's selected video track instead of the poster and the resource's frames. Canvas reads that frame as origin-clean. Each `NoteStreamChanged` call advances `HtmlVideoFrames.ContentVersion`. See [streams](media.md#streams-from-srcobject) for the element's states and events.

## Video frame callbacks

`requestVideoFrameCallback` and `cancelVideoFrameCallback` follow the WICG HTMLVideoElement.requestVideoFrameCallback() draft, §4.

- Each rendering step records the frame each `<video>` shows: the frame at the current position, or the newest frame of a stream's selected track. The callbacks of an element run when it presents a frame it had not presented before, immediately before the animation frame callbacks. Each callback runs once.
- A video that plays at 4 frames per second on a 60 Hz host runs its callbacks 4 times per second.
- The metadata holds `presentationTime` and `expectedDisplayTime`, both the frame time passed as `now`, plus `width`, `height`, `mediaTime` (the frame's start time, or the position for a stream) and `presentedFrames`. It has no optional members.
- Handles count per document from 1. A canceled callback does not run.

## Gaps

- No VP8, AV1 or HDR video presentation.
- AVI audio other than PCM or float, such as MP3, does not play. The video plays without it.
- AVI audio starts with the video. The stream header's start offset is not read.
- An AVI file with audio loads whole before playback. Its PCM audio does not stream.
- A progressive fetch holds the whole file in memory.
- Hosts keep calling `AdvanceAsync` while media plays. `Engine.HasActiveAnimations` does not count playing video yet.
