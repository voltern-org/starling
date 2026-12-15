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

    /// <summary>Conditional mediation for <c>get()</c> (WebAuthn §5.1.4.1), or
    /// null when the host does not offer it. Null keeps
    /// <c>isConditionalMediationAvailable()</c> and <c>conditionalGet</c> false,
    /// and <c>get()</c> with <c>mediation: "conditional"</c> rejects with
    /// <c>TypeError</c>.</summary>
    public required WebAuthnConditionalMediation? ConditionalMediation { get; init; }

    /// <summary>Conditional mediation for <c>create()</c> (WebAuthn §5.1.3), or
    /// null when the host does not offer it. Null keeps <c>conditionalCreate</c>
    /// false, and <c>create()</c> with <c>mediation: "conditional"</c> rejects with
    /// <c>NotAllowedError</c>.</summary>
    public required WebAuthnConditionalCreation? ConditionalCreation { get; init; }
}

/// <summary>A host's conditional mediation for <c>create()</c>: it creates a
/// credential without prominent modal user interface, for example to upgrade a
/// password sign-in to a passkey, when the user already consented. Starling
/// does not call <see cref="WebAuthnHost.RequestConsentAsync"/> for such a
/// ceremony, and asks the authenticator for no test of user presence.</summary>
public sealed class WebAuthnConditionalCreation
{
    /// <summary>WebAuthn §5.1.3 and Credential Management §2.3.2: true only when
    /// the host recently mediated an authentication whose origin is the request's
    /// origin, and the user consented to this type of credential creation. The
    /// authentication may have used means other than WebAuthn. Called on the
    /// page's script thread, without prominent modal user interface. False, a
    /// faulted task or a canceled task rejects the page's promise with
    /// <c>NotAllowedError</c>. The token is canceled when the ceremony settles.</summary>
    public required Func<WebAuthnConsentRequest, CancellationToken, Task<bool>> CheckPriorConsentAsync { get; init; }

    /// <summary>True when the host's authenticator can collect user verification
    /// during a conditional creation. False rejects <c>userVerification:
    /// "required"</c> with <c>ConstraintError</c> and sends other requests with
    /// <see cref="UserVerificationRequirement.Discouraged"/>.</summary>
    public required bool UserVerification { get; init; }
}

/// <summary>A host's conditional mediation for <c>get()</c>: it discovers the
/// client-side discoverable credentials for an RP ID and shows them as
/// suggestions, such as autofill entries on a form control whose
/// <c>autocomplete</c> holds the <c>webauthn</c> token. The user's choice of a
/// suggestion is the consent for the assertion, so Starling does not call
/// <see cref="WebAuthnHost.RequestConsentAsync"/>. The tokens are canceled when
/// the ceremony settles, such as when the page aborts it or the document unloads.</summary>
public sealed class WebAuthnConditionalMediation
{
    /// <summary>WebAuthn §6.3.5 silentCredentialDiscovery: the discoverable
    /// credentials for the RP ID, without user interaction. Called on the page's
    /// script thread. Starling drops credentials for another RP ID or outside the
    /// page's <c>allowCredentials</c>. A faulted task counts as none.</summary>
    public required Func<string, CancellationToken, Task<IReadOnlyList<WebAuthnDiscoverableCredential>>> DiscoverCredentialsAsync { get; init; }

    /// <summary>Shows the suggestions in non-modal user interface and completes with
    /// the one the user selects. Called only when at least one credential
    /// remains. Null, or a credential that was not offered, means the user chose
    /// none: the page's promise then stays pending (Credential Management §2.3.2).</summary>
    public required Func<WebAuthnCredentialSuggestions, CancellationToken, Task<WebAuthnDiscoverableCredential?>> ChooseCredentialAsync { get; init; }
}

/// <summary>WebAuthn §6.3.5 DiscoverableCredentialMetadata of type <c>"public-key"</c>.</summary>
/// <param name="CredentialId">The credential ID bytes.</param>
/// <param name="RpId">The credential's RP ID.</param>
/// <param name="UserHandle">The credential's user handle.</param>
/// <param name="Name">The user name from the credential's otherUI, for display.</param>
/// <param name="DisplayName">The user display name from the credential's otherUI.</param>
public sealed record WebAuthnDiscoverableCredential(ReadOnlyMemory<byte> CredentialId, string RpId, ReadOnlyMemory<byte> UserHandle, string Name, string DisplayName);

