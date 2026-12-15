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

        public uint? Timeout { get; init; }

        /// <summary>§5.1.3 step 10: the supported public-key algorithms, or ES256
        /// and RS256 when <c>pubKeyCredParams</c> is empty.</summary>
        public IReadOnlyList<int> Algorithms => Parameters.Count == 0
            ? [-7, -257]
            : [.. Parameters.Where(p => p.Type == CredentialsContainer.PublicKeyType).Select(p => p.Algorithm)];
    }

    /// <summary>A converted <c>PublicKeyCredentialRequestOptions</c>. Buffer
    /// members hold copies of their bytes.</summary>
    internal sealed record RequestOptions
    {
        public required byte[] Challenge { get; init; }

        public string? RpId { get; init; }

        /// <summary>The <c>"public-key"</c> entries of <c>allowCredentials</c>.</summary>
        public required IReadOnlyList<WebAuthnCredentialDescriptor> AllowCredentials { get; init; }

        public required UserVerificationRequirement UserVerification { get; init; }

        public uint? Timeout { get; init; }
    }

    /// <summary>WebAuthn §5.1.3 steps 1 to 21. Returns the lifetime timer in
    /// milliseconds and the effective RP ID.</summary>
    internal static (int Timeout, string RpId) Create(JsRealm realm, CreationOptions options, CredentialMediation mediation, bool sameOriginWithAncestors, AbortSignalObject? signal)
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

        var rpId = ValidateRpId(realm, options.RpId);
        if (options.Algorithms.Count == 0)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "No pubKeyCredParams entry has a supported credential type.");
        }

        ThrowIfAborted(signal);
        if (mediation == CredentialMediation.Conditional)
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "No recent authentication allows conditional creation.");
        }

        return (timeout, rpId);
    }

    /// <summary>WebAuthn §5.1.3 steps 13 to 20 and 22: the consent prompt and
    /// the authenticatorMakeCredential inputs for a ceremony that passed
    /// <see cref="Create"/>. <paramref name="topOrigin"/> is the serialized
    /// top-level origin when the caller is not same origin with its ancestors,
    /// else null.</summary>
    internal static (WebAuthnConsentRequest Consent, WebAuthnMakeCredentialRequest Request) Registration(JsRealm realm, CreationOptions options, string rpId, string? topOrigin)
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
            UserVerification = options.UserVerification,
            AttestationFormats = options.AttestationFormats,
        };
        return (consent, request);
    }

    /// <summary>WebAuthn §5.1.4.1 steps 1 to 15 and §5.1.4.2: the consent prompt
    /// and the authenticatorGetAssertion inputs for a request that passed
    /// <see cref="Discover"/>. <paramref name="topOrigin"/> is as for
    /// <see cref="Registration"/>.</summary>
    internal static (WebAuthnConsentRequest Consent, WebAuthnGetAssertionRequest Request) Authentication(JsRealm realm, RequestOptions options, string rpId, string? topOrigin)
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
        };
        return (consent, request);
    }

    /// <summary>WebAuthn §5.1.4.1 steps 1 to 14 for a request without conditional
    /// mediation. Returns the lifetime timer in milliseconds and the effective RP ID.</summary>
    internal static (int Timeout, string RpId) Discover(JsRealm realm, RequestOptions options, AbortSignalObject? signal)
    {
        var timeout = CredentialsContainer.CeremonyTimeoutMilliseconds(options.Timeout);
        var rpId = ValidateRpId(realm, options.RpId);
        ThrowIfAborted(signal);
        return (timeout, rpId);
    }

    internal static void ThrowIfAborted(AbortSignalObject? signal)
    {
        if (signal is { Aborted: true })
        {
            throw new JsThrow(signal.Reason);
        }
    }

    /// <summary>WebAuthn §5.1.10.1 Asynchronous RP ID validation algorithm for a
    /// client without related origin requests: throws SecurityError unless
    /// <paramref name="rpId"/> is the caller's effective domain or a registrable
    /// domain suffix of it. The binding turns the exception into a rejected promise.</summary>
    internal static void ValidateSignalRpId(JsRealm realm, string rpId)
    {
        if (RelyingPartyIds.EffectiveDomain(WindowProxies.OriginOf(realm)) is not { } effectiveDomain)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The origin's effective domain is not a valid domain.");
        }

        if (!RelyingPartyIds.IsRegistrableDomainSuffixOfOrEqualTo(rpId, effectiveDomain))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", $"'{rpId}' is not a valid RP ID for this origin.");
        }
    }

    // The caller's RP ID must be its effective domain or a registrable domain
    // suffix of it. Starling does not support related origin requests. An
    // absent RP ID is the effective domain.
    private static string ValidateRpId(JsRealm realm, string? rpId)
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

        if (rpId is not null && !RelyingPartyIds.IsRegistrableDomainSuffixOfOrEqualTo(rpId, effectiveDomain))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", $"'{rpId}' is not a valid RP ID for this origin.");
        }

        return rpId ?? effectiveDomain;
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
        OptionalStrings(realm, source, "hints");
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
        // during conversion can still change their bytes.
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
            Timeout = timeout,
        };
    }

    /// <summary>Web IDL conversion of <c>PublicKeyCredentialRequestOptions</c>.</summary>
    internal static RequestOptions ToRequestOptions(JsRealm realm, JsValue value)
    {
        const string TypeName = "PublicKeyCredentialRequestOptions";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        var allow = Descriptors(realm, IdlMarshal.DictionaryMember(realm, source, "allowCredentials"));
        var challenge = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "challenge"));
        Extensions(realm, IdlMarshal.DictionaryMember(realm, source, "extensions"));
        OptionalStrings(realm, source, "hints");
        var rpId = OptionalString(realm, source, "rpId");
        var timeout = OptionalUnsignedLong(realm, source, "timeout");
        var userVerification = ToUserVerification(OptionalString(realm, source, "userVerification"));
        return new RequestOptions
        {
            Challenge = challenge.ReadBytes.ToArray(),
            RpId = rpId,
            AllowCredentials = [.. allow.Select(d => new WebAuthnCredentialDescriptor(d.Id.ReadBytes.ToArray(), d.Transports))],
            UserVerification = userVerification,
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

    private static uint? OptionalUnsignedLong(JsRealm realm, JsObject? dictionary, string member) =>
        IdlMarshal.DictionaryMember(realm, dictionary, member) is { IsUndefined: false } value ? AbstractOperations.ToUint32(realm, value) : null;

    private static void OptionalBufferSource(JsRealm realm, JsObject? dictionary, string member)
    {
        var value = IdlMarshal.DictionaryMember(realm, dictionary, member);
        if (!value.IsUndefined)
        {
            IdlMarshal.ToBufferSource(realm, value);
        }
    }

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

    private sealed record ExtensionInputs(bool CredProps);

    // AuthenticationExtensionsClientInputs, with the members the WebAuthn IDL
    // defines. Only credProps is processed.
    private static ExtensionInputs Extensions(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return new ExtensionInputs(CredProps: false);
        }

        var source = IdlMarshal.ToDictionary(realm, value, "AuthenticationExtensionsClientInputs");
        OptionalString(realm, source, "appid");
        OptionalString(realm, source, "appidExclude");
        var credProps = IdlMarshal.DictionaryMember(realm, source, "credProps") is { IsUndefined: false } requested && JsValue.ToBoolean(requested);
        if (IdlMarshal.DictionaryMember(realm, source, "largeBlob") is { IsUndefined: false } largeBlob)
        {
            var blob = IdlMarshal.ToDictionary(realm, largeBlob, "AuthenticationExtensionsLargeBlobInputs");
            IdlMarshal.DictionaryMember(realm, blob, "read");
            OptionalString(realm, blob, "support");
            OptionalBufferSource(realm, blob, "write");
        }

        if (IdlMarshal.DictionaryMember(realm, source, "prf") is { IsUndefined: false } prf)
        {
            var inputs = IdlMarshal.ToDictionary(realm, prf, "AuthenticationExtensionsPRFInputs");
            if (IdlMarshal.DictionaryMember(realm, inputs, "eval") is { IsUndefined: false } eval)
            {
                PrfValues(realm, eval);
            }

            if (IdlMarshal.DictionaryMember(realm, inputs, "evalByCredential") is { IsUndefined: false } byCredential)
            {
                PrfRecord(realm, byCredential);
            }
        }

        OptionalString(realm, source, "remoteClientDataJSON");
        return new ExtensionInputs(credProps);
    }

    // Web IDL §3.2.23 record<DOMString, AuthenticationExtensionsPRFValues>.
    private static void PrfRecord(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The evalByCredential member is not an object."));
        }

        var source = value.AsObject;
        foreach (var key in source.OwnPropertyKeys.ToList())
        {
            if (!key.IsSymbol && source.GetOwnPropertyDescriptor(key) is { Enumerable: true })
            {
                PrfValues(realm, source.Get(key));
            }
        }
    }

    private static void PrfValues(JsRealm realm, JsValue value)
    {
        const string TypeName = "AuthenticationExtensionsPRFValues";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "first"));
        OptionalBufferSource(realm, source, "second");
    }
}
