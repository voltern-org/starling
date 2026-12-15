# Encrypted media

Starling plays no protected media. It has no Content Decryption Module (CDM), so it supports no Key System, including Clear Key (`org.w3.clearkey`). Pages can still detect this through the standard [Encrypted Media Extensions](https://w3c.github.io/encrypted-media/) (EME) API and fall back to clear content.

## What pages see

| API | Behavior |
| --- | --- |
| `navigator.requestMediaKeySystemAccess(keySystem, configurations)` | Malformed arguments reject with `TypeError` during Web IDL conversion. If [Permissions Policy](permissions-policy.md) blocks `encrypted-media`, the call then rejects with `SecurityError`. Otherwise an empty key system or list rejects with `TypeError`, and other requests reject with `NotSupportedError`. |
| `HTMLMediaElement.mediaKeys` | Always `null`. |
| `HTMLMediaElement.setMediaKeys(mediaKeys)` | Resolves for `null` or explicit `undefined`. [Web IDL](https://webidl.spec.whatwg.org/#js-nullable-type) converts both to `null`. Omitting the argument or passing any other value rejects the promise with `TypeError`. |
| `navigator.mediaCapabilities.decodingInfo()` with `keySystemConfiguration` | Resolves as unsupported with `keySystemAccess` null. See [media capabilities](media-capabilities.md). |
| `onencrypted`, `onwaitingforkey` | Work as event handler content and IDL attributes. The media pipeline does not fire these events. |

`requestMediaKeySystemAccess`, `mediaKeys` and `setMediaKeys` exist only in a secure context, as the EME Web IDL marks them `[SecureContext]`.

## Limits

- `MediaKeySystemAccess`, `MediaKeys`, `MediaKeySession`, `MediaKeyStatusMap`, `MediaKeyMessageEvent` and `MediaEncryptedEvent` are not exposed. Only a supported Key System can create the first four.
- A Key System needs a decoder for an encrypted container, such as WebM or MP4 with Common Encryption. Starling decodes no such format, so Clear Key would reject every configuration that names audio or video.
