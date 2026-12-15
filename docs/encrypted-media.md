# Encrypted media

Starling plays no protected media. It has no Content Decryption Module (CDM), so it supports no Key System, including Clear Key (`org.w3.clearkey`). Pages can still detect this through the standard [Encrypted Media Extensions](https://w3c.github.io/encrypted-media/) (EME) API and fall back to clear content.

## What pages see

| API | Behavior |
| --- | --- |
| `navigator.requestMediaKeySystemAccess(keySystem, configurations)` | Converts both arguments as Web IDL requires, then rejects. An empty `keySystem`, an empty configuration list or a malformed configuration rejects with `TypeError`. Every other call rejects with a `NotSupportedError` `DOMException`. |
| `HTMLMediaElement.mediaKeys` | Always `null`. |
| `HTMLMediaElement.setMediaKeys(mediaKeys)` | Resolves for `null`. Rejects with `TypeError` for any other value, because no `MediaKeys` object can exist. |
| `navigator.mediaCapabilities.decodingInfo()` with `keySystemConfiguration` | Resolves as unsupported with `keySystemAccess` null. See [media capabilities](media-capabilities.md). |
| `onencrypted`, `onwaitingforkey` | Work as event handler content and IDL attributes. The media pipeline does not fire these events. |

`requestMediaKeySystemAccess`, `mediaKeys` and `setMediaKeys` exist only in a secure context, as the EME Web IDL marks them `[SecureContext]`.

## Limits

- `MediaKeySystemAccess`, `MediaKeys`, `MediaKeySession`, `MediaKeyStatusMap`, `MediaKeyMessageEvent` and `MediaEncryptedEvent` are not exposed. Only a supported Key System can create the first four.
- The `encrypted-media` Permissions Policy is not checked. Starling has no Permissions Policy, so a cross-origin frame gets `NotSupportedError` where EME expects `SecurityError`.
- A Key System needs a decoder for an encrypted container, such as WebM or MP4 with Common Encryption. Starling decodes no such format, so Clear Key would reject every configuration that names audio or video.
