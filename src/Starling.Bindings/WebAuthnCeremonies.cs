// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>Credential Management <c>CredentialMediationRequirement</c>.</summary>
internal enum CredentialMediation
{
    Unknown = 0,
    Silent,
    Optional,
    Conditional,
    Required,
}

/// <summary>WebAuthn §5.1.3 [[Create]] and §5.1.4.1 [[DiscoverFromExternalSource]]
/// up to the point where a ceremony waits for an authenticator, the inputs a
/// host authenticator receives, and the Web IDL conversion of their options.</summary>
internal static class WebAuthnCeremonies
{
    /// <summary>A converted <c>PublicKeyCredentialCreationOptions</c>. Buffer
    /// members hold copies of their bytes.</summary>
    internal sealed record CreationOptions
    {
        public required byte[] Challenge { get; init; }

        public required string RpName { get; init; }

        public string? RpId { get; init; }

        public required byte[] UserId { get; init; }

        public required string UserName { get; init; }

        public required string UserDisplayName { get; init; }

        /// <summary>Each <c>pubKeyCredParams</c> entry as (type, alg), in order.</summary>
        public required IReadOnlyList<(string Type, int Algorithm)> Parameters { get; init; }

        public required IReadOnlyList<WebAuthnCredentialDescriptor> ExcludeCredentials { get; init; }

        public required AuthenticatorAttachment? Attachment { get; init; }

        public required ResidentKeyRequirement ResidentKey { get; init; }

        public required UserVerificationRequirement UserVerification { get; init; }

        /// <summary>True for attestation conveyance <c>"none"</c>, which also
        /// applies to an absent or unknown <c>attestation</c> value.</summary>
        public required bool AnonymizeAttestation { get; init; }

        public required IReadOnlyList<string> AttestationFormats { get; init; }

        /// <summary>True when <c>extensions.credProps</c> requests the §10.1.3 extension.</summary>
        public required bool CredProps { get; init; }

        /// <summary>The processed <c>prf</c> input (§10.1.4), or null.</summary>
        public required WebAuthnPrfInput? Prf { get; init; }

        /// <summary>The processed <c>largeBlob</c> support (§10.1.5), or null.</summary>
        public required LargeBlobSupport? LargeBlob { get; init; }

        public required IReadOnlyList<PublicKeyCredentialHint> Hints { get; init; }

        /// <summary>The first client extension processing error, or null.</summary>
        public required ExtensionError? ExtensionError { get; init; }

        public uint? Timeout { get; init; }

        /// <summary>§5.1.3 step 10: the supported public-key algorithms, or ES256
        /// and RS256 when <c>pubKeyCredParams</c> is empty.</summary>
        public IReadOnlyList<int> Algorithms => Parameters.Count == 0
            ? [-7, -257]
            : [.. Parameters.Where(p => p.Type == CredentialsContainer.PublicKeyType).Select(p => p.Algorithm)];
    }

    /// <summary>The DOMException that a client extension processing algorithm
    /// returned (WebAuthn §9.4).</summary>
    internal sealed record ExtensionError(string Name, string Message);

    /// <summary>A converted <c>PublicKeyCredentialRequestOptions</c>. Buffer
    /// members hold copies of their bytes.</summary>
    internal sealed record RequestOptions
    {
        public required byte[] Challenge { get; init; }

        public string? RpId { get; init; }

        /// <summary>The <c>"public-key"</c> entries of <c>allowCredentials</c>,
        /// or empty for conditional mediation (§5.1.4.1 step 3).</summary>
        public required IReadOnlyList<WebAuthnCredentialDescriptor> AllowCredentials { get; init; }

        /// <summary>credentialIdFilter: for conditional mediation, the
        /// <c>"public-key"</c> entries of <c>allowCredentials</c>; else empty.</summary>
        public required IReadOnlyList<WebAuthnCredentialDescriptor> CredentialIdFilter { get; init; }

        public required UserVerificationRequirement UserVerification { get; init; }

