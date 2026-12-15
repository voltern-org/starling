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

    /// <summary>The <c>prf</c> client extension output (§10.1.4), or null when
    /// the ceremony did not process the extension.</summary>
    public required PrfOutputs? Prf { get; init; }

    /// <summary>The <c>largeBlob</c> client extension output (§10.1.5), or null
    /// when the ceremony did not process the extension.</summary>
    public required LargeBlobOutputs? LargeBlob { get; init; }

    /// <summary>The <c>authenticatorAttachment</c> attribute: the attachment's keyword, or null.</summary>
    public string? AuthenticatorAttachmentKeyword => Attachment switch
    {
        Hosting.AuthenticatorAttachment.Platform => "platform",
        Hosting.AuthenticatorAttachment.CrossPlatform => "cross-platform",
        _ => null,
    };

    /// <summary>WebAuthn §5.1.3 constructCredentialAlg: the credential that an
    /// authenticator's attestation object describes. Null when the bytes are not
    /// an attestation object with attested credential data, or when a
    /// <c>largeBlob</c> support of <c>"required"</c> got a credential that cannot
    /// store large blobs.</summary>
    /// <param name="request">The request the authenticator received.</param>
    /// <param name="created">The authenticator's result.</param>
    /// <param name="anonymize">True for attestation conveyance <c>"none"</c>.</param>
    /// <param name="credProps">True when the page requested the <c>credProps</c> extension.</param>
    /// <param name="largeBlob">The page's processed <c>largeBlob</c> support, or null.
    /// The request holds it only for a host that stores large blobs.</param>
    public static PublicKeyCredential? FromRegistration(WebAuthnMakeCredentialRequest request, WebAuthnMakeCredentialResult.Created created, bool anonymize,
        bool credProps, LargeBlobSupport? largeBlob)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(created);
        if (AttestationObject.Read(created.AttestationObject, anonymize) is not { } attestation)
        {
            return null;
        }

        // §10.1.5: support "required" admits only authenticators that store large blobs.
        var largeBlobSupported = request.LargeBlob is not null && created.LargeBlobSupported;
        if (largeBlob == LargeBlobSupport.Required && !largeBlobSupported)
        {
            return null;
        }

        string[] transports = [.. created.Transports.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var response = new AuthenticatorAttestationResponse(request.ClientDataJson.ToArray(), attestation, transports);
        return new PublicKeyCredential(attestation.CredentialId.ToArray(), response)
        {
            Attachment = created.Attachment,
            CredentialProperties = credProps ? new CredentialPropertiesOutput { ResidentKey = created.ClientSideDiscoverable } : null,
            Prf = request.Prf is { } prf ? new PrfOutputs { Enabled = created.PrfEnabled, Results = PrfOutputs.Check(prf.Salts, created.PrfResults) } : null,
            LargeBlob = largeBlob is null ? null : new LargeBlobOutputs.Registration(largeBlobSupported),
        };
    }

    /// <summary>WebAuthn §5.1.4.1 constructAssertionAlg: the credential that an
    /// authenticator's assertion describes. Null when the assertion names no
    /// credential, names one outside a non-empty allow list, or holds
    /// authenticator data shorter than its 37 fixed bytes.</summary>
    /// <param name="request">The request the authenticator received.</param>
    /// <param name="asserted">The authenticator's result.</param>
    /// <param name="largeBlob">The page's processed <c>largeBlob</c> operation, or
    /// null. The request holds it only for a host that stores large blobs.</param>
    public static PublicKeyCredential? FromAssertion(WebAuthnGetAssertionRequest request, WebAuthnGetAssertionResult.Asserted asserted,
        WebAuthnLargeBlobOperation? largeBlob)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(asserted);
        var allowCredentials = request.AllowCredentials;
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
        var response = new AuthenticatorAssertionResponse(request.ClientDataJson.ToArray(), asserted.AuthenticatorData.ToArray(), asserted.Signature.ToArray(), userHandle);
        return new PublicKeyCredential(id.ToArray(), response)
        {
            Attachment = asserted.Attachment,
            CredentialProperties = null,
            Prf = request.Prf is { } prf ? new PrfOutputs { Enabled = null, Results = PrfOutputs.Check(prf.SaltsFor(id.Span), asserted.PrfResults) } : null,
            LargeBlob = LargeBlobOutputs.FromAssertion(largeBlob, request.LargeBlob is not null, asserted),
        };
    }
}

/// <summary>WebAuthn §10.1.3 <c>CredentialPropertiesOutput</c>.</summary>
public sealed record CredentialPropertiesOutput
{
    /// <summary>The <c>rk</c> member: whether the credential is client-side
    /// discoverable. Null leaves the member out, which means unknown.</summary>
    public required bool? ResidentKey { get; init; }
}

/// <summary>WebAuthn §10.1.5 <c>AuthenticationExtensionsLargeBlobOutputs</c>,
/// which holds one member for each kind of request.</summary>
public abstract record LargeBlobOutputs
{
    private LargeBlobOutputs()
    {
    }

    /// <summary>A registration's output: the <c>supported</c> member.</summary>
    public sealed record Registration(bool Supported) : LargeBlobOutputs;

    /// <summary>A read's output: the <c>blob</c> member, left out when null.</summary>
    public sealed record Read(ReadOnlyMemory<byte>? Blob) : LargeBlobOutputs;

