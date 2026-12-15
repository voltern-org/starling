// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting;

/// <summary>
/// An authenticator and consent prompt that a host offers to WebAuthn
/// ceremonies. Without a host, no ceremony reaches an authenticator. Starling
/// asks for consent first and calls the authenticator only after the user
/// grants it. Starling builds the client data and reads the credential from the
/// authenticator's own output; it never creates key material.
/// </summary>
public sealed class WebAuthnHost
{
    /// <summary>What the host's authenticators support. Pages read it through
    /// <c>getClientCapabilities()</c> and <c>isUserVerifyingPlatformAuthenticatorAvailable()</c>.</summary>
    public required WebAuthnHostCapabilities Capabilities { get; init; }

    /// <summary>Asks the user whether the page may run the ceremony. Called on
    /// the page's script thread. The task may complete on any thread. False, a
    /// faulted task or a canceled task denies the ceremony with
    /// <c>NotAllowedError</c>. The token is canceled when the ceremony settles,
    /// such as when the page aborts it or its timer expires.</summary>
    public required Func<WebAuthnConsentRequest, CancellationToken, Task<bool>> RequestConsentAsync { get; init; }

    /// <summary>WebAuthn §6.3.2 authenticatorMakeCredential. Called on the
    /// page's script thread after consent. The task may complete on any thread.
    /// A faulted or canceled task, or an attestation object that the client
    /// cannot read, is an authenticator error: as WebAuthn §5.1.3 step 22
    /// requires, the page sees no error until the ceremony's timer expires or
    /// its signal aborts. The token is canceled when the ceremony settles, which
    /// is authenticatorCancel.</summary>
    public required Func<WebAuthnMakeCredentialRequest, CancellationToken, Task<WebAuthnMakeCredentialResult>> MakeCredentialAsync { get; init; }

    /// <summary>WebAuthn §6.3.3 authenticatorGetAssertion. Called on the page's
    /// script thread after consent. Errors and cancellation behave as for
    /// <see cref="MakeCredentialAsync"/>. An assertion whose credential ID the
    /// client cannot accept is also an authenticator error.</summary>
    public required Func<WebAuthnGetAssertionRequest, CancellationToken, Task<WebAuthnGetAssertionResult>> GetAssertionAsync { get; init; }

    /// <summary>WebAuthn §5.1.10 signal methods: passes a validated signal to the
    /// host's authenticators, which apply the unknownCredentialId,
    /// allAcceptedCredentialIds or currentUserDetails action to their own
    /// credentials. Called on the page's script thread after the page's promise
    /// resolves. Starling ignores the task's outcome. The token is canceled when
    /// the document's unloading cleanup steps run.</summary>
    public required Func<WebAuthnSignal, CancellationToken, Task> SignalAsync { get; init; }
}

/// <summary>A relying party's signal about its credentials (WebAuthn §5.1.10).
/// The RP ID is validated for the calling origin and every ID is decoded.</summary>
public abstract record WebAuthnSignal
{
    private WebAuthnSignal()
    {
    }

    /// <summary><c>signalUnknownCredential()</c>: the relying party does not
    /// recognize the credential. Authenticators may remove or hide it (§5.1.10.2).</summary>
    public sealed record UnknownCredential(string RpId, ReadOnlyMemory<byte> CredentialId) : WebAuthnSignal;

    /// <summary><c>signalAllAcceptedCredentials()</c>: the complete list of the
    /// user's credentials the relying party accepts. Authenticators may remove or
    /// hide the user's other credentials for the RP ID, and show again hidden ones
    /// that are listed (§5.1.10.3).</summary>
    public sealed record AllAcceptedCredentials(string RpId, ReadOnlyMemory<byte> UserId, IReadOnlyList<ReadOnlyMemory<byte>> AcceptedCredentialIds)
        : WebAuthnSignal;

    /// <summary><c>signalCurrentUserDetails()</c>: the user's current name and
    /// display name. Authenticators may update the credential's user
    /// information (§5.1.10.4).</summary>
    public sealed record CurrentUserDetails(string RpId, ReadOnlyMemory<byte> UserId, string Name, string DisplayName) : WebAuthnSignal;
}

