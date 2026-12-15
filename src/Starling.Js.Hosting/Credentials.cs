// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using Starling.Net.Http.Cookies;
using Starling.Url;
namespace Starling.Js.Hosting;

/// <summary>Credential Management "Credential": the base of every credential type.</summary>
public abstract class Credential
{
    private protected Credential(string id)
    {
        Id = id;
    }

    public string Id { get; }

    /// <summary>The credential type's [[type]] slot, such as <c>"public-key"</c>.</summary>
    public abstract string Type { get; }
}

/// <summary>Web Authentication "PublicKeyCredential". Only a ceremony that a
/// host authenticator completed creates one.</summary>
public sealed class PublicKeyCredential : Credential
{
    private PublicKeyCredential(ReadOnlyMemory<byte> rawId, AuthenticatorResponse response)
        : base(System.Buffers.Text.Base64Url.EncodeToString(rawId.Span))
    {
        RawId = rawId;
        Response = response;
    }

    public override string Type => CredentialsContainer.PublicKeyType;

    /// <summary>The credential ID that the authenticator returned.</summary>
    public ReadOnlyMemory<byte> RawId { get; }

    public AuthenticatorResponse Response { get; }

    /// <summary>The attachment of the authenticator that answered, or null when it is not known.</summary>
    public required AuthenticatorAttachment? Attachment { get; init; }

    /// <summary>The <c>credProps</c> client extension output (§10.1.3), or null
    /// when the ceremony did not process the extension.</summary>
    public required CredentialPropertiesOutput? CredentialProperties { get; init; }

    /// <summary>The <c>authenticatorAttachment</c> attribute: the attachment's keyword, or null.</summary>
    public string? AuthenticatorAttachmentKeyword => Attachment switch
    {
        Hosting.AuthenticatorAttachment.Platform => "platform",
        Hosting.AuthenticatorAttachment.CrossPlatform => "cross-platform",
        _ => null,
    };

    /// <summary>WebAuthn §5.1.3 constructCredentialAlg: the credential that an
    /// authenticator's attestation object describes. Null when the bytes are not
    /// an attestation object with attested credential data.</summary>
    /// <param name="clientDataJson">The serialized client data that the host's authenticator signed.</param>
    /// <param name="created">The authenticator's result.</param>
    /// <param name="anonymize">True for attestation conveyance <c>"none"</c>.</param>
    /// <param name="credProps">True when the page requested the <c>credProps</c> extension.</param>
    public static PublicKeyCredential? FromRegistration(ReadOnlyMemory<byte> clientDataJson, WebAuthnMakeCredentialResult.Created created, bool anonymize,
        bool credProps)
    {
        ArgumentNullException.ThrowIfNull(created);
        if (AttestationObject.Read(created.AttestationObject, anonymize) is not { } attestation)
        {
            return null;
        }

        string[] transports = [.. created.Transports.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var response = new AuthenticatorAttestationResponse(clientDataJson.ToArray(), attestation, transports);
        return new PublicKeyCredential(attestation.CredentialId.ToArray(), response)
        {
            Attachment = created.Attachment,
            CredentialProperties = credProps ? new CredentialPropertiesOutput { ResidentKey = created.ClientSideDiscoverable } : null,
        };
    }

    /// <summary>WebAuthn §5.1.4.1 constructAssertionAlg: the credential that an
    /// authenticator's assertion describes. Null when the assertion names no
    /// credential, names one outside a non-empty allow list, or holds
    /// authenticator data shorter than its 37 fixed bytes.</summary>
    /// <param name="clientDataJson">The serialized client data that the authenticator signed.</param>
    /// <param name="allowCredentials">The allow list the authenticator received.</param>
    /// <param name="asserted">The authenticator's result.</param>
    public static PublicKeyCredential? FromAssertion(ReadOnlyMemory<byte> clientDataJson, IReadOnlyList<WebAuthnCredentialDescriptor> allowCredentials,
        WebAuthnGetAssertionResult.Asserted asserted)
    {
        ArgumentNullException.ThrowIfNull(allowCredentials);
        ArgumentNullException.ThrowIfNull(asserted);
        var credentialId = asserted.CredentialId ?? (allowCredentials is [var only] ? (ReadOnlyMemory<byte>?)only.CredentialId : null);
        if (credentialId is not { } id || asserted.AuthenticatorData.Length < 37)
        {
            return null;
        }

        if (allowCredentials.Count > 0 && !allowCredentials.Any(c => c.CredentialId.Span.SequenceEqual(id.Span)))
        {
            return null;
        }

        // An untyped null here would convert through T[] to an empty, non-null memory.
        ReadOnlyMemory<byte>? userHandle = asserted.UserHandle is { } handle ? handle.ToArray() : (ReadOnlyMemory<byte>?)null;
        var response = new AuthenticatorAssertionResponse(clientDataJson.ToArray(), asserted.AuthenticatorData.ToArray(), asserted.Signature.ToArray(), userHandle);
        return new PublicKeyCredential(id.ToArray(), response) { Attachment = asserted.Attachment, CredentialProperties = null };
    }
}

/// <summary>WebAuthn §10.1.3 <c>CredentialPropertiesOutput</c>.</summary>
public sealed record CredentialPropertiesOutput
{
    /// <summary>The <c>rk</c> member: whether the credential is client-side
    /// discoverable. Null leaves the member out, which means unknown.</summary>
    public required bool? ResidentKey { get; init; }
}

/// <summary>WebAuthn §5.2 "AuthenticatorResponse".</summary>
public abstract class AuthenticatorResponse
{
    private protected AuthenticatorResponse(ReadOnlyMemory<byte> clientDataJson)
    {
        ClientDataJSON = clientDataJson;
    }

