# Web Authentication

Starling implements the Web Authentication API (WebAuthn) for pages, and lets an embedding host offer one authenticator for registration and authentication. Pages can convert JSON ceremony options, detect capabilities, and call `navigator.credentials.create()` and `get()`, which validate their options and fail as the specifications require. With a host authenticator, `create()` and `get()` ask the host for user consent, send the authenticator standard client data, and return a `PublicKeyCredential` built from the authenticator's attestation object or assertion. Starling never creates key material, signatures, credentials or consent itself. Without a host, which is the default, no ceremony reaches an authenticator.

The interfaces follow [Web Authentication Level 3](https://w3c.github.io/webauthn/) and [Credential Management Level 1](https://w3c.github.io/webappsec-credential-management/), from the webref snapshot in [`testdata/webref`](../testdata/webref/README.md). Both are `[SecureContext]`: a window that is not a secure context has no `Credential`, `CredentialsContainer`, `PublicKeyCredential` or `navigator.credentials`.

## Capability detection reports what the host offers

| Member | Result |
|---|---|
| `PublicKeyCredential.getClientCapabilities()` | Every `ClientCapability` value, plus `extension:credProps`, `extension:largeBlob` and `extension:prf` with a host, sorted (§5.1.7). Values follow the next table. |
| `PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable()` | Same as `userVerifyingPlatformAuthenticator` (§5.1.6) |
| `PublicKeyCredential.isConditionalMediationAvailable()` | `true` only with a host whose `ConditionalMediation` is set (§5.1) |
| `Credential.isConditionalMediationAvailable()` | `false`, the Credential Management default |
| `navigator.credentials.preventSilentAccess()` | Resolves when the document is fully active. No supported credential type reads the flag, so Starling does not store it. |

A host describes its authenticators with `WebAuthnHost.Capabilities`: the platform authenticator it offers (`Unavailable`, `UserVerifying` or `Passkey`), whether it reaches authenticators over the `hybrid` transport, and whether it stores large blobs. A passkey platform authenticator is a user-verifying one, so the type cannot express a passkey authenticator without user verification.

| Capability | Value |
|---|---|
| `userVerifyingPlatformAuthenticator` | `true` for a `UserVerifying` or `Passkey` platform authenticator |
| `passkeyPlatformAuthenticator` | `true` for a `Passkey` platform authenticator or hybrid transport, which reaches one on another device (§5.8.7) |
| `hybridTransport` | `true` when the host reports hybrid transport |
| `extension:credProps`, `extension:largeBlob`, `extension:prf` | `true` with a host, which runs their client steps even when it stores no large blobs. Without a host no ceremony completes, so the keys are absent. |
| `signalAllAcceptedCredentials`, `signalCurrentUserDetails`, `signalUnknownCredential` | `true` with a host, whose authenticators receive the signals |
| `conditionalGet` | Same as `PublicKeyCredential.isConditionalMediationAvailable()` |
| `conditionalCreate` | `true` only with a host whose `ConditionalCreation` is set |
| `relatedOrigins` | `true` with a host and a page HTTP client. See [Related origin requests](#related-origin-requests-admit-listed-callers) |

Without a host, every capability is `false`.

## create() and get() validate options before any authenticator

`create()` runs Credential Management §2.5.4 and WebAuthn §5.1.3 [[Create]]. `get()` runs §2.5.1 and WebAuthn §5.1.4.1 [[DiscoverFromExternalSource]]. These failures happen before Starling calls a host.

| Condition | Result |
|---|---|
| Options without `publicKey` | `NotSupportedError` |
| Document not fully active | `InvalidStateError` |
| `signal` already aborted, or aborted while pending | The signal's abort reason |
| Another `create()` or `get()` still pending in the window | `NotAllowedError` |
| Permissions Policy disallows `publickey-credentials-create` or `-get` | `NotAllowedError` |
| `get()` with `mediation: "conditional"` without a host that offers it, or with `uiMode: "immediate"` | `TypeError` |
| `get()` with `mediation: "silent"` | Resolves with `null`, because the credential store is empty |
| `create()` with `mediation: "conditional"` without a host that offers it | `NotAllowedError`: no recent authentication allows it |
| `create()` from a cross-origin frame without transient activation | `NotAllowedError` |
| `user.id` shorter than 1 or longer than 64 bytes | `TypeError` |
| Opaque origin | `NotAllowedError` |
| Origin host is an IP address | `SecurityError` |
| `rp.id` or `rpId` is not the effective domain or a registrable domain suffix of it, and the RP ID's well-known document does not admit the caller | `SecurityError` |
| No `pubKeyCredParams` entry of type `"public-key"` | `NotSupportedError` |
| Lifetime timer expires | `NotAllowedError` |

Exceptions from WebAuthn steps reject the promise in a queued task, as the steps run in parallel in the specification. Without a host, a ceremony that passes every check stays pending until its lifetime timer expires or its signal aborts. The timer is the `timeout` member corrected to 300000–600000 ms, or 300000 ms without one (WebAuthn §15.1).

Both features default to `'self'` (WebAuthn §5.9). [Permissions Policy](permissions-policy.md) checks the `allow` attribute and `Permissions-Policy` header separately for creation and retrieval.

A cross-origin frame needs `publickey-credentials-get` for `get()`. For `create()`, it needs both `publickey-credentials-create` and transient activation. A trusted pointer press in the frame through `PageSession` can provide that activation. The policy check runs first. If it allows the request, `create()` consumes the activation before it checks the relying party ID.

`store()` rejects with `NotSupportedError` (WebAuthn §5.1.5). Its argument must be a `Credential`, which script cannot obtain.

## Related origin requests admit listed callers

WebAuthn Level 3 §5.11 lets an RP ID outside the caller's domain admit the caller through a well-known document. Starling runs the §5.11.1 steps when `rp.id`, `rpId` or a signal's RP ID is not the caller's effective domain or a registrable domain suffix of it.

- The check needs a host and a page HTTP client. Without them, the RP ID gives `SecurityError` and Starling fetches nothing.
- Starling fetches `https://<rpId>/.well-known/webauthn` through the engine fetch. The request omits credentials and the referrer, and every hop, redirects included, must use the `https:` scheme.
- The response must have status 200 and the `application/json` MIME type essence. Its body must be a JSON object whose `origins` member is an array of strings. Any other result gives `SecurityError`.
- Starling counts at most five distinct registrable origin labels, the §5.11 minimum. It skips an origin with a new label after five. An origin that is the same origin as the caller admits the request.
- Checks that follow the RP ID step, such as `pubKeyCredParams`, the abort signal and extension processing errors, run after the fetch settles. Consent and Permissions Policy gates stay as for any RP ID.
- Starling does not cache the document. Each ceremony or signal fetches it again.

## A host authenticator completes registration and authentication

A host sets `RenderOptions.WebAuthn` to a `WebAuthnHost` with its `Capabilities` four delegates: `RequestConsentAsync`, `MakeCredentialAsync`, `GetAssertionAsync` and `SignalAsync`, and the optional `ConditionalMediation` and `ConditionalCreation`. The top-level page and its frames share it. Permissions Policy and the frame checks above decide whether a frame reaches it.

1. `RequestConsentAsync` receives the ceremony kind, the caller's origin, the RP ID, and the top-level origin for a frame that is not same origin with its ancestors. Starling calls it after every check in the table passes.
2. After consent, `MakeCredentialAsync` receives the inputs of authenticatorMakeCredential (WebAuthn §6.3.2):
   - The client data, serialized as §5.8.1.1 requires, and its SHA-256 hash. Its `type` is `"webauthn.create"`, and `crossOrigin` and `topOrigin` follow the frame's ancestry.
   - The RP ID (the effective domain when `rp.id` is absent), the RP name, and the user handle, name and display name.
   - The `"public-key"` algorithms of `pubKeyCredParams` in page order, or ES256 (-7) and RS256 (-257) when the list is empty (§5.1.3 step 10).
   - The `"public-key"` entries of `excludeCredentials`.
   - The attachment, resident key and user verification requirements of `authenticatorSelection` (§5.4.4). Unknown values count as absent members.
   - The `attestationFormats` list, or `["none"]` when attestation conveyance is `"none"` (§5.1.3 step 7).
3. Starling maps the result to the page:

| Host result | Page result |
|---|---|
| Consent `false`, faulted or canceled | `NotAllowedError` |
| `Created` with a readable attestation object | Resolves with a `PublicKeyCredential` |
| `Excluded` | `InvalidStateError` |
| `Failed` (the user canceled) | `NotAllowedError` |
| Faulted or canceled task, or an attestation object Starling cannot read | Nothing until the lifetime timer expires (`NotAllowedError`) or the signal aborts (§5.1.3 step 22) |
| Any result after the ceremony settled | Ignored |

An abort signal cancels host work immediately. Even queued consent cannot start an authenticator operation after abort. When a ceremony settles, Starling clears its lifetime timer and cancels outstanding host work (§6.3.4). Document unloading also cancels the host token when the session closes or the frame is removed or navigated.

The credential holds the authenticator's output:

- `rawId` and `id` hold the credential ID from the attested credential data.
- `response` is an `AuthenticatorAttestationResponse`. It holds `clientDataJSON`, `attestationObject`, `getAuthenticatorData()`, `getPublicKeyAlgorithm()` and `getTransports()`, with the host's transports unique and sorted.
- `getPublicKey()` returns the DER `SubjectPublicKeyInfo` for ES256, RS256 and Ed25519 keys, and `null` for other algorithms (§5.2.1.1).
- `authenticatorAttachment` reports the attachment that the host reports.
- `getClientExtensionResults()` and `toJSON().clientExtensionResults` hold the `credProps`, `largeBlob` and `prf` outputs when the page requested them, and are empty otherwise. `toJSON()` encodes `prf` results and the `largeBlob` blob as base64url.
- `toJSON()` returns a `RegistrationResponseJSON` with base64url buffers.

### get() through the host

After consent, `GetAssertionAsync` receives the inputs of authenticatorGetAssertion (§6.3.3): client data with `type` `"webauthn.get"` and its SHA-256 hash, the RP ID, the `"public-key"` entries of `allowCredentials`, and the user verification requirement (`"preferred"` for an absent or unknown value). `mediation: "silent"` still resolves with `null` without calling the host.

| Host result | Page result |
|---|---|
| Consent `false`, faulted or canceled | `NotAllowedError` |
| `Asserted` that names an allowed credential and supplies the required user handle | Resolves with a `PublicKeyCredential` |
| `Failed` (the user canceled) | `NotAllowedError` |
| `Asserted` missing a required user handle, missing a credential ID without exactly one allowed credential, naming a credential outside a non-empty allow list, or supplying fewer than 37 bytes of authenticator data | Nothing until the timer expires or the signal aborts (§5.1.4.1) |

WebAuthn §5.1.4.1 requires a user handle when `credentialIdFilter` is empty. Modal requests always have an empty filter, even with `allowCredentials`. Only conditional requests copy `allowCredentials` into the filter.

`Asserted` may omit the credential ID when the request allowed exactly one credential. That credential is then the one (§5.1.4.2 savedCredentialIds). The response is an `AuthenticatorAssertionResponse` with `clientDataJSON`, `authenticatorData`, `signature` and `userHandle` (`null` when the authenticator returned none). `toJSON()` returns an `AuthenticationResponseJSON` and leaves out `userHandle` when it is null.

### Conditional get() suggests the host's discoverable credentials

A host opts in to conditional mediation for `get()` with `WebAuthnHost.ConditionalMediation`. It acts as one authenticator that supports silentCredentialDiscovery (§6.3.5). A conditional `get()` follows §5.1.4.1 and Credential Management §2.3.2:

1. Step 3 moves `allowCredentials` to the credential ID filter and empties it before extensions run. The lifetime timer is infinite, so `timeout` has no effect.
2. Starling calls `DiscoverCredentialsAsync` with the RP ID. It drops credentials for another RP ID, and, with a non-empty filter, credentials outside it.
3. When credentials remain, `ChooseCredentialAsync` shows them as non-modal suggestions, such as autofill entries for a form control whose `autocomplete` holds `webauthn`. It receives the origin, the RP ID, the top-level origin for a cross-origin frame, and the hints.
4. The user's selection is the consent, so `RequestConsentAsync` is not called. `GetAssertionAsync` then runs with `allowCredentials` holding only the selected credential.
5. With an empty filter, an assertion without a user handle is skipped (§5.1.4.1).

The promise stays pending, without a user-visible error, when no credential is discovered, the user selects none or one that was not offered, or the authenticator fails. It ends when the page aborts the signal or the document unloads, which cancels the host's tokens. `WebAuthnGetAssertionResult.Failed` still rejects with `NotAllowedError`.

### Conditional create() relies on consent the host collected earlier

A host opts in to conditional mediation for `create()` with `WebAuthnHost.ConditionalCreation`, for example to upgrade a password sign-in to a passkey without a modal prompt. A conditional `create()` follows §5.1.3 and Credential Management §2.3.2:

1. A frame that is not same origin with its ancestors gets `NotAllowedError`, as before.
2. After the other option checks, Starling calls `CheckPriorConsentAsync` instead of `RequestConsentAsync`. The host returns `true` only when it recently mediated an authentication for the request's origin, by any means, and the user consented to this type of creation. `false`, a faulted task or a canceled task rejects with `NotAllowedError`.
3. `largeBlob` support `"required"` with a host that stores no large blobs leaves no candidate, as for a modal `create()`.
4. `userVerification: "required"` rejects with `ConstraintError` when `ConditionalCreation.UserVerification` is `false`. Otherwise such a host receives `Discouraged`, because §5.1.3 sets requireUserVerification to false unless it can be performed.
5. `MakeCredentialAsync` receives `RequireUserPresence = false`. A modal `create()` always sends `true` (§6.3.2).

The lifetime timer and the authenticator results work as for a modal `create()`.

### The credProps extension reports discoverability

When `extensions.credProps` is `true` in `create()`, the credential's extension outputs hold `credProps` (§10.1.3). Its `rk` member is the host's `Created.ClientSideDiscoverable`: the requireResidentKey value the authenticator used. A host that cannot be sure, for example because an authenticator may create discoverable credentials unasked, reports `null`, and `rk` is then absent, which means unknown. `credProps` applies only to registration, so `get()` returns no output for it.

### The prf extension passes hashed salts to the host

Starling runs the client steps of the `prf` extension (§10.1.4). The host runs the authenticator part, for example through CTAP2 `hmac-secret`, where it must use the user-verified PRF.

- Each input becomes the salt SHA-256(`"WebAuthn PRF"` || 0x00 || input). The host receives only salts, in `WebAuthnMakeCredentialRequest.Prf` and `WebAuthnGetAssertionRequest.Prf`.
- `create()`: `evalByCredential` is a processing error. `eval` is optional. The output holds `enabled` from `Created.PrfEnabled`, which is `false` when the authenticator did not report it, and `results` from `Created.PrfResults`.
- `get()`: `evalByCredential` with an empty `allowCredentials`, or with a key that is empty, not base64url, or not an allowed ID, is a processing error. Otherwise the salts are those of the signing credential's `evalByCredential` entry, else those of `eval` (`WebAuthnPrfInput.SaltsFor`). The output never holds `enabled`.
- Starling keeps a result only when each value is 32 bytes and answers a salt that was sent. A second output without a second salt drops `results`. An empty second output counts as absent.

### The largeBlob extension stores blobs only through a capable host

Starling runs the client steps of the `largeBlob` extension (§10.1.5). The host stores and reads the blobs, for example through CTAP2 `authenticatorLargeBlobs`. Only a host whose `Capabilities.LargeBlob` is `true` receives `largeBlob` inputs.

- `create()`: `read` or `write` is a processing error. Otherwise `WebAuthnMakeCredentialRequest.LargeBlob` holds `Required` for `support: "required"`, and `Preferred` for any other or absent value. The output's `supported` is the host's `Created.LargeBlobSupported`, and `false` for a host without the capability.
- `create()` with `support: "required"` ignores authenticators that cannot store large blobs. A host without the capability then gets no consent request, and the ceremony ends when its timer expires or its signal aborts. A `Created` result with `LargeBlobSupported = false` is an authenticator error.
- `get()`: `support`, or `read` together with `write`, is a processing error. `write` with an `allowCredentials` list that does not hold exactly one entry is also one. `read: true` sends `WebAuthnLargeBlobOperation.Read`, and `write` sends `Write` with a copy of the bytes. `read: false` without `write` requests nothing and has no output.
- After a read, the output holds `blob` from `Asserted.LargeBlob`. A null or empty blob, or a host without the capability, leaves `blob` out, so the output is `{}`.
- After a write, `written` is the host's `Asserted.LargeBlobWritten`, and `false` for a host without the capability.

### Extension processing errors reject the ceremony

With a host, an extension processing error rejects the promise with the `DOMException` that the extension names, before the host gets a consent request. The error comes after the other option checks, such as the RP ID check, in the same queued task. When several extensions fail, the first in identifier order wins: `largeBlob` before `prf`.

| Extension | Ceremony | Input | Error |
|---|---|---|---|
| `largeBlob` | `create()` | `read` or `write` present | `NotSupportedError` |
| `largeBlob` | `get()` | `support` present; `read` and `write` both present; `write` without exactly one `allowCredentials` entry | `NotSupportedError` |
| `prf` | `create()` | `evalByCredential` present | `NotSupportedError` |
| `prf` | `get()` | non-empty `evalByCredential` with empty `allowCredentials` | `NotSupportedError` |
| `prf` | `get()` | an `evalByCredential` key that is empty, not base64url, or not an allowed ID | `SyntaxError` |

WebAuthn Level 3 (W3C Recommendation, 25 August 2026) does not say directly when such an error ends the ceremony. In §5.1.3 and §5.1.4.1, the step that processes `pkOptions.extensions` says "If the algorithm returned an error, continue" only for authenticator extensions. `largeBlob` and `prf` are in §10.1, "extensions that are only client extensions", so that step does not apply. Their algorithms run when the client builds `clientExtensionResults`, and §9.4 allows no output for an ignored extension. Starling reads this as: the named `DOMException` ends the ceremony. The inputs alone decide each error, so Starling raises it before the authenticator runs.

Without a host, Starling supports no extension. The first sub-step of that extensions step then ignores the inputs, so these errors do not occur.

### Hints reach the host

`hints` (§5.8.8) become `WebAuthnMakeCredentialRequest.Hints` and `WebAuthnGetAssertionRequest.Hints`: `SecurityKey`, `ClientDevice` and `Hybrid`, most preferred first. Starling ignores unknown values (§2.1.1) and later appearances of a hint. The host considers them when it crafts its user interface (§5.1.3 and §5.1.4.1, before the lifetime timer starts). A hint takes precedence over a contradicting `authenticatorAttachment` or credential transports. Starling still passes the page's attachment and transports unchanged.

### Attestation conveyance

Attestation conveyance `"none"`, also for an absent or unknown `attestation` value, replaces the statement with the §8.7 `none` format, unless it is packed self attestation. The AAGUID stays, as WebAuthn Level 3 requires. `"indirect"`, `"direct"` and `"enterprise"` convey the authenticator's attestation object unaltered. Starling never asks for enterprise attestation.

## Signal methods pass validated signals to the host

`PublicKeyCredential.signalUnknownCredential()`, `signalAllAcceptedCredentials()` and `signalCurrentUserDetails()` follow WebAuthn §5.1.10.

1. A member that is not valid base64url rejects the promise with `TypeError`. This check runs before the RP ID check.
2. The RP ID must be the caller's effective domain or a registrable domain suffix of it, else the promise rejects with `SecurityError` (§5.1.10.1). An opaque origin or an IP address host also gives `SecurityError`. Another RP ID needs a well-known document that admits the caller, as for ceremonies.
3. The promise then resolves with `undefined`. With a host, `WebAuthnHost.SignalAsync` receives a `WebAuthnSignal` with the decoded IDs: `UnknownCredential`, `AllAcceptedCredentials` or `CurrentUserDetails`. Without a host no authenticator is available, so nothing else happens.

The page never sees the host's outcome. Starling observes and ignores a faulted task. The token is canceled when the document's unloading cleanup steps run. The signal methods need no user activation and no Permissions Policy feature, as the specification defines none.

## JSON option conversion

`PublicKeyCredential.parseCreationOptionsFromJSON()` (§5.1.8) and `parseRequestOptionsFromJSON()` (§5.1.9) convert the argument by Web IDL dictionary rules, then decode each `Base64URLString` member that maps to a buffer in the result.

- A missing required member, or a value of the wrong type, throws `TypeError`. These checks run before any decode.
- A string that is not base64url throws an `EncodingError` `DOMException`. Starling accepts only the URL-safe alphabet without `=` padding or whitespace, as WebAuthn §3 defines the encoding.
- Each decoded member is a new `ArrayBuffer`. Result members follow Web IDL order: inherited members first, then lexicographic order.
- Omitted members take their IDL defaults, such as `attestation: "none"`, `userVerification: "preferred"` and empty `hints`.
- Extension inputs convert for the members that the WebAuthn IDL defines: `appid`, `appidExclude`, `credProps`, `largeBlob`, `prf` and `remoteClientDataJSON`. Other extension members are dropped. Ceremonies process only `credProps`, `largeBlob` and `prf`.
- Enumeration-like `DOMString` members, such as `hints` and `transports`, keep unknown values.

## Not implemented

- Client extension processing other than `credProps`, `largeBlob` and `prf`. Ceremonies ignore the other extension inputs, such as `appid` and `appidExclude`.
- The `webauthn` autofill token on form controls. The host decides where its suggestions appear.
- `PasswordCredential` and `FederatedCredential`.
