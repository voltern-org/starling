// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Buffers.Text;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class WebAuthnBindings
{
    private static readonly SearchValues<char> Base64UrlAlphabet =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    // WebAuthn §5.1 isConditionalMediationAvailable().
    private static partial JsValue PublicKeyCredentialStaticIsConditionalMediationAvailable(JsRealm realm) =>
        FetchBinding.ResolvedPromise(realm, JsValue.Boolean(Container(realm).ConditionalMediationAvailable));

    // WebAuthn §5.1.6 isUserVerifyingPlatformAuthenticatorAvailable().
    private static partial JsValue PublicKeyCredentialStaticIsUserVerifyingPlatformAuthenticatorAvailable(JsRealm realm) =>
        FetchBinding.ResolvedPromise(realm, JsValue.Boolean(Container(realm).UserVerifyingPlatformAuthenticatorAvailable));

    // WebAuthn §5.1.7 getClientCapabilities(): a record whose keys are sorted.
    private static partial JsValue PublicKeyCredentialStaticGetClientCapabilities(JsRealm realm)
    {
        var capabilities = realm.NewOrdinaryObject();
        foreach (var (name, supported) in Container(realm).ClientCapabilities)
        {
            Data(capabilities, name, JsValue.Boolean(supported));
        }

        return FetchBinding.ResolvedPromise(realm, JsValue.Object(capabilities));
    }

    // WebAuthn §5.1.8: converts PublicKeyCredentialCreationOptionsJSON to
    // PublicKeyCredentialCreationOptions. Members are read and written in
    // Web IDL §3.2.17 order.
    private static partial JsValue PublicKeyCredentialStaticParseCreationOptionsFromJSON(JsRealm realm, JsValue[] args)
    {
        const string TypeName = "PublicKeyCredentialCreationOptionsJSON";
        var json = new JsonOptions(realm);
        var options = IdlMarshal.ToDictionary(realm, args[0], TypeName);
        var result = realm.NewOrdinaryObject();
        Data(result, "attestation", JsValue.String(json.OptionalString(options, "attestation") ?? "none"));
        json.SetStrings(result, "attestationFormats", json.OptionalStrings(options, "attestationFormats") ?? []);
        var selection = json.Member(options, "authenticatorSelection");
        if (!selection.IsUndefined)
        {
            Data(result, "authenticatorSelection", JsValue.Object(json.AuthenticatorSelection(selection)));
        }

        json.SetBuffer(result, "challenge", json.RequiredString(options, TypeName, "challenge"));
        Data(result, "excludeCredentials", json.Descriptors(json.Member(options, "excludeCredentials")));
        json.SetExtensions(result, json.Member(options, "extensions"));
        json.SetStrings(result, "hints", json.OptionalStrings(options, "hints") ?? []);
        Data(result, "pubKeyCredParams", json.Parameters(json.Required(options, TypeName, "pubKeyCredParams")));
        Data(result, "rp", JsValue.Object(json.RpEntity(json.Required(options, TypeName, "rp"))));
        json.SetUnsignedLong(result, "timeout", json.Member(options, "timeout"));
        Data(result, "user", JsValue.Object(json.UserEntity(json.Required(options, TypeName, "user"))));
        json.DecodeBuffers();
        return JsValue.Object(result);
    }

    // WebAuthn §5.1.9: converts PublicKeyCredentialRequestOptionsJSON to
    // PublicKeyCredentialRequestOptions.
    private static partial JsValue PublicKeyCredentialStaticParseRequestOptionsFromJSON(JsRealm realm, JsValue[] args)
    {
        const string TypeName = "PublicKeyCredentialRequestOptionsJSON";
        var json = new JsonOptions(realm);
        var options = IdlMarshal.ToDictionary(realm, args[0], TypeName);
        var result = realm.NewOrdinaryObject();
        Data(result, "allowCredentials", json.Descriptors(json.Member(options, "allowCredentials")));
        json.SetBuffer(result, "challenge", json.RequiredString(options, TypeName, "challenge"));
        json.SetExtensions(result, json.Member(options, "extensions"));
        json.SetStrings(result, "hints", json.OptionalStrings(options, "hints") ?? []);
        json.SetString(result, "rpId", json.OptionalString(options, "rpId"));
        json.SetUnsignedLong(result, "timeout", json.Member(options, "timeout"));
        Data(result, "userVerification", JsValue.String(json.OptionalString(options, "userVerification") ?? "preferred"));
        json.DecodeBuffers();
        return JsValue.Object(result);
    }

    // WebAuthn §5.1 getClientExtensionResults(): an output only for each
    // extension the ceremony processed (§9.4).
    private static partial JsValue PublicKeyCredentialGetClientExtensionResults(JsRealm realm, PublicKeyCredential self, JsObject wrapper) =>
        JsValue.Object(ExtensionOutputs(realm, self, json: false));

    // AuthenticationExtensionsClientOutputs, or its JSON form with base64url buffers.
    private static JsObject ExtensionOutputs(JsRealm realm, PublicKeyCredential self, bool json)
    {
        var outputs = realm.NewOrdinaryObject();
        if (self.CredentialProperties is { } properties)
        {
            var credProps = realm.NewOrdinaryObject();
            if (properties.ResidentKey is { } residentKey)
            {
                Data(credProps, "rk", JsValue.Boolean(residentKey));
            }

            Data(outputs, "credProps", JsValue.Object(credProps));
        }

        if (self.LargeBlob is { } largeBlob)
        {
            var largeBlobOutput = realm.NewOrdinaryObject();
            switch (largeBlob)
            {
                case LargeBlobOutputs.Read { Blob: { } blob }:
                    Data(largeBlobOutput, "blob", Buffer(realm, blob, json));
                    break;
                case LargeBlobOutputs.Registration registration:
                    Data(largeBlobOutput, "supported", JsValue.Boolean(registration.Supported));
                    break;
                case LargeBlobOutputs.Write write:
                    Data(largeBlobOutput, "written", JsValue.Boolean(write.Written));
                    break;
            }

            Data(outputs, "largeBlob", JsValue.Object(largeBlobOutput));
        }

        if (self.Prf is { } prf)
        {
            var prfOutput = realm.NewOrdinaryObject();
            if (prf.Enabled is { } enabled)
            {
                Data(prfOutput, "enabled", JsValue.Boolean(enabled));
            }

            if (prf.Results is { } results)
            {
                var values = realm.NewOrdinaryObject();
                Data(values, "first", Buffer(realm, results.First, json));
                if (results.Second is { } second)
                {
                    Data(values, "second", Buffer(realm, second, json));
                }

                Data(prfOutput, "results", JsValue.Object(values));
            }

            Data(outputs, "prf", JsValue.Object(prfOutput));
        }

        return outputs;
    }

    // WebAuthn §5.2.1.1 getPublicKey(): null for an algorithm the client does not parse.
    private static partial JsValue AuthenticatorAttestationResponseGetPublicKey(JsRealm realm, AuthenticatorAttestationResponse self, JsObject wrapper) =>
        self.PublicKey is { } key ? JsValue.Object(ArrayBufferCtor.FromBytes(realm, key.Span)) : JsValue.Null;

    // WebAuthn §5.1 toJSON(): RegistrationResponseJSON or AuthenticationResponseJSON,
    // members in Web IDL order.
    private static partial JsValue PublicKeyCredentialToJSON(JsRealm realm, PublicKeyCredential self, JsObject wrapper)
    {
        var json = realm.NewOrdinaryObject();
        if (self.AuthenticatorAttachmentKeyword is { } attachment)
        {
            Data(json, "authenticatorAttachment", JsValue.String(attachment));
        }

        Data(json, "clientExtensionResults", JsValue.Object(ExtensionOutputs(realm, self, json: true)));
        Data(json, "id", JsValue.String(self.Id));
        Data(json, "rawId", JsValue.String(Base64Url.EncodeToString(self.RawId.Span)));
        var response = realm.NewOrdinaryObject();
        if (self.Response is AuthenticatorAttestationResponse attestation)
        {
            Data(response, "attestationObject", JsValue.String(Base64Url.EncodeToString(attestation.AttestationObject.Span)));
            Data(response, "authenticatorData", JsValue.String(Base64Url.EncodeToString(attestation.AuthenticatorData.Span)));
            Data(response, "clientDataJSON", JsValue.String(Base64Url.EncodeToString(attestation.ClientDataJSON.Span)));
            if (attestation.PublicKey is { } key)
            {
                Data(response, "publicKey", JsValue.String(Base64Url.EncodeToString(key.Span)));
            }

            Data(response, "publicKeyAlgorithm", JsValue.Number(attestation.PublicKeyAlgorithm));
            Data(response, "transports", IdlMarshal.WrapStringArray(realm, attestation.GetTransports()));
        }
        else if (self.Response is AuthenticatorAssertionResponse assertion)
        {
            Data(response, "authenticatorData", JsValue.String(Base64Url.EncodeToString(assertion.AuthenticatorData.Span)));
            Data(response, "clientDataJSON", JsValue.String(Base64Url.EncodeToString(assertion.ClientDataJSON.Span)));
            Data(response, "signature", JsValue.String(Base64Url.EncodeToString(assertion.Signature.Span)));
            if (assertion.UserHandle is { } userHandle)
            {
                Data(response, "userHandle", JsValue.String(Base64Url.EncodeToString(userHandle.Span)));
            }
        }

        Data(json, "response", JsValue.Object(response));
        Data(json, "type", JsValue.String(self.Type));
        return JsValue.Object(json);
    }

    // WebAuthn §5.1.10.2 signalUnknownCredential().
    private static partial JsValue PublicKeyCredentialStaticSignalUnknownCredential(JsRealm realm, UnknownCredentialOptions options)
    {
        var credentialId = SignalId(realm, options.CredentialId, "credentialId");
        return Signal(realm, options.RpId, new WebAuthnSignal.UnknownCredential(options.RpId, credentialId));
    }

    // WebAuthn §5.1.10.3 signalAllAcceptedCredentials(). The generator does not
    // convert a sequence member, so the dictionary converts here, members in
    // lexicographic order.
    private static partial JsValue PublicKeyCredentialStaticSignalAllAcceptedCredentials(JsRealm realm, JsValue[] args)
    {
        const string TypeName = "AllAcceptedCredentialsOptions";
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), TypeName);
        var accepted = IdlMarshal.ToSequence(realm, IdlMarshal.RequiredMember(realm, options, TypeName, "allAcceptedCredentialIds"),
            item => IdlMarshal.ToDomString(realm, item));
        var rpId = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, options, TypeName, "rpId"));
        var userIdText = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, options, TypeName, "userId"));
        var userId = SignalId(realm, userIdText, "userId");
        List<ReadOnlyMemory<byte>> acceptedIds = [];
        foreach (var credentialId in accepted)
        {
            acceptedIds.Add(SignalId(realm, credentialId, "allAcceptedCredentialIds"));
        }

        return Signal(realm, rpId, new WebAuthnSignal.AllAcceptedCredentials(rpId, userId, acceptedIds));
    }

    // WebAuthn §5.1.10.4 signalCurrentUserDetails().
    private static partial JsValue PublicKeyCredentialStaticSignalCurrentUserDetails(JsRealm realm, CurrentUserDetailsOptions options)
    {
        var userId = SignalId(realm, options.UserId, "userId");
        return Signal(realm, options.RpId, new WebAuthnSignal.CurrentUserDetails(options.RpId, userId, options.Name, options.DisplayName));
    }

    // A signal method's base64url decoding step: an error rejects with TypeError.
    private static byte[] SignalId(JsRealm realm, string text, string member) =>
        DecodeBase64Url(text) ?? throw new JsThrow(realm.NewTypeError($"The '{member}' member is not a base64url string."));

    // §5.1.10.1: the promise resolves once the RP ID is valid, which for a
    // related RP ID waits for its well-known document (§5.11.1). Then every
    // authenticator available, which is the host's if there is one, receives
    // the signal.
    private static JsValue Signal(JsRealm realm, string rpId, WebAuthnSignal signal)
    {
        var container = Container(realm);
        if (WebAuthnCeremonies.CheckSignalRpId(realm, rpId, container.RelatedOriginsSupported) is WebAuthnCeremonies.RpIdCheck.Valid)
        {
            Send(container, signal);
            return FetchBinding.ResolvedPromise(realm, JsValue.Undefined);
        }

        var promise = new JsPromise(realm.PromisePrototype);
        WebAuthnRelatedOrigins.ValidateAsync(realm, rpId, container.Lifetime).ContinueWith(
            validated => WindowEventLoop.Post(realm, () =>
            {
                if (container.Lifetime.IsCancellationRequested)
                {
                    return;
                }

                if (validated is { Status: TaskStatus.RanToCompletion, Result: true })
                {
                    PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
                    Send(container, signal);
                }
                else
                {
                    PromiseCtor.Reject(realm, promise, DomExceptionBinding.Make(realm, "SecurityError", $"'{rpId}' does not list this origin as related."));
                }
            }),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return JsValue.Object(promise);
    }

    private static void Send(CredentialsContainer container, WebAuthnSignal signal)
    {
        if (container.Host is not { } host)
        {
            return;
        }

        Task sent;
        try
        {
            sent = host.SignalAsync(signal, container.Lifetime) ?? Task.CompletedTask;
        }
        catch (Exception exception)
        {
            sent = Task.FromException(exception);
        }

        // The page never sees the outcome; observe a fault so it is not unobserved.
        sent.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private static JsValue Buffer(JsRealm realm, ReadOnlyMemory<byte> bytes, bool json) =>
        json ? JsValue.String(Base64Url.EncodeToString(bytes.Span)) : JsValue.Object(ArrayBufferCtor.FromBytes(realm, bytes.Span));

    private static CredentialsContainer Container(JsRealm realm) =>
        WindowBinding.NavigatorFor(realm)?.Credentials
            ?? throw new InvalidOperationException("PublicKeyCredential is exposed only on Window.");

    private static void Data(JsObject target, string name, JsValue value) =>
        target.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));

    // WebAuthn §3 base64url: the URL-safe alphabet with no padding, whitespace
    // or other characters. Null when the text is not a valid encoding.
    internal static byte[]? DecodeBase64Url(string text)
    {
        if (text.Length % 4 == 1 || text.AsSpan().ContainsAnyExcept(Base64UrlAlphabet))
        {
            return null;
        }

        try
        {
            return Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // Web IDL conversion of the JSON option dictionaries. Base64URLString
    // members convert as strings first; DecodeBuffers runs after every member
    // converted, so a TypeError from Web IDL wins over an EncodingError.
    private sealed class JsonOptions(JsRealm realm)
    {
        private readonly List<(JsObject Target, string Member, string Text)> _buffers = [];

        public JsValue Member(JsObject? dictionary, string member) => IdlMarshal.DictionaryMember(realm, dictionary, member);

        public JsValue Required(JsObject? dictionary, string typeName, string member) =>
            IdlMarshal.RequiredMember(realm, dictionary, typeName, member);

        public string? OptionalString(JsObject? dictionary, string member)
        {
            var value = Member(dictionary, member);
            return value.IsUndefined ? null : IdlMarshal.ToDomString(realm, value);
        }

        public string RequiredString(JsObject? dictionary, string typeName, string member) =>
            IdlMarshal.ToDomString(realm, Required(dictionary, typeName, member));

        public List<string>? OptionalStrings(JsObject? dictionary, string member)
        {
            var value = Member(dictionary, member);
            return value.IsUndefined ? null : IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToDomString(realm, item));
        }

        public void SetString(JsObject target, string member, string? value)
        {
            if (value is not null)
            {
                Data(target, member, JsValue.String(value));
            }
        }

        public void SetStrings(JsObject target, string member, List<string>? values)
        {
            if (values is not null)
            {
                Data(target, member, IdlMarshal.WrapStringArray(realm, values));
            }
        }

        public void SetBoolean(JsObject target, string member, JsValue value)
        {
            if (!value.IsUndefined)
            {
                Data(target, member, JsValue.Boolean(JsValue.ToBoolean(value)));
            }
        }

        public void SetUnsignedLong(JsObject target, string member, JsValue value)
        {
            if (!value.IsUndefined)
            {
                Data(target, member, JsValue.Number(AbstractOperations.ToUint32(realm, value)));
            }
        }

        // Holds the member's place in the property order until DecodeBuffers sets the ArrayBuffer.
        public void SetBuffer(JsObject target, string member, string? text)
        {
            if (text is null)
            {
                return;
            }

            Data(target, member, JsValue.Undefined);
            _buffers.Add((target, member, text));
        }

        public void DecodeBuffers()
        {
            foreach (var (target, member, text) in _buffers)
            {
                var bytes = DecodeBase64Url(text)
                    ?? throw DomExceptionBinding.Throw(realm, "EncodingError", $"The '{member}' member is not a base64url string.");
                Data(target, member, JsValue.Object(ArrayBufferCtor.FromOwnedBytes(realm, bytes)));
            }
        }

        // AuthenticatorSelectionCriteria.
        public JsObject AuthenticatorSelection(JsValue value)
        {
            var source = IdlMarshal.ToDictionary(realm, value, "AuthenticatorSelectionCriteria");
            var result = realm.NewOrdinaryObject();
            SetString(result, "authenticatorAttachment", OptionalString(source, "authenticatorAttachment"));
            var requireResidentKey = Member(source, "requireResidentKey");
            Data(result, "requireResidentKey", JsValue.Boolean(JsValue.ToBoolean(requireResidentKey)));
            SetString(result, "residentKey", OptionalString(source, "residentKey"));
            Data(result, "userVerification", JsValue.String(OptionalString(source, "userVerification") ?? "preferred"));
            return result;
        }

        // sequence<PublicKeyCredentialDescriptorJSON> with the default [].
        public JsValue Descriptors(JsValue value)
        {
            const string TypeName = "PublicKeyCredentialDescriptorJSON";
            if (value.IsUndefined)
            {
                return NodeBindings.MakeArray(realm, []);
            }

            var items = IdlMarshal.ToSequence(realm, value, item =>
            {
                var source = IdlMarshal.ToDictionary(realm, item, TypeName);
                var result = realm.NewOrdinaryObject();
                SetBuffer(result, "id", RequiredString(source, TypeName, "id"));
                SetStrings(result, "transports", OptionalStrings(source, "transports"));
                Data(result, "type", JsValue.String(RequiredString(source, TypeName, "type")));
                return JsValue.Object(result);
            });
            return NodeBindings.MakeArray(realm, items);
        }

        // required sequence<PublicKeyCredentialParameters>.
        public JsValue Parameters(JsValue value)
        {
            const string TypeName = "PublicKeyCredentialParameters";
            var items = IdlMarshal.ToSequence(realm, value, item =>
            {
                var source = IdlMarshal.ToDictionary(realm, item, TypeName);
                var result = realm.NewOrdinaryObject();
                Data(result, "alg", JsValue.Number(AbstractOperations.ToInt32(realm, Required(source, TypeName, "alg"))));
                Data(result, "type", JsValue.String(RequiredString(source, TypeName, "type")));
                return JsValue.Object(result);
            });
            return NodeBindings.MakeArray(realm, items);
        }

        // PublicKeyCredentialRpEntity: the inherited name member comes first.
        public JsObject RpEntity(JsValue value)
        {
            const string TypeName = "PublicKeyCredentialRpEntity";
            var source = IdlMarshal.ToDictionary(realm, value, TypeName);
            var result = realm.NewOrdinaryObject();
            Data(result, "name", JsValue.String(RequiredString(source, TypeName, "name")));
            SetString(result, "id", OptionalString(source, "id"));
            return result;
        }

        // PublicKeyCredentialUserEntityJSON has no parent, so it reads name last.
        // PublicKeyCredentialUserEntity inherits name, so it writes name first.
        public JsObject UserEntity(JsValue value)
        {
            const string TypeName = "PublicKeyCredentialUserEntityJSON";
            var source = IdlMarshal.ToDictionary(realm, value, TypeName);
            var displayName = RequiredString(source, TypeName, "displayName");
            var id = RequiredString(source, TypeName, "id");
            var name = RequiredString(source, TypeName, "name");
            var result = realm.NewOrdinaryObject();
            Data(result, "name", JsValue.String(name));
            Data(result, "displayName", JsValue.String(displayName));
            SetBuffer(result, "id", id);
            return result;
        }

        // AuthenticationExtensionsClientInputsJSON: the client extension
        // inputs that the WebAuthn IDL defines. Other members are dropped.
        public void SetExtensions(JsObject target, JsValue value)
        {
            if (value.IsUndefined)
            {
                return;
            }

            var source = IdlMarshal.ToDictionary(realm, value, "AuthenticationExtensionsClientInputsJSON");
            var result = realm.NewOrdinaryObject();
            SetString(result, "appid", OptionalString(source, "appid"));
            SetString(result, "appidExclude", OptionalString(source, "appidExclude"));
            SetBoolean(result, "credProps", Member(source, "credProps"));
            var largeBlob = Member(source, "largeBlob");
            if (!largeBlob.IsUndefined)
            {
                Data(result, "largeBlob", JsValue.Object(LargeBlob(largeBlob)));
            }

            var prf = Member(source, "prf");
            if (!prf.IsUndefined)
            {
                Data(result, "prf", JsValue.Object(Prf(prf)));
            }

            SetString(result, "remoteClientDataJSON", OptionalString(source, "remoteClientDataJSON"));
            Data(target, "extensions", JsValue.Object(result));
        }

        private JsObject LargeBlob(JsValue value)
        {
            var source = IdlMarshal.ToDictionary(realm, value, "AuthenticationExtensionsLargeBlobInputsJSON");
            var result = realm.NewOrdinaryObject();
            SetBoolean(result, "read", Member(source, "read"));
            SetString(result, "support", OptionalString(source, "support"));
            SetBuffer(result, "write", OptionalString(source, "write"));
            return result;
        }

        private JsObject Prf(JsValue value)
        {
            var source = IdlMarshal.ToDictionary(realm, value, "AuthenticationExtensionsPRFInputsJSON");
            var result = realm.NewOrdinaryObject();
            var eval = Member(source, "eval");
            if (!eval.IsUndefined)
            {
                Data(result, "eval", JsValue.Object(PrfValues(eval)));
            }

            var byCredential = Member(source, "evalByCredential");
            if (!byCredential.IsUndefined)
            {
                Data(result, "evalByCredential", JsValue.Object(PrfRecord(byCredential)));
            }

            return result;
        }

        // Web IDL §3.2.23 record<DOMString, AuthenticationExtensionsPRFValuesJSON>.
        private JsObject PrfRecord(JsValue value)
        {
            if (!value.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("The evalByCredential member is not an object."));
            }

            var source = value.AsObject;
            var result = realm.NewOrdinaryObject();
            foreach (var key in source.OwnPropertyKeys.ToList())
            {
                if (key.IsSymbol || source.GetOwnPropertyDescriptor(key) is not { Enumerable: true })
                {
                    continue;
                }

                Data(result, key.ToString(), JsValue.Object(PrfValues(source.Get(key))));
            }

            return result;
        }

        private JsObject PrfValues(JsValue value)
        {
            const string TypeName = "AuthenticationExtensionsPRFValuesJSON";
            var source = IdlMarshal.ToDictionary(realm, value, TypeName);
            var result = realm.NewOrdinaryObject();
            SetBuffer(result, "first", RequiredString(source, TypeName, "first"));
            SetBuffer(result, "second", OptionalString(source, "second"));
            return result;
        }
    }
}

/// <summary>WebAuthn §5.1.10 <c>UnknownCredentialOptions</c>, as Web IDL converts it.</summary>
internal sealed record UnknownCredentialOptions(string CredentialId, string RpId);

/// <summary>WebAuthn §5.1.10 <c>CurrentUserDetailsOptions</c>, as Web IDL converts it.</summary>
internal sealed record CurrentUserDetailsOptions(string DisplayName, string Name, string RpId, string UserId);
