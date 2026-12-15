# Web Authentication

Starling implements the Web Authentication API (WebAuthn) for pages, and lets an embedding host offer one authenticator for registration and authentication. Pages can convert JSON ceremony options, detect capabilities, and call `navigator.credentials.create()` and `get()`, which validate their options and fail as the specifications require. With a host authenticator, `create()` and `get()` ask the host for user consent, send the authenticator standard client data, and return a `PublicKeyCredential` built from the authenticator's attestation object or assertion. Starling never creates key material, signatures, credentials or consent itself. Without a host, which is the default, no ceremony reaches an authenticator.

The interfaces follow [Web Authentication Level 3](https://w3c.github.io/webauthn/) and [Credential Management Level 1](https://w3c.github.io/webappsec-credential-management/), from the webref snapshot in [`testdata/webref`](../testdata/webref/README.md). Both are `[SecureContext]`: a window that is not a secure context has no `Credential`, `CredentialsContainer`, `PublicKeyCredential` or `navigator.credentials`.

## Capability detection reports what the host offers

| Member | Result |
|---|---|
| `PublicKeyCredential.getClientCapabilities()` | Every `ClientCapability` value, plus `extension:credProps` with a host, sorted (§5.1.7). Values follow the next table. |
| `PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable()` | Same as `userVerifyingPlatformAuthenticator` (§5.1.6) |
| `PublicKeyCredential.isConditionalMediationAvailable()`, `Credential.isConditionalMediationAvailable()` | `false` |
| `navigator.credentials.preventSilentAccess()` | Resolves when the document is fully active. No supported credential type reads the flag, so Starling does not store it. |

A host describes its authenticators with `WebAuthnHost.Capabilities`: the platform authenticator it offers (`Unavailable`, `UserVerifying` or `Passkey`) and whether it reaches authenticators over the `hybrid` transport. A passkey platform authenticator is a user-verifying one, so the type cannot express a passkey authenticator without user verification.

| Capability | Value |
|---|---|
| `userVerifyingPlatformAuthenticator` | `true` for a `UserVerifying` or `Passkey` platform authenticator |
| `passkeyPlatformAuthenticator` | `true` for a `Passkey` platform authenticator or hybrid transport, which reaches one on another device (§5.8.7) |
| `hybridTransport` | `true` when the host reports hybrid transport |
| `extension:credProps` | `true` with a host. Without a host no ceremony completes, so the key is absent. |
| `signalAllAcceptedCredentials`, `signalCurrentUserDetails`, `signalUnknownCredential` | `true` with a host, whose authenticators receive the signals |
| `conditionalCreate`, `conditionalGet`, `relatedOrigins` | Always `false`: Starling does not support these features |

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

Exceptions from WebAuthn steps reject the promise in a queued task, as the steps run in parallel in the specification. Without a host, a ceremony that passes every check stays pending until its lifetime timer expires or its signal aborts. The timer is the `timeout` member corrected to 300000–600000 ms, or 300000 ms without one (WebAuthn §15.1).

Both features default to `'self'` (WebAuthn §5.9). [Permissions Policy](permissions-policy.md) checks the `allow` attribute and `Permissions-Policy` header separately for creation and retrieval.

A cross-origin frame needs `publickey-credentials-get` for `get()`. For `create()`, it needs both `publickey-credentials-create` and transient activation. A trusted pointer press in the frame through `PageSession` can provide that activation. The policy check runs first. If it allows the request, `create()` consumes the activation before it checks the relying party ID.

`store()` rejects with `NotSupportedError` (WebAuthn §5.1.5). Its argument must be a `Credential`, which script cannot obtain.

## A host authenticator completes registration and authentication

A host sets `RenderOptions.WebAuthn` to a `WebAuthnHost` with its `Capabilities` and four delegates: `RequestConsentAsync`, `MakeCredentialAsync`, `GetAssertionAsync` and `SignalAsync`. The top-level page and its frames share it. Permissions Policy and the frame checks above decide whether a frame reaches it.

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

The cancellation token of each ceremony delegate is canceled when the ceremony settles, for example when the signal aborts or the timer expires. That is authenticatorCancel (§6.3.4). The token is also canceled when the document's unloading cleanup steps run: the session is disposed, or the frame is removed or navigated. A result that arrives after that starts or settles nothing.

The credential holds the authenticator's output:

- `rawId` and `id` hold the credential ID from the attested credential data.
- `response` is an `AuthenticatorAttestationResponse`. It holds `clientDataJSON`, `attestationObject`, `getAuthenticatorData()`, `getPublicKeyAlgorithm()` and `getTransports()`, with the host's transports unique and sorted.
- `getPublicKey()` returns the DER `SubjectPublicKeyInfo` for ES256, RS256 and Ed25519 keys, and `null` for other algorithms (§5.2.1.1).
- `authenticatorAttachment` reports the attachment that the host reports.
- `getClientExtensionResults()` and `toJSON().clientExtensionResults` hold the `credProps` output when the page requested it, and are empty otherwise.
- `toJSON()` returns a `RegistrationResponseJSON` with base64url buffers.

### get() through the host

After consent, `GetAssertionAsync` receives the inputs of authenticatorGetAssertion (§6.3.3): client data with `type` `"webauthn.get"` and its SHA-256 hash, the RP ID, the `"public-key"` entries of `allowCredentials`, and the user verification requirement (`"preferred"` for an absent or unknown value). `mediation: "silent"` still resolves with `null` without calling the host.

| Host result | Page result |
|---|---|
| Consent `false`, faulted or canceled | `NotAllowedError` |
| `Asserted` that names an allowed credential | Resolves with a `PublicKeyCredential` |
| `Failed` (the user canceled) | `NotAllowedError` |
| `Asserted` with no credential ID and not exactly one allowed credential, a credential outside a non-empty allow list, or authenticator data shorter than 37 bytes | Nothing until the timer expires or the signal aborts (§5.1.4.1) |

`Asserted` may omit the credential ID when the request allowed exactly one credential. That credential is then the one (§5.1.4.2 savedCredentialIds). The response is an `AuthenticatorAssertionResponse` with `clientDataJSON`, `authenticatorData`, `signature` and `userHandle` (`null` when the authenticator returned none). `toJSON()` returns an `AuthenticationResponseJSON` and leaves out `userHandle` when it is null.

### The credProps extension reports discoverability

When `extensions.credProps` is `true` in `create()`, the credential's extension outputs hold `credProps` (§10.1.3). Its `rk` member is the host's `Created.ClientSideDiscoverable`: the requireResidentKey value the authenticator used. A host that cannot be sure, for example because an authenticator may create discoverable credentials unasked, reports `null`, and `rk` is then absent, which means unknown. `credProps` applies only to registration, so `get()` returns no output for it.

### Attestation conveyance

Attestation conveyance `"none"`, also for an absent or unknown `attestation` value, replaces the statement with the §8.7 `none` format, unless it is packed self attestation. The AAGUID stays, as WebAuthn Level 3 requires. `"indirect"`, `"direct"` and `"enterprise"` convey the authenticator's attestation object unaltered. Starling never asks for enterprise attestation.

## Signal methods pass validated signals to the host

`PublicKeyCredential.signalUnknownCredential()`, `signalAllAcceptedCredentials()` and `signalCurrentUserDetails()` follow WebAuthn §5.1.10.

1. A member that is not valid base64url rejects the promise with `TypeError`. This check runs before the RP ID check.
2. The RP ID must be the caller's effective domain or a registrable domain suffix of it, else the promise rejects with `SecurityError` (§5.1.10.1). An opaque origin or an IP address host also gives `SecurityError`. Starling does not support related origin requests.
3. The promise then resolves with `undefined`. With a host, `WebAuthnHost.SignalAsync` receives a `WebAuthnSignal` with the decoded IDs: `UnknownCredential`, `AllAcceptedCredentials` or `CurrentUserDetails`. Without a host no authenticator is available, so nothing else happens.

The page never sees the host's outcome. Starling observes and ignores a faulted task. The token is canceled when the document's unloading cleanup steps run. The signal methods need no user activation and no Permissions Policy feature, as the specification defines none.

## JSON option conversion

`PublicKeyCredential.parseCreationOptionsFromJSON()` (§5.1.8) and `parseRequestOptionsFromJSON()` (§5.1.9) convert the argument by Web IDL dictionary rules, then decode each `Base64URLString` member that maps to a buffer in the result.

- A missing required member, or a value of the wrong type, throws `TypeError`. These checks run before any decode.
- A string that is not base64url throws an `EncodingError` `DOMException`. Starling accepts only the URL-safe alphabet without `=` padding or whitespace, as WebAuthn §3 defines the encoding.
- Each decoded member is a new `ArrayBuffer`. Result members follow Web IDL order: inherited members first, then lexicographic order.
- Omitted members take their IDL defaults, such as `attestation: "none"`, `userVerification: "preferred"` and empty `hints`.
- Extension inputs convert for the members that the WebAuthn IDL defines: `appid`, `appidExclude`, `credProps`, `largeBlob`, `prf` and `remoteClientDataJSON`. Other extension members are dropped. Ceremonies process only `credProps`.
- Enumeration-like `DOMString` members, such as `hints` and `transports`, keep unknown values.

## Not implemented

- Client extension processing other than `credProps`. Ceremonies ignore the other extension inputs, such as `prf` and `largeBlob`.
- `hints`, which do not change the attachment that the host receives.
- Conditional mediation for `create()` and `get()`, and related origin requests. Their capabilities stay `false`.
- `PasswordCredential` and `FederatedCredential`.
