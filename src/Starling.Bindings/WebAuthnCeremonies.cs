// SPDX-License-Identifier: Apache-2.0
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
/// up to the point where a ceremony waits for an authenticator, and the Web IDL
/// conversion of their options. Starling has no authenticator, so a ceremony
/// that passes these steps ends only when its lifetime timer expires or its
/// signal aborts.</summary>
internal static class WebAuthnCeremonies
{
    /// <summary>The parts of <c>PublicKeyCredentialCreationOptions</c> that the
    /// steps before the authenticator read.</summary>
    internal sealed record CreationOptions(int UserIdLength, IReadOnlyList<string> CredentialTypes)
    {
        public string? RpId { get; init; }

        public uint? Timeout { get; init; }
    }

    /// <summary>The parts of <c>PublicKeyCredentialRequestOptions</c> that the
    /// steps before the authenticator read.</summary>
    internal sealed record RequestOptions
    {
        public string? RpId { get; init; }

        public uint? Timeout { get; init; }
    }

    /// <summary>WebAuthn §5.1.3 steps 1 to 21. Returns the lifetime timer in milliseconds.</summary>
    internal static int Create(JsRealm realm, CreationOptions options, CredentialMediation mediation, bool sameOriginWithAncestors, AbortSignalObject? signal)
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
        if (options.UserIdLength is < 1 or > 64)
        {
            throw new JsThrow(realm.NewTypeError("The user.id member must hold 1 to 64 bytes."));
        }

        ValidateRpId(realm, options.RpId);

        // An empty pubKeyCredParams selects ES256 and RS256 of type "public-key".
        if (options.CredentialTypes.Count > 0 && !options.CredentialTypes.Contains(CredentialsContainer.PublicKeyType, StringComparer.Ordinal))
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "No pubKeyCredParams entry has a supported credential type.");
        }

        ThrowIfAborted(signal);
        if (mediation == CredentialMediation.Conditional)
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "No recent authentication allows conditional creation.");
        }

        return timeout;
    }

    /// <summary>WebAuthn §5.1.4.1 steps 1 to 14 for a request without conditional
    /// mediation. Returns the lifetime timer in milliseconds.</summary>
    internal static int Discover(JsRealm realm, RequestOptions options, AbortSignalObject? signal)
    {
        var timeout = CredentialsContainer.CeremonyTimeoutMilliseconds(options.Timeout);
        ValidateRpId(realm, options.RpId);
        ThrowIfAborted(signal);
        return timeout;
    }

    internal static void ThrowIfAborted(AbortSignalObject? signal)
    {
        if (signal is { Aborted: true })
        {
            throw new JsThrow(signal.Reason);
        }
    }

    // The caller's RP ID must be its effective domain or a registrable domain
    // suffix of it. Starling does not support related origin requests.
    private static void ValidateRpId(JsRealm realm, string? rpId)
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
    }

    /// <summary>Web IDL conversion of <c>PublicKeyCredentialCreationOptions</c>,
    /// members in lexicographic order.</summary>
    internal static CreationOptions ToCreationOptions(JsRealm realm, JsValue value)
    {
        const string TypeName = "PublicKeyCredentialCreationOptions";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        OptionalString(realm, source, "attestation");
        OptionalStrings(realm, source, "attestationFormats");
        AuthenticatorSelection(realm, IdlMarshal.DictionaryMember(realm, source, "authenticatorSelection"));
        IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "challenge"));
        Descriptors(realm, IdlMarshal.DictionaryMember(realm, source, "excludeCredentials"));
        Extensions(realm, IdlMarshal.DictionaryMember(realm, source, "extensions"));
        OptionalStrings(realm, source, "hints");
        var types = IdlMarshal.ToSequence(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "pubKeyCredParams"), item =>
        {
            const string ParametersType = "PublicKeyCredentialParameters";
            var parameters = IdlMarshal.ToDictionary(realm, item, ParametersType);
            AbstractOperations.ToInt32(realm, IdlMarshal.RequiredMember(realm, parameters, ParametersType, "alg"));
            return IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, parameters, ParametersType, "type"));
        });

        const string RpType = "PublicKeyCredentialRpEntity";
        var rp = IdlMarshal.ToDictionary(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "rp"), RpType);
        IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, rp, RpType, "name"));
        var rpId = OptionalString(realm, rp, "id");
        var timeout = OptionalUnsignedLong(realm, source, "timeout");

        // The inherited name member converts before the user entity's own members.
        const string UserType = "PublicKeyCredentialUserEntity";
        var user = IdlMarshal.ToDictionary(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "user"), UserType);
        IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, user, UserType, "name"));
        IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, user, UserType, "displayName"));
        var userId = IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, user, UserType, "id"));

        // The length is read after every member converted, as the buffer snapshot is.
        return new CreationOptions(userId.ReadBytes.Length, types) { RpId = rpId, Timeout = timeout };
    }

    /// <summary>Web IDL conversion of <c>PublicKeyCredentialRequestOptions</c>.</summary>
    internal static RequestOptions ToRequestOptions(JsRealm realm, JsValue value)
    {
        const string TypeName = "PublicKeyCredentialRequestOptions";
        var source = IdlMarshal.ToDictionary(realm, value, TypeName);
        Descriptors(realm, IdlMarshal.DictionaryMember(realm, source, "allowCredentials"));
        IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "challenge"));
        Extensions(realm, IdlMarshal.DictionaryMember(realm, source, "extensions"));
        OptionalStrings(realm, source, "hints");
        var rpId = OptionalString(realm, source, "rpId");
        var timeout = OptionalUnsignedLong(realm, source, "timeout");
        OptionalString(realm, source, "userVerification");
        return new RequestOptions { RpId = rpId, Timeout = timeout };
    }

    private static string? OptionalString(JsRealm realm, JsObject? dictionary, string member) =>
        IdlMarshal.DictionaryMember(realm, dictionary, member) is { IsUndefined: false } value ? IdlMarshal.ToDomString(realm, value) : null;

    private static void OptionalStrings(JsRealm realm, JsObject? dictionary, string member)
    {
        var value = IdlMarshal.DictionaryMember(realm, dictionary, member);
        if (!value.IsUndefined)
        {
            IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToDomString(realm, item));
        }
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

    // AuthenticatorSelectionCriteria. The boolean member needs only its read.
    private static void AuthenticatorSelection(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return;
        }

        var source = IdlMarshal.ToDictionary(realm, value, "AuthenticatorSelectionCriteria");
        OptionalString(realm, source, "authenticatorAttachment");
        IdlMarshal.DictionaryMember(realm, source, "requireResidentKey");
        OptionalString(realm, source, "residentKey");
        OptionalString(realm, source, "userVerification");
    }

    // sequence<PublicKeyCredentialDescriptor>.
    private static void Descriptors(JsRealm realm, JsValue value)
    {
        const string TypeName = "PublicKeyCredentialDescriptor";
        if (value.IsUndefined)
        {
            return;
        }

        IdlMarshal.ToSequence(realm, value, item =>
        {
            var source = IdlMarshal.ToDictionary(realm, item, TypeName);
            IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "id"));
            OptionalStrings(realm, source, "transports");
            return IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, source, TypeName, "type"));
        });
    }

    // AuthenticationExtensionsClientInputs, with the members the WebAuthn IDL defines.
    private static void Extensions(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return;
        }

        var source = IdlMarshal.ToDictionary(realm, value, "AuthenticationExtensionsClientInputs");
        OptionalString(realm, source, "appid");
        OptionalString(realm, source, "appidExclude");
        IdlMarshal.DictionaryMember(realm, source, "credProps");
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