/// <summary>The platform authenticator a host offers (WebAuthn §6.2).</summary>
public enum PlatformAuthenticator
{
    /// <summary>No platform authenticator, or none that performs user verification.</summary>
    Unavailable = 0,

    /// <summary>A user-verifying platform authenticator.</summary>
    UserVerifying,

    /// <summary>A passkey platform authenticator: a user-verifying platform
    /// authenticator that creates client-side discoverable credentials.</summary>
    Passkey,
}

/// <summary>The WebAuthn client capabilities (§5.8.7) a host's authenticators provide.</summary>
/// <param name="PlatformAuthenticator">The platform authenticator the host offers.</param>
/// <param name="HybridTransport">True when the host reaches authenticators over the
/// <c>hybrid</c> transport, such as a phone.</param>
public sealed record WebAuthnHostCapabilities(PlatformAuthenticator PlatformAuthenticator, bool HybridTransport);

/// <summary>The kind of WebAuthn ceremony.</summary>
public enum WebAuthnCeremonyKind
{
    Unknown = 0,

    /// <summary><c>navigator.credentials.create()</c>.</summary>
    Registration,

    /// <summary><c>navigator.credentials.get()</c>.</summary>
    Authentication,
}

/// <summary>A page's request to run a ceremony.</summary>
/// <param name="Kind">The ceremony.</param>
/// <param name="Origin">The serialized origin of the calling document.</param>
/// <param name="RpId">The relying party identifier the credential is scoped to.</param>
public sealed record WebAuthnConsentRequest(WebAuthnCeremonyKind Kind, string Origin, string RpId)
{
    /// <summary>The serialized top-level origin when the caller is a frame that
    /// is not same origin with its ancestors. Null otherwise. Hosts should show
    /// it, as WebAuthn §5.1.3 step 2 asks.</summary>
    public string? TopOrigin { get; init; }
}

/// <summary>WebAuthn §5.4.6 ResidentKeyRequirement.</summary>
public enum ResidentKeyRequirement
{
    Unknown = 0,
    Discouraged,
    Preferred,
    Required,
}

/// <summary>WebAuthn §5.8.6 UserVerificationRequirement.</summary>
public enum UserVerificationRequirement
{
    Unknown = 0,
    Discouraged,
    Preferred,
    Required,
}

/// <summary>WebAuthn §5.4.5 AuthenticatorAttachment.</summary>
public enum AuthenticatorAttachment
{
    Unknown = 0,

    /// <summary><c>"platform"</c>.</summary>
    Platform,

    /// <summary><c>"cross-platform"</c>.</summary>
    CrossPlatform,
}

/// <summary>A credential descriptor from <c>excludeCredentials</c> or <c>allowCredentials</c>.</summary>
/// <param name="CredentialId">The credential ID bytes.</param>
/// <param name="Transports">The transport hints, possibly with values the host does not know.</param>
public sealed record WebAuthnCredentialDescriptor(ReadOnlyMemory<byte> CredentialId, IReadOnlyList<string> Transports);

/// <summary>The inputs of authenticatorMakeCredential (WebAuthn §6.3.2) and the
/// authenticator selection criteria (§5.1.3 step 22) the host applies.</summary>
public sealed record WebAuthnMakeCredentialRequest
{
    /// <summary>SHA-256 of <see cref="ClientDataJson"/>.</summary>
    public required ReadOnlyMemory<byte> ClientDataHash { get; init; }

    /// <summary>The serialized client data (§5.8.1.1) that the hash covers.</summary>
    public required ReadOnlyMemory<byte> ClientDataJson { get; init; }

    public required string RpId { get; init; }

    public required string RpName { get; init; }

    /// <summary>The user handle, 1 to 64 bytes.</summary>
    public required ReadOnlyMemory<byte> UserId { get; init; }

    public required string UserName { get; init; }

    public required string UserDisplayName { get; init; }

    /// <summary>COSE algorithm identifiers of type <c>"public-key"</c>, in the
    /// page's order of preference.</summary>
    public required IReadOnlyList<int> Algorithms { get; init; }

    public required IReadOnlyList<WebAuthnCredentialDescriptor> ExcludeCredentials { get; init; }

