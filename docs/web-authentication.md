# Web Authentication

Starling implements the Web Authentication API (WebAuthn) up to the point where a ceremony needs an authenticator. Pages can convert JSON ceremony options, detect that no authenticator is available, and call `navigator.credentials.create()` and `get()`. Those calls validate their options and fail as the specifications require. Starling never creates a credential, returns an assertion or asserts user consent.

The interfaces follow [Web Authentication Level 3](https://w3c.github.io/webauthn/) and [Credential Management Level 1](https://w3c.github.io/webappsec-credential-management/), from the webref snapshot in [`testdata/webref`](../testdata/webref/README.md). Both are `[SecureContext]`: a window that is not a secure context has no `Credential`, `CredentialsContainer`, `PublicKeyCredential` or `navigator.credentials`.

## Capability detection reports no authenticator

| Member | Result |
|---|---|
| `PublicKeyCredential.getClientCapabilities()` | Every `ClientCapability` value, sorted, each `false` (§5.1.7) |
| `PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable()` | `false` (§5.1.6) |
| `PublicKeyCredential.isConditionalMediationAvailable()`, `Credential.isConditionalMediationAvailable()` | `false` |
| `navigator.credentials.preventSilentAccess()` | Resolves when the document is fully active. No supported credential type reads the flag, so Starling does not store it. |

## create() and get() fail without an authenticator

`create()` runs Credential Management §2.5.4 and WebAuthn §5.1.3 [[Create]]. `get()` runs §2.5.1 and WebAuthn §5.1.4.1 [[DiscoverFromExternalSource]]. Both stop where the ceremony would wait for an authenticator.

| Condition | Result |
|---|---|
| Options without `publicKey` | `NotSupportedError` |
| Document not fully active | `InvalidStateError` |
| `signal` already aborted, or aborted while pending | The signal's abort reason |
| Another `create()` or `get()` still pending in the window | `NotAllowedError` |
| Permissions Policy disallows `publickey-credentials-create` or `-get` | `NotAllowedError` |
| `get()` with `mediation: "conditional"` or `uiMode: "immediate"` | `TypeError` |
| `get()` with `mediation: "silent"` | Resolves with `null`, because the credential store is empty |
| `create()` with `mediation: "conditional"` | `NotAllowedError`: no recent authentication allows it |
| `create()` from a cross-origin frame without transient activation | `NotAllowedError` |
| `user.id` shorter than 1 or longer than 64 bytes | `TypeError` |
| Opaque origin | `NotAllowedError` |
| Origin host is an IP address | `SecurityError` |
| `rp.id` or `rpId` is not the effective domain or a registrable domain suffix of it | `SecurityError`. Starling does not support related origin requests. |
| No `pubKeyCredParams` entry of type `"public-key"` | `NotSupportedError` |
| Lifetime timer expires | `NotAllowedError` |

Exceptions from WebAuthn steps reject the promise in a queued task, as the steps run in parallel in the specification. A ceremony that passes every check stays pending until its lifetime timer expires or its signal aborts. The timer is the `timeout` member corrected to 300000–600000 ms, or 300000 ms without one (WebAuthn §15.1).

Both features default to `'self'` (WebAuthn §5.9). [Permissions Policy](permissions-policy.md) checks the `allow` attribute and `Permissions-Policy` header separately for creation and retrieval.

A cross-origin frame needs `publickey-credentials-get` for `get()`. For `create()`, it needs both `publickey-credentials-create` and transient activation. A trusted pointer press in the frame through `PageSession` can provide that activation. The policy check runs first. If it allows the request, `create()` consumes the activation before it checks the relying party ID.

`store()` rejects with `NotSupportedError` (WebAuthn §5.1.5). Its argument must be a `Credential`, which script cannot obtain.

## JSON option conversion

`PublicKeyCredential.parseCreationOptionsFromJSON()` (§5.1.8) and `parseRequestOptionsFromJSON()` (§5.1.9) convert the argument by Web IDL dictionary rules, then decode each `Base64URLString` member that maps to a buffer in the result.

- A missing required member, or a value of the wrong type, throws `TypeError`. These checks run before any decode.
- A string that is not base64url throws an `EncodingError` `DOMException`. Starling accepts only the URL-safe alphabet without `=` padding or whitespace, as WebAuthn §3 defines the encoding.
- Each decoded member is a new `ArrayBuffer`. Result members follow Web IDL order: inherited members first, then lexicographic order.
- Omitted members take their IDL defaults, such as `attestation: "none"`, `userVerification: "preferred"` and empty `hints`.
- Extension inputs convert for the members that the WebAuthn IDL defines: `appid`, `appidExclude`, `credProps`, `largeBlob`, `prf` and `remoteClientDataJSON`. Other extension members are dropped. `getClientCapabilities()` lists no `extension:` key, because no ceremony processes extensions.
- Enumeration-like `DOMString` members, such as `hints` and `transports`, keep unknown values.

## Not implemented

- An authenticator, and the user consent step a ceremony needs. Starling has no host interface for either, so no ceremony completes.
- `PublicKeyCredential` instances, with `rawId`, `response`, `getClientExtensionResults()` and `toJSON()`, and the `AuthenticatorResponse` interfaces. Only a completed ceremony creates them.
- `signalUnknownCredential()`, `signalAllAcceptedCredentials()` and `signalCurrentUserDetails()`.
- `PasswordCredential` and `FederatedCredential`.