    /// <summary>The serialized client data that the authenticator signed over.</summary>
    public ReadOnlyMemory<byte> ClientDataJSON { get; }
}

/// <summary>WebAuthn §5.2.1 "AuthenticatorAttestationResponse": the parts of an
/// attestation object that an authenticator returned for a new credential.</summary>
public sealed class AuthenticatorAttestationResponse : AuthenticatorResponse
{
    private readonly string[] _transports;

    internal AuthenticatorAttestationResponse(ReadOnlyMemory<byte> clientDataJson, AttestationObject attestation, string[] transports)
        : base(clientDataJson)
    {
        AttestationObject = attestation.Bytes;
        AuthenticatorData = attestation.AuthenticatorData;
        PublicKeyAlgorithm = attestation.PublicKeyAlgorithm;
        PublicKey = attestation.SubjectPublicKeyInfo;
        _transports = transports;
    }

    public ReadOnlyMemory<byte> AttestationObject { get; }

    public ReadOnlyMemory<byte> AuthenticatorData { get; }

    /// <summary>The COSE algorithm of the credential public key.</summary>
    public int PublicKeyAlgorithm { get; }

    /// <summary>The DER SubjectPublicKeyInfo of the credential public key, or
    /// null when its algorithm is not ES256, RS256 or Ed25519.</summary>
    public ReadOnlyMemory<byte>? PublicKey { get; }

    /// <summary>§5.2.1.2 getTransports(): unique values in lexicographic order.</summary>
    public string[] GetTransports() => [.. _transports];

    public ReadOnlyMemory<byte> GetAuthenticatorData() => AuthenticatorData;

    public int GetPublicKeyAlgorithm() => PublicKeyAlgorithm;
}

/// <summary>WebAuthn §5.2.2 "AuthenticatorAssertionResponse": an authenticator's
/// signature over a challenge with an existing credential.</summary>
public sealed class AuthenticatorAssertionResponse : AuthenticatorResponse
{
    internal AuthenticatorAssertionResponse(ReadOnlyMemory<byte> clientDataJson, ReadOnlyMemory<byte> authenticatorData, ReadOnlyMemory<byte> signature,
        ReadOnlyMemory<byte>? userHandle)
        : base(clientDataJson)
    {
        AuthenticatorData = authenticatorData;
        Signature = signature;
        UserHandle = userHandle;
    }

    public ReadOnlyMemory<byte> AuthenticatorData { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    /// <summary>The credential's user handle, or null when the authenticator returned none.</summary>
    public ReadOnlyMemory<byte>? UserHandle { get; }
}

/// <summary>Credential Management "CredentialsContainer", the object behind
/// <c>navigator.credentials</c>, and the WebAuthn client capabilities it
/// reports. Without a host, every capability is unavailable.</summary>
/// <param name="host">The authenticator the host offers, or null for none.</param>
public sealed class CredentialsContainer(WebAuthnHost? host)
{
    /// <summary>The authenticator and consent prompt the host offers, or null
    /// when no ceremony can reach an authenticator.</summary>
    public WebAuthnHost? Host { get; } = host;

    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Canceled when the document's unloading cleanup steps run.
    /// Pending ceremonies then cancel their host work.</summary>
    public CancellationToken Lifetime => _lifetime.Token;

    /// <summary>HTML "unloading document cleanup steps" for the credentials container.</summary>
    public void Close() => _lifetime.Cancel();

    /// <summary>WebAuthn <c>PublicKeyCredential</c>'s [[type]].</summary>
    public const string PublicKeyType = "public-key";

    private readonly HashSet<string> _activeCredentialTypes = new(StringComparer.Ordinal);

    /// <summary>Credential Management: whether the window's active credential
    /// types contain <paramref name="type"/>, so an operation of that type is pending.</summary>
    public bool IsOperationActive(string type) => _activeCredentialTypes.Contains(type);

    /// <summary>Credential Management: appends <paramref name="type"/> to the
    /// window's active credential types.</summary>
    public void BeginOperation(string type) => _activeCredentialTypes.Add(type);

    /// <summary>Credential Management "react to p": removes <paramref name="type"/>
    /// from the active credential types once the operation's promise settles.</summary>
    public void EndOperation(string type) => _activeCredentialTypes.Remove(type);

    /// <summary>WebAuthn §15.1: the lifetime timer of a ceremony, in
    /// milliseconds. A requested timeout is corrected to the recommended range
    /// of 300000 to 600000; without one, the recommended default of 300000 applies.</summary>
    public static int CeremonyTimeoutMilliseconds(uint? requested) =>
        requested is { } milliseconds ? (int)Math.Clamp(milliseconds, 300_000u, 600_000u) : 300_000;

