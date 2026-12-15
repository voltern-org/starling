# Web Authentication

Starling exposes the parts of the Web Authentication API (WebAuthn) that do not need an authenticator. Pages can convert JSON ceremony options and detect that no authenticator is available. Starling never creates a credential or asserts user consent, so `navigator.credentials.create()` and `get()` are absent.

The interfaces follow [Web Authentication Level 3](https://w3c.github.io/webauthn/) and [Credential Management Level 1](https://w3c.github.io/webappsec-credential-management/), from the webref snapshot in [`testdata/webref`](../testdata/webref/README.md). Both are `[SecureContext]`: a window that is not a secure context has no `Credential`, `CredentialsContainer`, `PublicKeyCredential` or `navigator.credentials`.

## Members that Starling implements

| Member | Result |
|---|---|
| `PublicKeyCredential.parseCreationOptionsFromJSON(options)` | A new `PublicKeyCredentialCreationOptions` object (§5.1.8) |
| `PublicKeyCredential.parseRequestOptionsFromJSON(options)` | A new `PublicKeyCredentialRequestOptions` object (§5.1.9) |
| `PublicKeyCredential.getClientCapabilities()` | Every `ClientCapability` value, sorted, each `false` (§5.1.7) |
| `PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable()` | `false` (§5.1.6) |
| `PublicKeyCredential.isConditionalMediationAvailable()`, `Credential.isConditionalMediationAvailable()` | `false` |
| `navigator.credentials.preventSilentAccess()` | Resolves when the document is fully active. No supported credential type reads the flag, so Starling does not store it. |

## JSON option conversion

The parse methods convert the argument by Web IDL dictionary rules, then decode each `Base64URLString` member that maps to a buffer in the result.

- A missing required member, or a value of the wrong type, throws `TypeError`. These checks run before any decode.
- A string that is not base64url throws an `EncodingError` `DOMException`. Starling accepts only the URL-safe alphabet without `=` padding or whitespace, as WebAuthn §3 defines the encoding.
- Each decoded member is a new `ArrayBuffer`. Result members follow Web IDL order: inherited members first, then lexicographic order.
- Omitted members take their IDL defaults, such as `attestation: "none"`, `userVerification: "preferred"` and empty `hints`.
- Extension inputs convert for the members that the WebAuthn IDL defines: `appid`, `appidExclude`, `credProps`, `largeBlob`, `prf` and `remoteClientDataJSON`. Other extension members are dropped. `getClientCapabilities()` lists no `extension:` key, because no ceremony processes extensions.
- Enumeration-like `DOMString` members, such as `hints` and `transports`, keep unknown values. WebAuthn types them as `DOMString` so that clients can ignore unknown values later in a ceremony.

## Not implemented

- `navigator.credentials.create()`, `get()` and `store()`. A ceremony needs an authenticator and a user consent step that a host provides. Starling has no host interface for either.
- `PublicKeyCredential` instances, with `rawId`, `response`, `getClientExtensionResults()` and `toJSON()`, and the `AuthenticatorResponse` interfaces. Only a ceremony creates them.
- `signalUnknownCredential()`, `signalAllAcceptedCredentials()` and `signalCurrentUserDetails()`. They need an authenticator to signal.
- `PasswordCredential` and `FederatedCredential`.