/// <summary>The credentials to suggest for a conditional <c>get()</c>.</summary>
/// <param name="Origin">The serialized origin of the calling document.</param>
/// <param name="RpId">The relying party identifier.</param>
/// <param name="Credentials">The discovered credentials, in the host's order.</param>
public sealed record WebAuthnCredentialSuggestions(string Origin, string RpId, IReadOnlyList<WebAuthnDiscoverableCredential> Credentials)
{
    /// <summary>The serialized top-level origin when the caller is a frame that
    /// is not same origin with its ancestors. Null otherwise.</summary>
    public string? TopOrigin { get; init; }

    /// <summary>The page's known <c>hints</c> (§5.8.8), most preferred first.</summary>
    public required IReadOnlyList<PublicKeyCredentialHint> Hints { get; init; }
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
/// <param name="LargeBlob">True when the host can store and read large,
/// per-credential blobs (WebAuthn §10.1.5). False keeps <c>largeBlob</c> inputs
/// from the host.</param>
public sealed record WebAuthnHostCapabilities(PlatformAuthenticator PlatformAuthenticator, bool HybridTransport, bool LargeBlob);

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

    /// <summary>authenticatorMakeCredential's requireUserPresence (§6.3.2): false
    /// only for conditional mediation, whose consent the host collected earlier.</summary>
    public required bool RequireUserPresence { get; init; }

    /// <summary>The <c>prf</c> extension input, or null when the page did not
    /// request the extension or its client processing failed. Its non-null
    /// value asks the authenticator to enable the PRF for the new credential.</summary>
    public required WebAuthnPrfInput? Prf { get; init; }

    /// <summary>The <c>largeBlob</c> extension's <c>support</c> (§10.1.5), or null
    /// when the page did not request the extension, its client processing
    /// failed, or the host's capabilities exclude large blobs. With
    /// <see cref="LargeBlobSupport.Required"/>, only an authenticator that stores
    /// large blobs may create the credential.</summary>
    public required LargeBlobSupport? LargeBlob { get; init; }

    /// <summary>The page's known <c>hints</c> (§5.8.8), most preferred first,
    /// each once.</summary>
    public required IReadOnlyList<PublicKeyCredentialHint> Hints { get; init; }
}

/// <summary>WebAuthn §5.8.8 PublicKeyCredentialHint: how the relying party
/// believes the user will complete a ceremony. Hints guide the host's user
/// interface and do not bind it. When a hint contradicts the attachment or a
/// credential's transports, the hint takes precedence.</summary>
public enum PublicKeyCredentialHint
{
    Unknown = 0,

    /// <summary><c>"security-key"</c>: a physical security key.</summary>
    SecurityKey,

    /// <summary><c>"client-device"</c>: a platform authenticator on this device.</summary>
    ClientDevice,

    /// <summary><c>"hybrid"</c>: a general-purpose authenticator such as a
    /// phone. Do not promote the local platform authenticator.</summary>
    Hybrid,
}

/// <summary>WebAuthn §10.1.5 LargeBlobSupport.</summary>
public enum LargeBlobSupport
{
    Unknown = 0,

    /// <summary><c>"preferred"</c>, also for an absent or unknown value.</summary>
    Preferred,

    /// <summary><c>"required"</c>.</summary>
    Required,
}

/// <summary>A large blob operation after the client processing of the
/// <c>largeBlob</c> extension (WebAuthn §10.1.5) for an assertion.</summary>
public abstract record WebAuthnLargeBlobOperation
{
    private WebAuthnLargeBlobOperation()
    {
    }

    /// <summary>After the assertion, read the blob of the credential that signed.</summary>
    public sealed record Read : WebAuthnLargeBlobOperation;

    /// <summary>After the assertion, store <paramref name="Blob"/> for the one
    /// credential in <c>allowCredentials</c>, replacing its blob.</summary>
    /// <param name="Blob">The opaque bytes the relying party stores.</param>
    public sealed record Write(ReadOnlyMemory<byte> Blob) : WebAuthnLargeBlobOperation;
}

/// <summary>Two PRF values (WebAuthn §10.1.4 <c>AuthenticationExtensionsPRFValues</c>):
/// salts sent to an authenticator, or the 32-byte outputs it returns.</summary>
/// <param name="First">The first value.</param>
public sealed record WebAuthnPrfValues(ReadOnlyMemory<byte> First)
{
    /// <summary>The second value, or null when there is none. Starling treats an
    /// empty second output as none.</summary>
    public required ReadOnlyMemory<byte>? Second { get; init; }
}