    /// <summary>WebAuthn §5.1 <c>isConditionalMediationAvailable()</c>.</summary>
    public bool ConditionalMediationAvailable => false;

    /// <summary>WebAuthn §5.1.6 <c>isUserVerifyingPlatformAuthenticatorAvailable()</c>:
    /// true when the host offers a user-verifying or passkey platform authenticator.</summary>
    public bool UserVerifyingPlatformAuthenticatorAvailable =>
        Host?.Capabilities.PlatformAuthenticator is PlatformAuthenticator.UserVerifying or PlatformAuthenticator.Passkey;

    /// <summary>WebAuthn §5.1.7 <c>getClientCapabilities()</c>: each §5.8.7
    /// ClientCapability value, then one <c>extension:</c> key for each extension
    /// the client processes, sorted in ascending lexicographical order. Starling
    /// supports neither conditional mediation nor related origins, so those stay
    /// false. The signal methods and extensions report true only with a host,
    /// because only a host's authenticators act on them.</summary>
    public IReadOnlyList<(string Name, bool Supported)> ClientCapabilities
    {
        get
        {
            var platform = Host?.Capabilities.PlatformAuthenticator ?? PlatformAuthenticator.Unavailable;
            var hybrid = Host?.Capabilities.HybridTransport ?? false;
            List<(string Name, bool Supported)> capabilities =
            [
                ("conditionalCreate", false),
                ("conditionalGet", false),
                ("hybridTransport", hybrid),

                // A passkey platform authenticator is reachable locally or through hybrid transport.
                ("passkeyPlatformAuthenticator", platform == PlatformAuthenticator.Passkey || hybrid),
                ("relatedOrigins", false),
                ("signalAllAcceptedCredentials", Host is not null),
                ("signalCurrentUserDetails", Host is not null),
                ("signalUnknownCredential", Host is not null),
                ("userVerifyingPlatformAuthenticator", UserVerifyingPlatformAuthenticatorAvailable),
            ];
            if (Host is not null)
            {
                capabilities.Add(("extension:credProps", true));
            }

            return [.. capabilities.OrderBy(c => c.Name, StringComparer.Ordinal)];
        }
    }
}

/// <summary>WebAuthn relying party identifiers (RP IDs).</summary>
public static class RelyingPartyIds
{
    private static readonly SearchValues<char> NotInHost = SearchValues.Create("/\\?#@:");

    /// <summary>WebAuthn §5.1.3 step 7: the effective domain of a tuple
    /// origin, when its host is a valid domain. Null for an opaque origin or an
    /// IP address host.</summary>
    public static string? EffectiveDomain(Origin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (origin.IsOpaque || UrlParser.Parse(origin.Serialize()) is not { IsOk: true, Value.Host: { } host })
        {
            return null;
        }

        return IsDomain(host) ? host : null;
    }

    /// <summary>HTML "is a registrable domain suffix of or is equal to": whether
    /// <paramref name="hostSuffixString"/> names <paramref name="originalHost"/>
    /// or one of its parent domains below the public suffix.</summary>
    public static bool IsRegistrableDomainSuffixOfOrEqualTo(string hostSuffixString, string originalHost)
    {
        ArgumentNullException.ThrowIfNull(hostSuffixString);
        ArgumentNullException.ThrowIfNull(originalHost);
        if (ParseHost(hostSuffixString) is not { } hostSuffix)
        {
            return false;
        }

        if (hostSuffix == originalHost)
        {
            return true;
        }

        if (!IsDomain(hostSuffix) || !IsDomain(originalHost) || !EndsWithLabels(originalHost, hostSuffix))
        {
            return false;
        }

        var suffixes = PublicSuffixList.Default;
        return !suffixes.IsPublicSuffix(hostSuffix) && !EndsWithLabels(PublicSuffix(suffixes, originalHost), hostSuffix);
    }

    // URL host parser. The URL parser removes tabs and newlines and ends the
    // host at a delimiter, so input that the host parser alone rejects fails here.
    private static string? ParseHost(string input)
    {
        if (input.Length == 0 || input.AsSpan().ContainsAny(NotInHost) || input.AsSpan().ContainsAnyInRange('\0', ' '))
        {
            return null;
        }

        return UrlParser.Parse("https://" + input + "/") is { IsOk: true, Value.Host: { } host } ? host : null;
    }

    // A serialized IPv6 host starts with '['. The URL parser serializes every
    // IPv4 host in dotted decimal form.
    private static bool IsDomain(string host) =>
        host.Length > 0 && host[0] != '[' && !System.Net.IPAddress.TryParse(host, out _);

    private static bool EndsWithLabels(string host, string suffix) =>
        host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.Ordinal) && host[^(suffix.Length + 1)] == '.';

    private static string PublicSuffix(PublicSuffixList suffixes, string host) =>
        suffixes.RegistrableDomain(host) is { } registrable ? registrable[(registrable.IndexOf('.') + 1)..] : host;
}