        /// <summary>The processed <c>prf</c> input (§10.1.4), or null.</summary>
        public required WebAuthnPrfInput? Prf { get; init; }

        /// <summary>The processed <c>largeBlob</c> operation (§10.1.5), or null.</summary>
        public required WebAuthnLargeBlobOperation? LargeBlob { get; init; }

        public required IReadOnlyList<PublicKeyCredentialHint> Hints { get; init; }

        /// <summary>The first client extension processing error, or null.</summary>
        public required ExtensionError? ExtensionError { get; init; }

        public uint? Timeout { get; init; }
    }

    /// <summary>The result of the RP ID step of WebAuthn §5.1.3, §5.1.4.1 and §5.1.10.1.</summary>
    internal abstract record RpIdCheck
    {
        private RpIdCheck()
        {
        }

        /// <summary>The RP ID is the caller's effective domain or a registrable domain suffix of it.</summary>
        internal sealed record Valid(string RpId) : RpIdCheck;

        /// <summary>The RP ID is valid only if the related origins validation
        /// procedure (§5.11.1) returns true.</summary>
        internal sealed record Related(string RpIdRequested) : RpIdCheck;
    }

    /// <summary>WebAuthn §5.1.3 steps before the RP ID step. Returns the
    /// lifetime timer in milliseconds.</summary>
    internal static int CreateTimeout(JsRealm realm, CreationOptions options, CredentialMediation mediation, bool sameOriginWithAncestors)
    {
        if (!sameOriginWithAncestors)
        {
            if (mediation == CredentialMediation.Conditional)
            {
                throw DomExceptionBinding.Throw(realm, "NotAllowedError", "A cross-origin frame cannot create a credential with conditional mediation.");
            }

            if (!WindowBinding.HasTransientActivation(realm))
            {
                throw DomExceptionBinding.Throw(realm, "NotAllowedError", "A cross-origin frame needs transient activation to create a credential.");
            }

            WindowBinding.ConsumeActivation(realm);
        }

        var timeout = CredentialsContainer.CeremonyTimeoutMilliseconds(options.Timeout);
        if (options.UserId.Length is < 1 or > 64)
        {
            throw new JsThrow(realm.NewTypeError("The user.id member must hold 1 to 64 bytes."));
        }

        return timeout;
    }

