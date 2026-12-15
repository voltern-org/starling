# Encrypted media

Starling supports temporary Clear Key sessions (`org.w3.clearkey`) for complete MP4 resources. The page supplies unencrypted keys. Starling does not contact a license service or store licenses on disk.

## Request access

Call `navigator.requestMediaKeySystemAccess` in a secure context. [Permissions Policy](permissions-policy.md) must allow `encrypted-media`. A blocked request rejects with `SecurityError` after Web IDL conversion. An unsupported key system or configuration rejects with `NotSupportedError`.

Specify at least one audio or video capability. Use one supported codec per capability, such as `audio/mp4; codecs="mp4a.40.2"` or `video/mp4; codecs="avc1.42001e"`. Leave `robustness` empty. Omit `encryptionScheme` or use `cenc`. Starling selects the first supported configuration and reports `not-allowed` for persistent state and distinctive identifiers.

## Supply a license

1. Call `createMediaKeys()` on the access object. Attach the result with `element.setMediaKeys(keys)`. Only one element can use that object at a time.
2. Call `keys.createSession()`. Pass `keyids` JSON or `cenc` initialization data to `generateRequest()`. The element's `encrypted` event provides `initDataType` and `initData`. Opaque responses expose an empty type and `null` data.
3. Read the `license-request` message as UTF-8 JSON. It contains `kids` and `type`. Pass a UTF-8 JSON Web Key Set to `session.update()`. Each key needs `kty: "oct"`, a key ID (`kid`) and a 16-byte key (`k`). Encode both binary values as unpadded base64url.
4. Check `session.keyStatuses` after `keystatuseschange`. The element fires `waitingforkey` if a key is missing. Decode starts when all track keys are available. `remove()` clears the session's keys. `close()` also ends the session.

## Limits

- MP4 Common Encryption uses AES-128 in counter mode. Starling handles whole samples and subsamples. Each encrypted track needs one `enca` or `encv` description, version 0 `tenc`, and inline `senc` records with 8- or 16-byte initialization vectors. Samples must fit the first `mdat` box. Fragmented files, key rotation, encrypted Media Source Extensions streams and other encryption schemes are unsupported.
- Starling groups protection system headers (`pssh`) into one event. When none exist, it builds a Common SystemID header from the track key IDs. Key changes after whole-file decryption do not revoke decoded samples. Session operations update state synchronously and return promises; message and status events run as tasks.
- Clear Key supports no persistent licenses, output protection or server certificates. Other key systems are unavailable. See [media capabilities](media-capabilities.md) for decoding queries.

References: [Encrypted Media Extensions 2, §§3–7 and §9.1](https://www.w3.org/TR/encrypted-media-2/) and [“cenc” Initialization Data Format, §§3–4](https://www.w3.org/TR/eme-initdata-cenc/).