    /// <summary>A write's output: the <c>written</c> member.</summary>
    public sealed record Write(bool Written) : LargeBlobOutputs;

    // §10.1.5 authentication steps 3 and 4. A host that does not store large
    // blobs got no operation, so it read nothing and wrote nothing.
    internal static LargeBlobOutputs? FromAssertion(WebAuthnLargeBlobOperation? operation, bool hostOperated, WebAuthnGetAssertionResult.Asserted asserted) =>
        operation switch
        {
            WebAuthnLargeBlobOperation.Read => new Read(hostOperated && asserted.LargeBlob is { IsEmpty: false } blob ? blob.ToArray() : (ReadOnlyMemory<byte>?)null),
            WebAuthnLargeBlobOperation.Write => new Write(hostOperated && asserted.LargeBlobWritten),
            _ => null,
        };
}

/// <summary>WebAuthn §10.1.4 <c>AuthenticationExtensionsPRFOutputs</c>.</summary>
public sealed record PrfOutputs
{
    private const int OutputLength = 32;

    /// <summary>The <c>enabled</c> member, reported only for registration. Null leaves it out.</summary>
    public required bool? Enabled { get; init; }

    /// <summary>The <c>results</c> member. Null leaves it out.</summary>
    public required WebAuthnPrfValues? Results { get; init; }

    // Results count only for salts that were sent: 32-byte values, and a
    // second value only for a second salt. Other results are left out. An empty
    // second value counts as absent, because a null byte[] converts to empty,
    // non-null memory.
    internal static WebAuthnPrfValues? Check(WebAuthnPrfValues? salts, WebAuthnPrfValues? results)
    {
        if (salts is null || results is null || results.First.Length != OutputLength)
        {
            return null;
        }

        var second = results.Second is { IsEmpty: false } value ? value : (ReadOnlyMemory<byte>?)null;
        if (second is { } output && (salts.Second is null || output.Length != OutputLength))
        {
            return null;
        }

        return new WebAuthnPrfValues(results.First.ToArray())
        {
            Second = second is { } bytes ? bytes.ToArray() : (ReadOnlyMemory<byte>?)null,
        };
    }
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
/// <param name="canFetch">True when the window has an HTTP client, which the
/// related origins validation procedure (WebAuthn §5.11.1) needs.</param>
public sealed class CredentialsContainer(WebAuthnHost? host, bool canFetch)
{
    /// <summary>The authenticator and consent prompt the host offers, or null
    /// when no ceremony can reach an authenticator.</summary>
    public WebAuthnHost? Host { get; } = host;

    /// <summary>WebAuthn §5.11: true when the client supports related origin
    /// requests, which needs a host authenticator and an HTTP client.</summary>
    public bool RelatedOriginsSupported => Host is not null && canFetch;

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

    /// <summary>WebAuthn §5.1 <c>isConditionalMediationAvailable()</c>: true when
    /// the host offers conditional mediation.</summary>
    public bool ConditionalMediationAvailable => Host?.ConditionalMediation is not null;

    /// <summary>WebAuthn §5.1.6 <c>isUserVerifyingPlatformAuthenticatorAvailable()</c>:
    /// true when the host offers a user-verifying or passkey platform authenticator.</summary>
    public bool UserVerifyingPlatformAuthenticatorAvailable =>
        Host?.Capabilities.PlatformAuthenticator is PlatformAuthenticator.UserVerifying or PlatformAuthenticator.Passkey;

    /// <summary>WebAuthn §5.1.7 <c>getClientCapabilities()</c>: each §5.8.7
    /// ClientCapability value, then one <c>extension:</c> key for each extension
    /// the client processes, sorted in ascending lexicographical order. Starling
    /// supports related origins with a host and an HTTP client. conditionalCreate
    /// and conditionalGet follow the host's conditional mediation. The signal methods and extensions appear or report true only with
    /// a host, because only a host's authenticators act on them. With a host,
    /// Starling runs each extension's client steps, so their keys are true even
    /// when no authenticator stores large blobs.</summary>
    public IReadOnlyList<(string Name, bool Supported)> ClientCapabilities
    {
        get
        {
            var platform = Host?.Capabilities.PlatformAuthenticator ?? PlatformAuthenticator.Unavailable;
            var hybrid = Host?.Capabilities.HybridTransport ?? false;
            List<(string Name, bool Supported)> capabilities =
            [
                ("conditionalCreate", Host?.ConditionalCreation is not null),
                ("conditionalGet", ConditionalMediationAvailable),
                ("hybridTransport", hybrid),

                // A passkey platform authenticator is reachable locally or through hybrid transport.
                ("passkeyPlatformAuthenticator", platform == PlatformAuthenticator.Passkey || hybrid),
                ("relatedOrigins", RelatedOriginsSupported),
                ("signalAllAcceptedCredentials", Host is not null),
                ("signalCurrentUserDetails", Host is not null),
                ("signalUnknownCredential", Host is not null),
                ("userVerifyingPlatformAuthenticator", UserVerifyingPlatformAuthenticatorAvailable),
            ];
            if (Host is not null)
            {
                capabilities.Add(("extension:credProps", true));
                capabilities.Add(("extension:largeBlob", true));
                capabilities.Add(("extension:prf", true));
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