    /// <summary>WebAuthn §5.1.3 steps after the RP ID step, up to step 21.
    /// <paramref name="conditionalSupported"/> is true when the host offers
    /// conditional creation, which then checks consent after these steps.</summary>
    internal static void CreateAfterRpId(JsRealm realm, CreationOptions options, CredentialMediation mediation, bool conditionalSupported, AbortSignalObject? signal)
    {
        if (options.Algorithms.Count == 0)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "No pubKeyCredParams entry has a supported credential type.");
        }

        ThrowIfAborted(signal);
        if (mediation == CredentialMediation.Conditional && !conditionalSupported)
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "No recent authentication allows conditional creation.");
        }
    }

    /// <summary>WebAuthn §5.1.3 steps 13 to 20 and 22: the consent prompt and
    /// the authenticatorMakeCredential inputs for a ceremony that passed
    /// <see cref="CreateAfterRpId"/>. <paramref name="topOrigin"/> is the serialized
    /// top-level origin when the caller is not same origin with its ancestors,
    /// else null. Only a host that <paramref name="storesLargeBlobs"/> receives
    /// the <c>largeBlob</c> input. <paramref name="conditional"/> is the host's
    /// conditional creation for a conditional request, else null.</summary>
    internal static (WebAuthnConsentRequest Consent, WebAuthnMakeCredentialRequest Request) Registration(JsRealm realm, CreationOptions options, string rpId,
        string? topOrigin, bool storesLargeBlobs, WebAuthnConditionalCreation? conditional)
    {
        var origin = WindowProxies.OriginOf(realm).Serialize();
        var clientData = WebAuthnClientData.Serialize("webauthn.create", options.Challenge, origin, topOrigin);
        var consent = new WebAuthnConsentRequest(WebAuthnCeremonyKind.Registration, origin, rpId) { TopOrigin = topOrigin };
        var request = new WebAuthnMakeCredentialRequest
        {
            ClientDataHash = SHA256.HashData(clientData),
            ClientDataJson = clientData,
            RpId = rpId,
            RpName = options.RpName,
            UserId = options.UserId,
            UserName = options.UserName,
            UserDisplayName = options.UserDisplayName,
            Algorithms = options.Algorithms,
            ExcludeCredentials = options.ExcludeCredentials,
            Attachment = options.Attachment,
            ResidentKey = options.ResidentKey,

            // §5.1.3: a conditional request sets requireUserVerification false
            // unless the host can collect it during the ceremony.
            UserVerification = conditional is { UserVerification: false } && options.UserVerification != UserVerificationRequirement.Required
                ? UserVerificationRequirement.Discouraged
                : options.UserVerification,
            AttestationFormats = options.AttestationFormats,
            RequireUserPresence = conditional is null,
            Prf = options.Prf,
            LargeBlob = storesLargeBlobs ? options.LargeBlob : null,
            Hints = options.Hints,
        };
        return (consent, request);
    }

    /// <summary>WebAuthn §5.1.4.1 steps 1 to 15 and §5.1.4.2: the consent prompt
    /// and the authenticatorGetAssertion inputs for a request that passed
    /// <see cref="CheckRpId"/>. <paramref name="topOrigin"/> is as for
    /// <see cref="Registration"/>.</summary>
    internal static (WebAuthnConsentRequest Consent, WebAuthnGetAssertionRequest Request) Authentication(JsRealm realm, RequestOptions options, string rpId,
        string? topOrigin, bool storesLargeBlobs)
    {
        var origin = WindowProxies.OriginOf(realm).Serialize();
        var clientData = WebAuthnClientData.Serialize("webauthn.get", options.Challenge, origin, topOrigin);
        var consent = new WebAuthnConsentRequest(WebAuthnCeremonyKind.Authentication, origin, rpId) { TopOrigin = topOrigin };
        var request = new WebAuthnGetAssertionRequest
        {
            ClientDataHash = SHA256.HashData(clientData),
            ClientDataJson = clientData,
            RpId = rpId,
            AllowCredentials = options.AllowCredentials,
            UserVerification = options.UserVerification,
            Prf = options.Prf,
            LargeBlob = storesLargeBlobs ? options.LargeBlob : null,
            Hints = options.Hints,
        };
        return (consent, request);
    }

    /// <summary>WebAuthn §5.1.4.1 steps 1 to 14. Returns the lifetime timer in
    /// milliseconds, null for an infinite one, and the effective RP ID.</summary>
    internal static int? DiscoverTimeout(RequestOptions options, bool conditional) =>
        // §5.1.4.1 step 3: a conditional request's lifetime timer is infinite.
        conditional ? null : CredentialsContainer.CeremonyTimeoutMilliseconds(options.Timeout);

    internal static void ThrowIfAborted(AbortSignalObject? signal)
    {
        if (signal is { Aborted: true })
        {
            throw new JsThrow(signal.Reason);
        }
    }

    /// <summary>WebAuthn §5.1.10.1 Asynchronous RP ID validation algorithm up to
    /// the related origins step: throws SecurityError when the effective domain
    /// is not valid, or when <paramref name="rpId"/> is neither it nor a
    /// registrable domain suffix of it and <paramref name="relatedOrigins"/> is
    /// false. The binding turns the exception into a rejected promise.</summary>
    internal static RpIdCheck CheckSignalRpId(JsRealm realm, string rpId, bool relatedOrigins)
    {
        if (RelyingPartyIds.EffectiveDomain(WindowProxies.OriginOf(realm)) is not { } effectiveDomain)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The origin's effective domain is not a valid domain.");
        }

        return Suffix(realm, rpId, effectiveDomain, relatedOrigins);
    }

    /// <summary>The RP ID step of §5.1.3 and §5.1.4.1. An absent RP ID is the
    /// effective domain. Another RP ID needs the related origins validation
    /// procedure when <paramref name="relatedOrigins"/> is true, and throws
    /// SecurityError otherwise.</summary>
    internal static RpIdCheck CheckRpId(JsRealm realm, string? rpId, bool relatedOrigins)
    {
        var origin = WindowProxies.OriginOf(realm);
        if (origin.IsOpaque)
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "An opaque origin cannot use Web Authentication.");
        }

        if (RelyingPartyIds.EffectiveDomain(origin) is not { } effectiveDomain)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The origin's effective domain is not a valid domain.");
        }

        return rpId is null ? new RpIdCheck.Valid(effectiveDomain) : Suffix(realm, rpId, effectiveDomain, relatedOrigins);
    }

    private static RpIdCheck Suffix(JsRealm realm, string rpId, string effectiveDomain, bool relatedOrigins)
    {
        if (RelyingPartyIds.IsRegistrableDomainSuffixOfOrEqualTo(rpId, effectiveDomain))
        {
            return new RpIdCheck.Valid(rpId);
        }

        return relatedOrigins
            ? new RpIdCheck.Related(rpId)
            : throw DomExceptionBinding.Throw(realm, "SecurityError", $"'{rpId}' is not a valid RP ID for this origin.");
    }

    /// <summary>Web IDL conversion of <c>PublicKeyCredentialCreationOptions</c>,
    /// members in lexicographic order.</summary>
    internal static CreationOptions ToCreationOptions(JsRealm realm, JsValue value)
    {
        const string TypeName = "PublicKeyCredentialCreationOptions";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        var attestation = OptionalString(realm, source, "attestation");
        var formats = OptionalStrings(realm, source, "attestationFormats");
        var selection = AuthenticatorSelection(realm, IdlMarshal.DictionaryMember(realm, source, "authenticatorSelection"));
        var challenge = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "challenge"));
        var exclude = Descriptors(realm, IdlMarshal.DictionaryMember(realm, source, "excludeCredentials"));
        var extensions = Extensions(realm, IdlMarshal.DictionaryMember(realm, source, "extensions"));
        var hints = ToHints(OptionalStrings(realm, source, "hints"));
        var parameters = IdlMarshal.ToSequence(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "pubKeyCredParams"), item =>
        {
            const string ParametersType = "PublicKeyCredentialParameters";
            var entry = IdlMarshal.ToDictionary(realm, item, ParametersType);
            var algorithm = AbstractOperations.ToInt32(realm, IdlMarshal.RequiredMember(realm, entry, ParametersType, "alg"));
            return (IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, entry, ParametersType, "type")), algorithm);
        });

        const string RpType = "PublicKeyCredentialRpEntity";
        var rp = IdlMarshal.ToDictionary(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "rp"), RpType);
        var rpName = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, rp, RpType, "name"));
        var rpId = OptionalString(realm, rp, "id");
        var timeout = OptionalUnsignedLong(realm, source, "timeout");

        // The inherited name member converts before the user entity's own members.
        const string UserType = "PublicKeyCredentialUserEntity";
        var user = IdlMarshal.ToDictionary(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "user"), UserType);
        var userName = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, user, UserType, "name"));
        var displayName = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, user, UserType, "displayName"));
        var userId = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, user, UserType, "id"));

        // §5.4.7: an absent or unknown attestation value behaves as "none".
        var anonymize = attestation is not ("indirect" or "direct" or "enterprise");

        // Buffers are copied after every member converted, so script that runs
        // during conversion can still change their bytes. Extensions run in
        // the lexicographic order of their identifiers.
        var (largeBlob, largeBlobError) = RegistrationLargeBlob(extensions.LargeBlob);
        var (prf, prfError) = RegistrationPrf(extensions.Prf);
        return new CreationOptions
        {
            Challenge = challenge.ReadBytes.ToArray(),
            RpName = rpName,
            RpId = rpId,
            UserId = userId.ReadBytes.ToArray(),
            UserName = userName,
            UserDisplayName = displayName,
            Parameters = parameters,
            ExcludeCredentials = [.. exclude.Select(d => new WebAuthnCredentialDescriptor(d.Id.ReadBytes.ToArray(), d.Transports))],
            Attachment = selection.Attachment,
            ResidentKey = selection.ResidentKey,
            UserVerification = selection.UserVerification,
            AnonymizeAttestation = anonymize,
            AttestationFormats = anonymize ? ["none"] : formats ?? [],
            CredProps = extensions.CredProps,
            Prf = prf,
            LargeBlob = largeBlob,
            Hints = hints,
            ExtensionError = largeBlobError ?? prfError,
            Timeout = timeout,
        };
    }

    /// <summary>Web IDL conversion of <c>PublicKeyCredentialRequestOptions</c>.
    /// <paramref name="conditional"/> moves <c>allowCredentials</c> to the
    /// credential ID filter before extensions run (§5.1.4.1 step 3).</summary>
    internal static RequestOptions ToRequestOptions(JsRealm realm, JsValue value, bool conditional)
    {
        const string TypeName = "PublicKeyCredentialRequestOptions";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        var allow = Descriptors(realm, IdlMarshal.DictionaryMember(realm, source, "allowCredentials"));
        var challenge = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "challenge"));
        var extensions = Extensions(realm, IdlMarshal.DictionaryMember(realm, source, "extensions"));
        var hints = ToHints(OptionalStrings(realm, source, "hints"));
        var rpId = OptionalString(realm, source, "rpId");
        var timeout = OptionalUnsignedLong(realm, source, "timeout");
        var userVerification = ToUserVerification(OptionalString(realm, source, "userVerification"));
        List<WebAuthnCredentialDescriptor> descriptors = [.. allow.Select(d => new WebAuthnCredentialDescriptor(d.Id.ReadBytes.ToArray(), d.Transports))];
        var allowCredentials = conditional ? [] : descriptors;
        var (largeBlob, largeBlobError) = AuthenticationLargeBlob(extensions.LargeBlob, allowCredentials);
        var (prf, prfError) = AuthenticationPrf(extensions.Prf, allowCredentials);
        return new RequestOptions
        {
            Challenge = challenge.ReadBytes.ToArray(),
            RpId = rpId,
            AllowCredentials = allowCredentials,
            CredentialIdFilter = conditional ? descriptors : [],
            UserVerification = userVerification,
            Prf = prf,
            LargeBlob = largeBlob,
            Hints = hints,
            ExtensionError = largeBlobError ?? prfError,
            Timeout = timeout,
        };
    }

    private static string? OptionalString(JsRealm realm, JsObject? dictionary, string member) =>
        IdlMarshal.DictionaryMember(realm, dictionary, member) is { IsUndefined: false } value ? IdlMarshal.ToDomString(realm, value) : null;

    private static List<string>? OptionalStrings(JsRealm realm, JsObject? dictionary, string member)
    {
        var value = IdlMarshal.DictionaryMember(realm, dictionary, member);
        return value.IsUndefined ? null : IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToDomString(realm, item));
    }

    // §5.8.8: known hints in decreasing preference. Unknown values (§2.1.1) and
    // later appearances of a hint are ignored.
    private static List<PublicKeyCredentialHint> ToHints(List<string>? values)
    {
        List<PublicKeyCredentialHint> hints = [];
        foreach (var value in values ?? [])
        {
            var hint = value switch
            {
                "security-key" => PublicKeyCredentialHint.SecurityKey,
                "client-device" => PublicKeyCredentialHint.ClientDevice,
                "hybrid" => PublicKeyCredentialHint.Hybrid,
                _ => PublicKeyCredentialHint.Unknown,
            };
            if (hint != PublicKeyCredentialHint.Unknown && !hints.Contains(hint))
            {
                hints.Add(hint);
            }
        }

        return hints;
    }

    /// <summary>Throws the first client extension processing error. The
    /// extensions steps of WebAuthn §5.1.3 and §5.1.4.1 continue past errors
    /// only for authenticator extensions. largeBlob and prf are client extensions (§10.1),
    /// whose errors end the ceremony. Starling raises them before the
    /// authenticator runs, because the inputs alone decide them.</summary>
    internal static void ThrowIfExtensionError(JsRealm realm, ExtensionError? error)
    {
        if (error is not null)
        {
            throw DomExceptionBinding.Throw(realm, error.Name, error.Message);
        }
    }

    private static uint? OptionalUnsignedLong(JsRealm realm, JsObject? dictionary, string member) =>
        IdlMarshal.DictionaryMember(realm, dictionary, member) is { IsUndefined: false } value ? AbstractOperations.ToUint32(realm, value) : null;

    private sealed record Selection(AuthenticatorAttachment? Attachment, ResidentKeyRequirement ResidentKey, UserVerificationRequirement UserVerification);

    // WebAuthn §5.4.4 AuthenticatorSelectionCriteria. Unknown enumeration
    // values count as absent members.
    private static Selection AuthenticatorSelection(JsRealm realm, JsValue value)
    {
        var source = value.IsUndefined ? null : IdlMarshal.ToDictionary(realm, value, "AuthenticatorSelectionCriteria");
        AuthenticatorAttachment? attachment = OptionalString(realm, source, "authenticatorAttachment") switch
        {
            "platform" => AuthenticatorAttachment.Platform,
            "cross-platform" => AuthenticatorAttachment.CrossPlatform,
            _ => null,
        };
        var requireResidentKey = IdlMarshal.DictionaryMember(realm, source, "requireResidentKey") is { IsUndefined: false } require
            && JsValue.ToBoolean(require);
        var residentKey = OptionalString(realm, source, "residentKey") switch
        {
            "discouraged" => ResidentKeyRequirement.Discouraged,
            "preferred" => ResidentKeyRequirement.Preferred,
            "required" => ResidentKeyRequirement.Required,
            _ => requireResidentKey ? ResidentKeyRequirement.Required : ResidentKeyRequirement.Discouraged,
        };
        var userVerification = ToUserVerification(OptionalString(realm, source, "userVerification"));
        return new Selection(attachment, residentKey, userVerification);
    }

    private static UserVerificationRequirement ToUserVerification(string? value) => value switch
    {
        "discouraged" => UserVerificationRequirement.Discouraged,
        "required" => UserVerificationRequirement.Required,
        _ => UserVerificationRequirement.Preferred,
    };

    private sealed record Descriptor(IdlMarshal.BufferSlice Id, IReadOnlyList<string> Transports);

    // sequence<PublicKeyCredentialDescriptor>. Entries of an unknown type are
    // dropped, as authenticators ignore them.
    private static List<Descriptor> Descriptors(JsRealm realm, JsValue value)
    {
        const string TypeName = "PublicKeyCredentialDescriptor";
        if (value.IsUndefined)
        {
            return [];
        }

        var entries = IdlMarshal.ToSequence(realm, value, item =>
        {
            var source = IdlMarshal.ToDictionary(realm, item, TypeName);
            var id = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "id"));
            var transports = OptionalStrings(realm, source, "transports") ?? [];
            var type = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "type"));
            return (id, transports, type);
        });
        return [.. entries.Where(e => e.type == CredentialsContainer.PublicKeyType).Select(e => new Descriptor(e.id, e.transports))];
    }

    private sealed record ExtensionInputs(bool CredProps, PrfInputs? Prf, LargeBlobInputs? LargeBlob);

    // The largeBlob input as converted. Null members are absent.
    private sealed record LargeBlobInputs(bool? Read, string? Support, IdlMarshal.BufferSlice? Write);

    private static ExtensionError NotSupported(string message) => new("NotSupportedError", message);

    // §10.1.5 client extension processing (registration).
    private static (LargeBlobSupport? Support, ExtensionError? Error) RegistrationLargeBlob(LargeBlobInputs? largeBlob)
    {
        if (largeBlob is null)
        {
            return (null, null);
        }

        if (largeBlob.Read is not null || largeBlob.Write is not null)
        {
            return (null, NotSupported("largeBlob read and write apply only to get()."));
        }

        return (largeBlob.Support == "required" ? LargeBlobSupport.Required : LargeBlobSupport.Preferred, null);
    }

    // §10.1.5 client extension processing (authentication). A read of false
    // and no write request nothing, so there is no output.
    private static (WebAuthnLargeBlobOperation? Operation, ExtensionError? Error) AuthenticationLargeBlob(LargeBlobInputs? largeBlob,
        List<WebAuthnCredentialDescriptor> allowCredentials)
    {
        if (largeBlob is null)
        {
            return (null, null);
        }

        if (largeBlob.Support is not null)
        {
            return (null, NotSupported("largeBlob support applies only to create()."));
        }

        if (largeBlob.Read is not null && largeBlob.Write is not null)
        {
            return (null, NotSupported("largeBlob cannot read and write in one request."));
        }

        if (largeBlob.Read == true)
        {
            return (new WebAuthnLargeBlobOperation.Read(), null);
        }

        if (largeBlob.Write is not { } write)
        {
            return (null, null);
        }

        return allowCredentials.Count == 1
            ? (new WebAuthnLargeBlobOperation.Write(write.ReadBytes.ToArray()), null)
            : (null, NotSupported("A largeBlob write needs exactly one allowCredentials entry."));
    }

    private sealed record PrfPair(IdlMarshal.BufferSlice First, IdlMarshal.BufferSlice? Second);

    // The prf input as converted. Buffers are read only after every member converted.
    private sealed record PrfInputs(PrfPair? Eval, IReadOnlyList<(string Key, PrfPair Values)>? ByCredential);

    // §10.1.4 client extension processing (registration).
    private static (WebAuthnPrfInput? Input, ExtensionError? Error) RegistrationPrf(PrfInputs? prf)
    {
        if (prf is null)
        {
            return (null, null);
        }

        if (prf.ByCredential is not null)
        {
            return (null, NotSupported("prf evalByCredential applies only to get()."));
        }

        return (new WebAuthnPrfInput { Salts = prf.Eval is { } eval ? Salts(eval) : null, SaltsByCredential = [] }, null);
    }

    // §10.1.4 client extension processing (authentication) steps 1 and 2.
    private static (WebAuthnPrfInput? Input, ExtensionError? Error) AuthenticationPrf(PrfInputs? prf, List<WebAuthnCredentialDescriptor> allowCredentials)
    {
        if (prf is null)
        {
            return (null, null);
        }

        var entries = prf.ByCredential ?? [];
        if (entries.Count > 0 && allowCredentials.Count == 0)
        {
            return (null, NotSupported("prf evalByCredential needs a non-empty allowCredentials."));
        }

        List<WebAuthnPrfCredentialSalts> byCredential = [];
        foreach (var (key, values) in entries)
        {
            if (key.Length == 0 || WebAuthnBindings.DecodeBase64Url(key) is not { } id
                || !allowCredentials.Any(c => c.CredentialId.Span.SequenceEqual(id)))
            {
                return (null, new ExtensionError("SyntaxError", "A prf evalByCredential key is not the base64url ID of an allowCredentials entry."));
            }

            byCredential.Add(new WebAuthnPrfCredentialSalts(id, Salts(values)));
        }

        return (new WebAuthnPrfInput { Salts = prf.Eval is { } eval ? Salts(eval) : null, SaltsByCredential = byCredential }, null);
    }

    private static WebAuthnPrfValues Salts(PrfPair pair) =>
        new(Salt(pair.First.ReadBytes)) { Second = pair.Second is { } second ? Salt(second.ReadBytes) : (ReadOnlyMemory<byte>?)null };

    // §10.1.4: SHA-256(UTF8Encode("WebAuthn PRF") || 0x00 || input).
    private static byte[] Salt(ReadOnlySpan<byte> input)
    {
        byte[] data = [.. "WebAuthn PRF"u8, 0, .. input];
        return SHA256.HashData(data);
    }

    // AuthenticationExtensionsClientInputs, with the members the WebAuthn IDL
    // defines. Ceremonies process credProps, largeBlob and prf.
    private static ExtensionInputs Extensions(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return new ExtensionInputs(CredProps: false, Prf: null, LargeBlob: null);
        }

        var source = IdlMarshal.ToDictionary(realm, value, "AuthenticationExtensionsClientInputs");
        OptionalString(realm, source, "appid");
        OptionalString(realm, source, "appidExclude");
        var credProps = IdlMarshal.DictionaryMember(realm, source, "credProps") is { IsUndefined: false } requested && JsValue.ToBoolean(requested);
        LargeBlobInputs? largeBlobInputs = null;
        if (IdlMarshal.DictionaryMember(realm, source, "largeBlob") is { IsUndefined: false } largeBlob)
        {
            var blob = IdlMarshal.ToDictionary(realm, largeBlob, "AuthenticationExtensionsLargeBlobInputs");
            var read = IdlMarshal.DictionaryMember(realm, blob, "read") is { IsUndefined: false } readValue ? JsValue.ToBoolean(readValue) : (bool?)null;
            var support = OptionalString(realm, blob, "support");
            var write = IdlMarshal.DictionaryMember(realm, blob, "write") is { IsUndefined: false } writeValue
                ? IdlMarshal.ToBufferSource(realm, writeValue)
                : (IdlMarshal.BufferSlice?)null;
            largeBlobInputs = new LargeBlobInputs(read, support, write);
        }

        PrfInputs? prfInputs = null;
        if (IdlMarshal.DictionaryMember(realm, source, "prf") is { IsUndefined: false } prf)
        {
            var inputs = IdlMarshal.ToDictionary(realm, prf, "AuthenticationExtensionsPRFInputs");
            var eval = IdlMarshal.DictionaryMember(realm, inputs, "eval") is { IsUndefined: false } evalValue ? PrfValues(realm, evalValue) : null;
            var byCredential = IdlMarshal.DictionaryMember(realm, inputs, "evalByCredential") is { IsUndefined: false } recordValue
                ? PrfRecord(realm, recordValue)
                : null;
            prfInputs = new PrfInputs(eval, byCredential);
        }

        OptionalString(realm, source, "remoteClientDataJSON");
        return new ExtensionInputs(credProps, prfInputs, largeBlobInputs);
    }

    // Web IDL §3.2.23 record<DOMString, AuthenticationExtensionsPRFValues>.
    private static List<(string Key, PrfPair Values)> PrfRecord(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The evalByCredential member is not an object."));
        }

        var source = value.AsObject;
        List<(string Key, PrfPair Values)> entries = [];
        foreach (var key in source.OwnPropertyKeys.ToList())
        {
            if (!key.IsSymbol && source.GetOwnPropertyDescriptor(key) is { Enumerable: true })
            {
                entries.Add((key.AsString, PrfValues(realm, source.Get(key))));
            }
        }

        return entries;
    }

    private static PrfPair PrfValues(JsRealm realm, JsValue value)
    {
        const string TypeName = "AuthenticationExtensionsPRFValues";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        var first = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "first"));
        var second = IdlMarshal.DictionaryMember(realm, source, "second") is { IsUndefined: false } secondValue
            ? IdlMarshal.ToBufferSource(realm, secondValue)
            : (IdlMarshal.BufferSlice?)null;
        return new PrfPair(first, second);
    }
}
