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

    private static CredentialsContainer Container(JsRealm realm) =>
        WindowBinding.NavigatorFor(realm)?.Credentials
            ?? throw new InvalidOperationException("PublicKeyCredential is exposed only on Window.");

    private static void Data(JsObject target, string name, JsValue value) =>
        target.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));

    // WebAuthn §3 base64url: the URL-safe alphabet with no padding, whitespace
    // or other characters. Null when the text is not a valid encoding.
    private static byte[]? DecodeBase64Url(string text)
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
