# Media capabilities

`navigator.mediaCapabilities` tells a page whether Starling can play a described stream, as the [Media Capabilities](https://w3c.github.io/media-capabilities/) specification defines. `decodingInfo()` answers from the formats that `HTMLMediaElement.canPlayType()` reports. `encodingInfo()` reports a `record` configuration with only audio as supported, smooth and power efficient when [`MediaRecorder`](media-capture.md#record-a-microphone) can record its type: `audio/wav` with no codec, `pcm` or `1`. Every other configuration, and every `webrtc` one, is unsupported. The object exists on `Window` and in dedicated workers.

## Decoding answers

`decodingInfo()` first checks that the configuration is valid. An invalid configuration rejects with `TypeError`. Then:

| Configuration | Result |
| --- | --- |
| `type: "file"` with types that `canPlayType()` answers `"maybe"` or `"probably"` | Supported |
| `type: "media-source"` with an audio type that `MediaSource.isTypeSupported()` accepts, which is only `audio/mpeg` | Supported. Any video configuration is unsupported. See [Media Source Extensions](media-source.md). |
| `type: "webrtc"` | Unsupported. [WebRTC](webrtc.md) supports data channels only. |
| A `colorGamut` or `transferFunction` other than `"srgb"`, or any `hdrMetadataType` | Unsupported. CPU paint composites in sRGB and maps no HDR metadata. |
| A `keySystemConfiguration` | Unsupported, with `keySystemAccess` null. Starling supports no Key System; see [encrypted media](encrypted-media.md). In a worker it rejects with `InvalidStateError`, and in a non-secure page with `SecurityError`. |

A supported audio-only configuration is `smooth` and `powerEfficient`. A supported configuration with video is neither, because no measurement shows that the CPU decoder keeps up with the given size and frame rate.

## Content type rules

Each `contentType` must be a valid MIME type string of the track's kind or of `application`.

- WebM, MP4, Ogg, Matroska, MPEG-2 TS, 3GPP, QuickTime, AVI and WAVE types need a `codecs` parameter that names one codec, and no other parameter. These containers hold several codecs, so §2.3.3 of the specification requires the parameter. For WAVE, use `codecs=1` for integer PCM or `codecs=3` for float PCM. `audio/wav` without `codecs` rejects with `TypeError`, although Chromium accepts it.
- Other types take no parameter.
- An `application` type, such as `application/ogg`, must name a codec of the track's kind.

`result.configuration` is a new object with the members that the caller passed, after Web IDL conversion.
