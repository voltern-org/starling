// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Permissions;

namespace Starling.Bindings;

internal static partial class EncryptedMediaBindings
{
    private const string ClearKey = "org.w3.clearkey";

    private sealed record Capability(string ContentType, string? Scheme, string Robustness);
    private sealed record Configuration(string Label, List<string> Types, List<Capability> Audio, List<Capability> Video);

    private static readonly FrozenSet<string> MediaKeysRequirements =
        FrozenSet.Create(StringComparer.Ordinal, "required", "optional", "not-allowed");

    private static partial JsValue HTMLMediaElementMediaKeys(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, ClearKeyStore.Get(self));

    private static partial JsValue HTMLMediaElementSetMediaKeys(JsRealm realm, Element self, JsValue[] args)
    {
        var keys = args[0].IsNullish ? null : IdlInterfaces.Unwrap<ClearKeyStore>(args[0])
            ?? throw new JsThrow(realm.NewTypeError("Expected MediaKeys or null."));
        ClearKeyStore.Set(self, keys);
        return Resolved(realm, JsValue.Undefined);
    }

    private static JsValue Resolved(JsRealm realm, JsValue value)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        PromiseCtor.Resolve(realm, promise, value);
        return JsValue.Object(promise);
    }

    // EME §3.2.1 requestMediaKeySystemAccess(). The arguments convert first, so a
    // malformed configuration rejects with a TypeError before the Key System check.
    internal static JsValue RequestMediaKeySystemAccess(JsRealm realm, JsValue[] args)
    {
        string keySystem = IdlMarshal.ToDomString(realm, args[0]);
        var configurations = IdlMarshal.ToSequence(realm, args[1], value => ConvertConfiguration(realm, value));

        if (!DocumentPermissionsPolicies.IsAllowedToUse(WindowBinding.AssociatedDocument(realm), PolicyControlledFeature.EncryptedMedia))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The document cannot use encrypted media.");
        }

        if (keySystem.Length == 0)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'requestMediaKeySystemAccess' on 'Navigator': The keySystem parameter is empty."));
        }

        if (configurations.Count == 0)
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'requestMediaKeySystemAccess' on 'Navigator': The supportedConfigurations parameter is empty."));
        }

        if (keySystem == ClearKey && configurations.Find(configuration => configuration is not null) is { } selected)
        {
            return Resolved(realm, IdlInterfaces.Wrap(realm, selected));
        }

        throw DomExceptionBinding.Throw(realm, "NotSupportedError", $"Unsupported keySystem or supportedConfigurations: '{keySystem}'.");
    }

    // Media Capabilities §2.3.5 uses the same capability selection as a direct EME request.
    internal static JsValue DecodingAccess(JsRealm realm, MediaDecodingConfiguration media)
    {
        if (media.Type != MediaDecodingType.File || media.KeySystemConfiguration is not { KeySystem: ClearKey } key
            || key.DistinctiveIdentifier == MediaKeysRequirement.Required || key.PersistentState == MediaKeysRequirement.Required
            || key.InitDataType is not ("" or "keyids" or "cenc") || key.SessionTypes is { Count: 0 }
            || key.SessionTypes?.Any(static type => type != "temporary") == true
            || !DocumentPermissionsPolicies.IsAllowedToUse(WindowBinding.AssociatedDocument(realm), PolicyControlledFeature.EncryptedMedia))
        {
            return JsValue.Null;
        }

        List<Capability> audio = media.Audio is { } a ? [new(a.ContentType, key.Audio?.EncryptionScheme, key.Audio?.Robustness ?? "")] : [];
        List<Capability> video = media.Video is { } v ? [new(v.ContentType, key.Video?.EncryptionScheme, key.Video?.Robustness ?? "")] : [];
        return Filter(audio, "audio/mp4") && Filter(video, "video/mp4")
            ? IdlInterfaces.Wrap(realm, new Configuration("", key.InitDataType.Length == 0 ? [] : [key.InitDataType], audio, video))
            : JsValue.Null;
    }

    // Web IDL §3.2.17: MediaKeySystemConfiguration members in lexicographic order.
    private static Configuration? ConvertConfiguration(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "MediaKeySystemConfiguration");
        JsValue Member(string name) => IdlMarshal.DictionaryMember(realm, dictionary, name);
        var audio = ConvertCapabilities(realm, Member("audioCapabilities"));
        var identifier = ConvertRequirement(realm, Member("distinctiveIdentifier"));
        var types = ConvertStrings(realm, Member("initDataTypes"));
        var label = ConvertString(realm, Member("label"));
        var persistent = ConvertRequirement(realm, Member("persistentState"));
        var sessionTypes = Member("sessionTypes");
        var sessions = ConvertStrings(realm, sessionTypes);
        var video = ConvertCapabilities(realm, Member("videoCapabilities"));
        var supportedTypes = types.FindAll(type => type is "keyids" or "cenc");
        if (identifier == "required" || persistent == "required" || (types.Count > 0 && supportedTypes.Count == 0)
            || (!sessionTypes.IsUndefined && (sessions.Count == 0 || sessions.Exists(type => type != "temporary")))
            || (audio.Count == 0 && video.Count == 0) || !Filter(audio, "audio/mp4") || !Filter(video, "video/mp4"))
        {
            return null;
        }

        return new Configuration(label, supportedTypes, audio, video);
    }

    private static bool Filter(List<Capability> capabilities, string mime)
    {
        if (capabilities.Count == 0)
        {
            return true;
        }

        if (capabilities.Exists(capability => capability.ContentType.Length == 0))
        {
            return false;
        }

        capabilities.RemoveAll(capability => !Supported(capability, mime));
        return capabilities.Count != 0;
    }

    private static bool Supported(Capability capability, string mime)
    {
        var type = capability.ContentType.AsSpan();
        int separator = type.IndexOf(';');
        return capability.Robustness.Length == 0 && capability.Scheme is null or "cenc" && separator > 0
            && type[..separator].Trim().Equals(mime, StringComparison.OrdinalIgnoreCase)
            && !type[(separator + 1)..].ContainsAny(';', ',')
            && (mime != "video/mp4" || type[(separator + 1)..].Contains("avc1.", StringComparison.Ordinal))
            && MediaFormats.CanPlayType(capability.ContentType) == "probably";
    }

    private static List<Capability> ConvertCapabilities(JsRealm realm, JsValue value) =>
        value.IsUndefined ? [] : IdlMarshal.ToSequence(realm, value, item =>
        {
            var capability = IdlMarshal.ToDictionary(realm, item, "MediaKeySystemMediaCapability");
            var type = ConvertString(realm, IdlMarshal.DictionaryMember(realm, capability, "contentType"));
            var scheme = IdlMarshal.DictionaryMember(realm, capability, "encryptionScheme");
            return new Capability(type, scheme.IsNullish ? null : IdlMarshal.ToDomString(realm, scheme),
                ConvertString(realm, IdlMarshal.DictionaryMember(realm, capability, "robustness")));
        });

    private static string ConvertRequirement(JsRealm realm, JsValue value)
    {
        var requirement = value.IsUndefined ? "optional" : IdlMarshal.ToDomString(realm, value);
        return MediaKeysRequirements.Contains(requirement) ? requirement
            : throw new JsThrow(realm.NewTypeError("The value is not a valid MediaKeysRequirement."));
    }

    private static List<string> ConvertStrings(JsRealm realm, JsValue value) =>
        value.IsUndefined ? [] : IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToDomString(realm, item));

    private static string ConvertString(JsRealm realm, JsValue value) => value.IsUndefined ? "" : IdlMarshal.ToDomString(realm, value);

    private static JsValue ConfigurationObject(JsRealm realm, Configuration selected)
    {
        JsValue Dictionary(params (string Name, JsValue Value)[] entries)
        {
            var result = new JsObject(realm.ObjectPrototype);
            foreach (var (name, value) in entries)
            {
                result.DefineOwnProperty(name, PropertyDescriptor.Data(value));
            }

            return JsValue.Object(result);
        }

        JsValue Capabilities(List<Capability> capabilities) => JsValue.Object(new JsArray(realm, [.. capabilities.Select(c => Dictionary(
            ("contentType", JsValue.String(c.ContentType)), ("encryptionScheme", c.Scheme is null ? JsValue.Null : JsValue.String(c.Scheme)),
            ("robustness", JsValue.String(c.Robustness))))]));

        return Dictionary(("audioCapabilities", Capabilities(selected.Audio)), ("distinctiveIdentifier", JsValue.String("not-allowed")),
            ("initDataTypes", JsValue.Object(new JsArray(realm, [.. selected.Types.Select(JsValue.String)]))), ("label", JsValue.String(selected.Label)),
            ("persistentState", JsValue.String("not-allowed")), ("sessionTypes", JsValue.Object(new JsArray(realm, [JsValue.String("temporary")]))),
            ("videoCapabilities", Capabilities(selected.Video)));
    }
}

internal static partial class WindowServicesBindings
{
    private static partial JsValue NavigatorRequestMediaKeySystemAccess(JsRealm realm, WindowNavigator self, JsValue[] args) =>
        EncryptedMediaBindings.RequestMediaKeySystemAccess(realm, args);
}
