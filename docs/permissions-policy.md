# Permissions Policy

Starling decides which frames may use powerful features with the [Permissions Policy Working Draft of 26 October 2026](https://www.w3.org/TR/2026/WD-permissions-policy-1-20261026/). Each document gets a policy when a page session or `StarlingEngine` creates it. A feature API calls one shared check before it acts.

The default allowlist is `'self'` for each supported feature.

| Token | Feature |
|---|---|
| `camera` | Camera capture |
| `display-capture` | Screen capture |
| `encrypted-media` | Encrypted Media Extensions |
| `focus-without-user-activation` | Script `focus()` without transient activation |
| `fullscreen` | Fullscreen display in the host viewport |
| `microphone` | Microphone capture |
| `publickey-credentials-create` | Web Authentication credential creation |
| `publickey-credentials-get` | Web Authentication assertions |

A policy only limits access. User consent and device access stay with each feature's host.

## How frames inherit features

- A top-level document allows each feature for its own origin.
- A same-origin frame inherits each feature that its parent allows.
- Use the iframe's `allow` attribute to grant a feature to a cross-origin frame. For example, `allow="camera; microphone"` names two features. A token alone or `'src'` names the origin of the frame's `src`. `'self'` names the parent's origin. `*` names every origin.
- The `allowfullscreen` attribute is equivalent to `allow="fullscreen *"` unless `allow` has an explicit `fullscreen` directive.
- A parent cannot delegate a feature that it does not have.
- A `Permissions-Policy` response header can restrict a document, such as `camera=()` or `camera=(self "https://cdn.example")`. A header cannot enable a feature that the document did not inherit.
- A sandboxed frame without `allow-same-origin` has an opaque origin. Only `*` delegates a feature to it.
- A `srcdoc` frame and the initial `about:blank` take the parent's origin.

See §9.7 "Define an inherited policy for feature in container at origin" and §9.3 "Parse policy directive".

## Read a policy from script

`document.permissionsPolicy` and `iframe.permissionsPolicy` return a `PermissionsPolicy` object (§7.2):

- `allowsFeature(feature, origin?)` answers for the default origin or for another origin.
- `features()` lists the supported tokens.
- `allowedFeatures()` lists the allowed tokens.
- `getAllowlistForFeature(feature)` returns `*`, the allowed origins and source expressions, or an empty list.

The default origin of a document's object is the document's origin. A frame's object reads the iframe's attributes at each call. It does not read the loaded document or its header, so it never shows how a cross-origin document restricted itself.

## Check a feature from an API

Call the check on the associated document of the calling window before the API acts:

```csharp
using Starling.Js.Hosting;
using Starling.Net.Permissions;

if (!DocumentPermissionsPolicies.IsAllowedToUse(document, PolicyControlledFeature.Camera))
{
    // Reject as the feature's spec requires, usually with a NotAllowedError DOMException.
}
```

`IsAllowedToUse` implements HTML "allowed to use". It returns true only when all of these are true:

- A navigation opened the document.
- The document is fully active. Each iframe up to the top is connected, and no navigation has replaced the top-level document. A page session also deactivates its document when it ends.
- The policy enables the feature for the document's origin.

It returns false for a document from `DOMParser` or a worker's stand-in document. It throws `ArgumentOutOfRangeException` for `PolicyControlledFeature.Unknown`. `PolicyControlledFeatures.FromToken` maps a token such as `"camera"` to the enum.

A host or test that builds a window without a navigation calls `DocumentPermissionsPolicies.Open(document, container: null, origin, PermissionsPolicyHeader.None)` first.

## Limits

- Starling does not send violation reports. It ignores `report-to` and `Permissions-Policy-Report-Only`.
- Workers have no policy. The specification leaves worker policies open.