/// <summary>PRF salts for one credential, from <c>evalByCredential</c>.</summary>
/// <param name="CredentialId">The credential ID bytes.</param>
/// <param name="Salts">The salts to evaluate when that credential signs.</param>
public sealed record WebAuthnPrfCredentialSalts(ReadOnlyMemory<byte> CredentialId, WebAuthnPrfValues Salts);

/// <summary>The <c>prf</c> extension input after client processing (WebAuthn
/// §10.1.4). Each salt is SHA-256("WebAuthn PRF" || 0x00 || page input), so the
/// host never receives the page's raw inputs. An authenticator on CTAP2
/// <c>hmac-secret</c> must use its user-verified PRF.</summary>
public sealed record WebAuthnPrfInput
{
    /// <summary>The salts from <c>eval</c>, or null when it is absent.</summary>
    public required WebAuthnPrfValues? Salts { get; init; }

    /// <summary>The salts from <c>evalByCredential</c>. Always empty for registration.</summary>
    public required IReadOnlyList<WebAuthnPrfCredentialSalts> SaltsByCredential { get; init; }

    /// <summary>§10.1.4 authentication step 4: the salts to evaluate when the
    /// credential <paramref name="credentialId"/> signs, or null for none.</summary>
    public WebAuthnPrfValues? SaltsFor(ReadOnlySpan<byte> credentialId)
    {
        foreach (var entry in SaltsByCredential)
        {
            if (entry.CredentialId.Span.SequenceEqual(credentialId))
            {
                return entry.Salts;
            }
        }

        return Salts;
    }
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

    /// <summary>The <c>prf</c> extension input, or null when the page did not
    /// request the extension or its client processing failed.</summary>
    public required WebAuthnPrfInput? Prf { get; init; }

    /// <summary>The <c>largeBlob</c> operation (§10.1.5), or null when the page
    /// requested none, its client processing failed, or the host's capabilities
    /// exclude large blobs.</summary>
    public required WebAuthnLargeBlobOperation? LargeBlob { get; init; }

    /// <summary>The page's known <c>hints</c> (§5.8.8), most preferred first,
    /// each once.</summary>
    public required IReadOnlyList<PublicKeyCredentialHint> Hints { get; init; }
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

        /// <summary>The PRF outputs for <see cref="WebAuthnPrfInput.SaltsFor"/> of
        /// the signing credential, or null when the authenticator evaluated none.</summary>
        public required WebAuthnPrfValues? PrfResults { get; init; }

        /// <summary>The blob read for a <see cref="WebAuthnLargeBlobOperation.Read"/>
        /// request, or null when the read failed or found none. Starling treats
        /// an empty blob as none.</summary>
        public required ReadOnlyMemory<byte>? LargeBlob { get; init; }

        /// <summary>True when a <see cref="WebAuthnLargeBlobOperation.Write"/>
        /// request stored its blob. Read only for such a request.</summary>
        public required bool LargeBlobWritten { get; init; }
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

        /// <summary>Whether the PRF is available for the new credential: the
        /// <c>prf</c> output's <c>enabled</c>. False when the authenticator did not
        /// report it, as with an absent hmac-secret output (§10.1.4). Read only
        /// when the request had a PRF input.</summary>
        public required bool PrfEnabled { get; init; }

        /// <summary>The PRF outputs for the request's salts, or null when the
        /// authenticator evaluated none at creation.</summary>
        public required WebAuthnPrfValues? PrfResults { get; init; }

        /// <summary>True when the new credential can store large blobs. Read only
        /// when the request had a <c>largeBlob</c> input. False for a
        /// <see cref="LargeBlobSupport.Required"/> request is an authenticator error.</summary>
        public required bool LargeBlobSupported { get; init; }
    }

    /// <summary>The user consented and the authenticator holds a credential
    /// from <c>excludeCredentials</c>: the page sees <c>InvalidStateError</c>.</summary>
    public sealed record Excluded : WebAuthnMakeCredentialResult;

    /// <summary>The user canceled the operation: the page sees
    /// <c>NotAllowedError</c> at once.</summary>
    public sealed record Failed : WebAuthnMakeCredentialResult;
}
