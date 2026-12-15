// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting;

/// <summary>Credential Management "Credential": the base of every credential type.</summary>
public abstract class Credential(string id)
{
    public string Id { get; } = id;

    /// <summary>The credential type's [[type]] slot, such as <c>"public-key"</c>.</summary>
    public abstract string Type { get; }
}

/// <summary>Web Authentication "PublicKeyCredential". Only a WebAuthn ceremony
/// creates one.</summary>
public sealed class PublicKeyCredential(string id) : Credential(id)
{
    public override string Type => "public-key";
}

/// <summary>Credential Management "CredentialsContainer", the object behind
/// <c>navigator.credentials</c>, and the WebAuthn client capabilities it
/// reports. Starling has no authenticator, so every capability is known to be
/// unavailable.</summary>
public sealed class CredentialsContainer
{
    /// <summary>WebAuthn §5.1 <c>isConditionalMediationAvailable()</c>.</summary>
    public bool ConditionalMediationAvailable => false;

    /// <summary>WebAuthn §5.1.6 <c>isUserVerifyingPlatformAuthenticatorAvailable()</c>.</summary>
    public bool UserVerifyingPlatformAuthenticatorAvailable => false;

    /// <summary>WebAuthn §5.1.7 <c>getClientCapabilities()</c>: each §5.8.7
    /// ClientCapability value, sorted in ascending lexicographical order. No
    /// extension is listed, because the client processes none.</summary>
    public IReadOnlyList<(string Name, bool Supported)> ClientCapabilities { get; } =
        [.. new[]
        {
            "conditionalCreate", "conditionalGet", "hybridTransport", "passkeyPlatformAuthenticator",
            "relatedOrigins", "signalAllAcceptedCredentials", "signalCurrentUserDetails",
            "signalUnknownCredential", "userVerifyingPlatformAuthenticator",
        }.Order(StringComparer.Ordinal).Select(name => (name, false))];
}
