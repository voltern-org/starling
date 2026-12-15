// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Permissions;

namespace Starling.Bindings;

// Starling has no Content Decryption Module, so it supports no Key System. No
// MediaKeySystemAccess or MediaKeys object can exist, and the EME interfaces
// that only such objects reach stay unexposed.
internal static partial class EncryptedMediaBindings
{
    private static readonly FrozenSet<string> MediaKeysRequirements =
        FrozenSet.Create(StringComparer.Ordinal, "required", "optional", "not-allowed");

    // EME §7.1: the attribute holds the MediaKeys that setMediaKeys() attached.
    private static partial JsValue HTMLMediaElementMediaKeys(JsRealm realm, Element self, JsObject wrapper) => JsValue.Null;

    // EME §7.2 setMediaKeys(). Web IDL conversion of the MediaKeys? argument
    // accepts only null here. Step 2 then resolves, because the mediaKeys
    // attribute is null as well.
    private static partial JsValue HTMLMediaElementSetMediaKeys(JsRealm realm, Element self, JsValue[] args)
    {
        if (!args[0].IsNullish)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'setMediaKeys' on 'HTMLMediaElement': parameter 1 is not of type 'MediaKeys'."));
        }

        var promise = new JsPromise(realm.PromisePrototype);
        PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
        return JsValue.Object(promise);
    }

    // EME §3.2.1 requestMediaKeySystemAccess(). The arguments convert first, so a
    // malformed configuration rejects with a TypeError before the Key System check.
    internal static JsValue RequestMediaKeySystemAccess(JsRealm realm, JsValue[] args)
    {
        string keySystem = IdlMarshal.ToDomString(realm, args[0]);
        int configurations = IdlMarshal.ToSequence(realm, args[1], value => ConvertConfiguration(realm, value)).Count;

        if (!DocumentPermissionsPolicies.IsAllowedToUse(WindowBinding.AssociatedDocument(realm), PolicyControlledFeature.EncryptedMedia))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The document cannot use encrypted media.");
        }

        if (keySystem.Length == 0)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'requestMediaKeySystemAccess' on 'Navigator': The keySystem parameter is empty."));
        }

        if (configurations == 0)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'requestMediaKeySystemAccess' on 'Navigator': The supportedConfigurations parameter is empty."));
        }

        // Step 7.1: keySystem is not one of the Key Systems the user agent supports.
        throw DomExceptionBinding.Throw(realm, "NotSupportedError", $"Unsupported keySystem or supportedConfigurations: '{keySystem}'.");
    }

    // Web IDL §3.2.17: MediaKeySystemConfiguration members in lexicographic order.
    // Only the conversion is observable, so the values are not kept.
    private static bool ConvertConfiguration(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "MediaKeySystemConfiguration");
        ConvertCapabilities(realm, IdlMarshal.DictionaryMember(realm, dictionary, "audioCapabilities"));
        ConvertRequirement(realm, IdlMarshal.DictionaryMember(realm, dictionary, "distinctiveIdentifier"));
        ConvertStrings(realm, IdlMarshal.DictionaryMember(realm, dictionary, "initDataTypes"));
        ConvertString(realm, IdlMarshal.DictionaryMember(realm, dictionary, "label"));
        ConvertRequirement(realm, IdlMarshal.DictionaryMember(realm, dictionary, "persistentState"));
        ConvertStrings(realm, IdlMarshal.DictionaryMember(realm, dictionary, "sessionTypes"));
        ConvertCapabilities(realm, IdlMarshal.DictionaryMember(realm, dictionary, "videoCapabilities"));
        return true;
    }

    private static void ConvertCapabilities(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return;
        }

        IdlMarshal.ToSequence(realm, value, item =>
        {
            var capability = IdlMarshal.ToDictionary(realm, item, "MediaKeySystemMediaCapability");
            ConvertString(realm, IdlMarshal.DictionaryMember(realm, capability, "contentType"));
            if (IdlMarshal.DictionaryMember(realm, capability, "encryptionScheme") is { IsNullish: false } scheme)
            {
                IdlMarshal.ToDomString(realm, scheme);
            }

            ConvertString(realm, IdlMarshal.DictionaryMember(realm, capability, "robustness"));
            return true;
        });
    }

    private static void ConvertRequirement(JsRealm realm, JsValue value)
    {
        if (!value.IsUndefined && !MediaKeysRequirements.Contains(IdlMarshal.ToDomString(realm, value)))
        {
            throw new JsThrow(realm.NewTypeError("The value is not a valid MediaKeysRequirement."));
        }
    }

    private static void ConvertStrings(JsRealm realm, JsValue value)
    {
        if (!value.IsUndefined)
        {
            IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToDomString(realm, item));
        }
    }

    private static void ConvertString(JsRealm realm, JsValue value)
    {
        if (!value.IsUndefined)
        {
            IdlMarshal.ToDomString(realm, value);
        }
    }
}

internal static partial class WindowServicesBindings
{
    private static partial JsValue NavigatorRequestMediaKeySystemAccess(JsRealm realm, WindowNavigator self, JsValue[] args) =>
        EncryptedMediaBindings.RequestMediaKeySystemAccess(realm, args);
}