    /// <summary>The attachment the authenticator must have, or null for any.</summary>
    public required AuthenticatorAttachment? Attachment { get; init; }

    public required ResidentKeyRequirement ResidentKey { get; init; }

    public required UserVerificationRequirement UserVerification { get; init; }

    /// <summary>The attestation statement formats the authenticator may use,
    /// most preferred first. Empty leaves the choice to it.</summary>
    public required IReadOnlyList<string> AttestationFormats { get; init; }
}

/// <summary>The inputs of authenticatorGetAssertion (WebAuthn §6.3.3).</summary>
public sealed record WebAuthnGetAssertionRequest
{
    /// <summary>SHA-256 of <see cref="ClientDataJson"/>.</summary>
    public required ReadOnlyMemory<byte> ClientDataHash { get; init; }

    /// <summary>The serialized client data (§5.8.1.1) that the hash covers.</summary>
    public required ReadOnlyMemory<byte> ClientDataJson { get; init; }

    public required string RpId { get; init; }

    /// <summary>The credentials the relying party accepts. Empty lets the
    /// authenticator offer any discoverable credential for the RP ID.</summary>
    public required IReadOnlyList<WebAuthnCredentialDescriptor> AllowCredentials { get; init; }

    public required UserVerificationRequirement UserVerification { get; init; }
}

/// <summary>The outcome of authenticatorGetAssertion.</summary>
public abstract record WebAuthnGetAssertionResult
{
    private WebAuthnGetAssertionResult()
    {
    }

    /// <summary>The authenticator signed an assertion.</summary>
    /// <param name="AuthenticatorData">The authenticator data (§6.1) the signature covers.</param>
    /// <param name="Signature">The assertion signature over the authenticator data and client data hash.</param>
    /// <param name="Attachment">The attachment of the authenticator that signed.</param>
    public sealed record Asserted(ReadOnlyMemory<byte> AuthenticatorData, ReadOnlyMemory<byte> Signature, AuthenticatorAttachment Attachment)
        : WebAuthnGetAssertionResult
    {
        /// <summary>The ID of the credential that signed. Null is allowed only
        /// when the request allowed exactly one credential, which is then the one.</summary>
        public ReadOnlyMemory<byte>? CredentialId { get; init; }

        /// <summary>The credential's user handle, or null when the authenticator returned none.</summary>
        public ReadOnlyMemory<byte>? UserHandle { get; init; }
    }

    /// <summary>The user canceled the operation: the page sees
    /// <c>NotAllowedError</c> at once.</summary>
    public sealed record Failed : WebAuthnGetAssertionResult;
}

/// <summary>The outcome of authenticatorMakeCredential.</summary>
public abstract record WebAuthnMakeCredentialResult
{
    private WebAuthnMakeCredentialResult()
    {
    }

    /// <summary>The authenticator created a credential.</summary>
    /// <param name="AttestationObject">The CBOR attestation object (§6.5.4) exactly
    /// as the authenticator returned it.</param>
    /// <param name="Attachment">The attachment of the authenticator that created it.</param>
    public sealed record Created(ReadOnlyMemory<byte> AttestationObject, AuthenticatorAttachment Attachment) : WebAuthnMakeCredentialResult
    {
        /// <summary>The transports the authenticator is believed to support.
        /// Empty when the host does not know them.</summary>
        public IReadOnlyList<string> Transports { get; init; } = [];

        /// <summary>The requireResidentKey value the authenticator used: true for a
        /// client-side discoverable credential, false for a server-side one. Null
        /// when the host cannot be sure, such as for an authenticator that may
        /// create discoverable credentials unasked. It is the <c>credProps</c>
        /// extension's <c>rk</c> output (§10.1.3).</summary>
        public required bool? ClientSideDiscoverable { get; init; }
    }

    /// <summary>The user consented and the authenticator holds a credential
    /// from <c>excludeCredentials</c>: the page sees <c>InvalidStateError</c>.</summary>
    public sealed record Excluded : WebAuthnMakeCredentialResult;

    /// <summary>The user canceled the operation: the page sees
    /// <c>NotAllowedError</c> at once.</summary>
    public sealed record Failed : WebAuthnMakeCredentialResult;
}
