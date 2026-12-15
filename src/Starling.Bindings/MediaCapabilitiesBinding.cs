// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

// Web IDL §3.2.17 converts dictionary members in lexicographic order, inherited
// dictionaries first. §3.2.18 enumeration values index these keyword arrays from 1,
// after each C# enum's Unknown member.
internal static partial class MediaCapabilitiesBindings
{
    private static readonly string[] DecodingTypes = ["file", "media-source", "webrtc"];
    private static readonly string[] EncodingTypes = ["record", "webrtc"];
    private static readonly string[] HdrMetadataTypes = ["smpteSt2086", "smpteSt2094-10", "smpteSt2094-40"];
    private static readonly string[] ColorGamuts = ["srgb", "p3", "rec2020"];
    private static readonly string[] TransferFunctions = ["srgb", "pq", "hlg"];
    private static readonly string[] MediaKeysRequirements = ["required", "optional", "not-allowed"];

    // Media Capabilities §2.5.2 decodingInfo().
    private static partial JsValue MediaCapabilitiesDecodingInfo(JsRealm realm, MediaCapabilities self, JsValue[] args)
    {
        var configuration = ToDecodingConfiguration(realm, args[0]);
        if (!MediaCapabilities.IsValid(configuration))
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'decodingInfo' on 'MediaCapabilities': The configuration is not a valid MediaDecodingConfiguration."));
        }

        var access = JsValue.Null;
        if (configuration.KeySystemConfiguration is not null)
        {
            if (IdlInterfaces.IsWorker(realm))
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Encrypted media queries are not available in workers.");
            }

            if (!IdlInterfaces.IsSecureContext(realm))
            {
                throw DomExceptionBinding.Throw(realm, "SecurityError", "Encrypted media queries need a secure context.");
            }

            access = EncryptedMediaBindings.DecodingAccess(realm, configuration);
        }

        var info = self.DecodingInfo(access.IsNullish ? configuration : configuration with { KeySystemConfiguration = null });
        var result = Info(realm, info);
        Set(result, "configuration", JsValue.Object(FromDecodingConfiguration(realm, configuration)));
        Set(result, "keySystemAccess", info.Supported ? access : JsValue.Null);
        return JsValue.Object(result);
    }

    // Media Capabilities §2.5.3 encodingInfo().
    private static partial JsValue MediaCapabilitiesEncodingInfo(JsRealm realm, MediaCapabilities self, JsValue[] args)
    {
        var configuration = ToEncodingConfiguration(realm, args[0]);
        if (!MediaCapabilities.IsValid(configuration))
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'encodingInfo' on 'MediaCapabilities': The configuration is not a valid MediaEncodingConfiguration."));
        }

        var result = Info(realm, self.EncodingInfo(configuration));
        var copy = new JsObject(realm.ObjectPrototype);
        SetMedia(realm, copy, configuration.Audio, configuration.Video);
        Set(copy, "type", JsValue.String(Keyword(EncodingTypes, configuration.Type)));
        Set(result, "configuration", JsValue.Object(copy));
        return JsValue.Object(result);
    }

    private static MediaDecodingConfiguration ToDecodingConfiguration(JsRealm realm, JsValue value)
    {
        const string Name = "MediaDecodingConfiguration";
        var dictionary = IdlMarshal.ToDictionary(realm, value, Name);
        var audio = Optional(realm, dictionary, "audio", ToAudio);
        var video = Optional(realm, dictionary, "video", ToVideo);
        var keySystem = Optional(realm, dictionary, "keySystemConfiguration", ToKeySystemConfiguration);
        var type = ToEnum<MediaDecodingType>(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "type"), DecodingTypes, "MediaDecodingType");
        return new MediaDecodingConfiguration(type) { Audio = audio, Video = video, KeySystemConfiguration = keySystem };
    }

    private static MediaEncodingConfiguration ToEncodingConfiguration(JsRealm realm, JsValue value)
    {
        const string Name = "MediaEncodingConfiguration";
        var dictionary = IdlMarshal.ToDictionary(realm, value, Name);
        var audio = Optional(realm, dictionary, "audio", ToAudio);
        var video = Optional(realm, dictionary, "video", ToVideo);
        var type = ToEnum<MediaEncodingType>(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "type"), EncodingTypes, "MediaEncodingType");
        return new MediaEncodingConfiguration(type) { Audio = audio, Video = video };
    }

    private static AudioConfiguration ToAudio(JsRealm realm, JsValue value)
    {
        const string Name = "AudioConfiguration";
        var dictionary = IdlMarshal.ToDictionary(realm, value, Name);
        var bitrate = Optional(realm, dictionary, "bitrate", static (realm, v) => (ulong?)ToUnsignedLongLong(realm, v));
        var channels = Optional(realm, dictionary, "channels", IdlMarshal.ToDomString);
        var contentType = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "contentType"));
        var samplerate = Optional(realm, dictionary, "samplerate", static (realm, v) => (uint?)(uint)IdlMarshal.ToUnsignedLong(realm, v));
        var spatialRendering = Optional(realm, dictionary, "spatialRendering", static (_, v) => (bool?)JsValue.ToBoolean(v));
        return new AudioConfiguration(contentType)
        {
            Bitrate = bitrate,
            Channels = channels,
            Samplerate = samplerate,
            SpatialRendering = spatialRendering,
        };
    }

    private static VideoConfiguration ToVideo(JsRealm realm, JsValue value)
    {
        const string Name = "VideoConfiguration";
        var dictionary = IdlMarshal.ToDictionary(realm, value, Name);
        var bitrate = ToUnsignedLongLong(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "bitrate"));
        var colorGamut = Optional(realm, dictionary, "colorGamut", static (realm, v) => (ColorGamut?)ToEnum<ColorGamut>(realm, v, ColorGamuts, "ColorGamut"));
        var contentType = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "contentType"));
        var framerate = IdlMarshal.ToDouble(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "framerate"));
        var hasAlphaChannel = Optional(realm, dictionary, "hasAlphaChannel", static (_, v) => (bool?)JsValue.ToBoolean(v));
        var hdrMetadataType = Optional(realm, dictionary, "hdrMetadataType",
            static (realm, v) => (HdrMetadataType?)ToEnum<HdrMetadataType>(realm, v, HdrMetadataTypes, "HdrMetadataType"));
        var height = (uint)IdlMarshal.ToUnsignedLong(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "height"));
        var scalabilityMode = Optional(realm, dictionary, "scalabilityMode", IdlMarshal.ToDomString);
        var spatialScalability = Optional(realm, dictionary, "spatialScalability", static (_, v) => (bool?)JsValue.ToBoolean(v));
        var transferFunction = Optional(realm, dictionary, "transferFunction",
            static (realm, v) => (TransferFunction?)ToEnum<TransferFunction>(realm, v, TransferFunctions, "TransferFunction"));
        var width = (uint)IdlMarshal.ToUnsignedLong(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "width"));
        return new VideoConfiguration(contentType, width, height, bitrate, framerate)
        {
            HasAlphaChannel = hasAlphaChannel,
            HdrMetadataType = hdrMetadataType,
            ColorGamut = colorGamut,
            TransferFunction = transferFunction,
            ScalabilityMode = scalabilityMode,
            SpatialScalability = spatialScalability,
        };
    }

    private static MediaCapabilitiesKeySystemConfiguration ToKeySystemConfiguration(JsRealm realm, JsValue value)
    {
        const string Name = "MediaCapabilitiesKeySystemConfiguration";
        var dictionary = IdlMarshal.ToDictionary(realm, value, Name);
        var audio = Optional(realm, dictionary, "audio", ToTrack);
        var distinctiveIdentifier = Optional(realm, dictionary, "distinctiveIdentifier", ToRequirement) ?? MediaKeysRequirement.Optional;
        var initDataType = Optional(realm, dictionary, "initDataType", IdlMarshal.ToDomString) ?? "";
        var keySystem = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, Name, "keySystem"));
        var persistentState = Optional(realm, dictionary, "persistentState", ToRequirement) ?? MediaKeysRequirement.Optional;
        var sessionTypes = Optional(realm, dictionary, "sessionTypes",
            static (realm, v) => (IReadOnlyList<string>)IdlMarshal.ToSequence(realm, v, item => IdlMarshal.ToDomString(realm, item)));
        var video = Optional(realm, dictionary, "video", ToTrack);
        return new MediaCapabilitiesKeySystemConfiguration(keySystem, initDataType, distinctiveIdentifier, persistentState)
        {
            SessionTypes = sessionTypes,
            Audio = audio,
            Video = video,
        };
    }

    private static KeySystemTrackConfiguration ToTrack(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "KeySystemTrackConfiguration");
        var encryptionScheme = IdlMarshal.DictionaryMember(realm, dictionary, "encryptionScheme") is { IsNullish: false } scheme
            ? IdlMarshal.ToDomString(realm, scheme)
            : null;
        var robustness = Optional(realm, dictionary, "robustness", IdlMarshal.ToDomString) ?? "";
        return new KeySystemTrackConfiguration(robustness, encryptionScheme);
    }

    private static MediaKeysRequirement? ToRequirement(JsRealm realm, JsValue value) =>
        ToEnum<MediaKeysRequirement>(realm, value, MediaKeysRequirements, "MediaKeysRequirement");

    private static T? Optional<T>(JsRealm realm, JsObject? dictionary, string member, Func<JsRealm, JsValue, T> convert)
    {
        var value = IdlMarshal.DictionaryMember(realm, dictionary, member);
        return value.IsUndefined ? default : convert(realm, value);
    }

    private static T ToEnum<T>(JsRealm realm, JsValue value, string[] keywords, string typeName)
        where T : struct, Enum
    {
        int index = Array.IndexOf(keywords, IdlMarshal.ToDomString(realm, value));
        return index < 0
            ? throw new JsThrow(realm.NewTypeError($"The value is not a valid {typeName}."))
            : (T)Enum.ToObject(typeof(T), index + 1);
    }

    private static string Keyword<T>(string[] keywords, T value)
        where T : struct, Enum => keywords[Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) - 1];

    // Web IDL §3.2.4.10 unsigned long long: ConvertToInt with 64 bits, modulo 2^64.
    // The remainder of a double by 2^64 is exact, and so is its conversion to ulong.
    private static ulong ToUnsignedLongLong(JsRealm realm, JsValue value)
    {
        double number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            return 0;
        }

        double remainder = Math.Truncate(number) % 18446744073709551616.0;
        return remainder >= 0 ? (ulong)remainder : unchecked(0UL - (ulong)(-remainder));
    }

    private static JsObject Info(JsRealm realm, MediaCapabilitiesInfo info)
    {
        var result = new JsObject(realm.ObjectPrototype);
        Set(result, "powerEfficient", JsValue.Boolean(info.PowerEfficient));
        Set(result, "smooth", JsValue.Boolean(info.Smooth));
        Set(result, "supported", JsValue.Boolean(info.Supported));
        return result;
    }

    // §2.3.2 step 2: a new configuration with every member the caller passed.
    private static JsObject FromDecodingConfiguration(JsRealm realm, MediaDecodingConfiguration configuration)
    {
        var copy = new JsObject(realm.ObjectPrototype);
        SetMedia(realm, copy, configuration.Audio, configuration.Video);
        if (configuration.KeySystemConfiguration is { } keySystem)
        {
            var key = new JsObject(realm.ObjectPrototype);
            SetTrack(realm, key, "audio", keySystem.Audio);
            Set(key, "distinctiveIdentifier", JsValue.String(Keyword(MediaKeysRequirements, keySystem.DistinctiveIdentifier)));
            Set(key, "initDataType", JsValue.String(keySystem.InitDataType));
            Set(key, "keySystem", JsValue.String(keySystem.KeySystem));
            Set(key, "persistentState", JsValue.String(Keyword(MediaKeysRequirements, keySystem.PersistentState)));
            if (keySystem.SessionTypes is { } sessionTypes)
            {
                Set(key, "sessionTypes", JsValue.Object(new JsArray(realm, [.. sessionTypes.Select(JsValue.String)])));
            }

            SetTrack(realm, key, "video", keySystem.Video);
            Set(copy, "keySystemConfiguration", JsValue.Object(key));
        }

        Set(copy, "type", JsValue.String(Keyword(DecodingTypes, configuration.Type)));
        return copy;
    }

    private static void SetMedia(JsRealm realm, JsObject target, AudioConfiguration? audio, VideoConfiguration? video)
    {
        if (audio is not null)
        {
            var o = new JsObject(realm.ObjectPrototype);
            SetIf(o, "bitrate", audio.Bitrate, static v => JsValue.Number(v));
            SetIf(o, "channels", audio.Channels, JsValue.String);
            Set(o, "contentType", JsValue.String(audio.ContentType));
            SetIf(o, "samplerate", audio.Samplerate, static v => JsValue.Number(v));
            SetIf(o, "spatialRendering", audio.SpatialRendering, JsValue.Boolean);
            Set(target, "audio", JsValue.Object(o));
        }

        if (video is not null)
        {
            var o = new JsObject(realm.ObjectPrototype);
            Set(o, "bitrate", JsValue.Number(video.Bitrate));
            SetIf(o, "colorGamut", video.ColorGamut, v => JsValue.String(Keyword(ColorGamuts, v)));
            Set(o, "contentType", JsValue.String(video.ContentType));
            Set(o, "framerate", JsValue.Number(video.Framerate));
            SetIf(o, "hasAlphaChannel", video.HasAlphaChannel, JsValue.Boolean);
            SetIf(o, "hdrMetadataType", video.HdrMetadataType, v => JsValue.String(Keyword(HdrMetadataTypes, v)));
            Set(o, "height", JsValue.Number(video.Height));
            SetIf(o, "scalabilityMode", video.ScalabilityMode, JsValue.String);
            SetIf(o, "spatialScalability", video.SpatialScalability, JsValue.Boolean);
            SetIf(o, "transferFunction", video.TransferFunction, v => JsValue.String(Keyword(TransferFunctions, v)));
            Set(o, "width", JsValue.Number(video.Width));
            Set(target, "video", JsValue.Object(o));
        }
    }

    private static void SetTrack(JsRealm realm, JsObject target, string member, KeySystemTrackConfiguration? track)
    {
        if (track is null)
        {
            return;
        }

        var o = new JsObject(realm.ObjectPrototype);
        Set(o, "encryptionScheme", track.EncryptionScheme is { } scheme ? JsValue.String(scheme) : JsValue.Null);
        Set(o, "robustness", JsValue.String(track.Robustness));
        Set(target, member, JsValue.Object(o));
    }

    private static void SetIf<T>(JsObject target, string member, T? value, Func<T, JsValue> wrap)
        where T : struct
    {
        if (value is { } present)
        {
            Set(target, member, wrap(present));
        }
    }

    private static void SetIf(JsObject target, string member, string? value, Func<string, JsValue> wrap)
    {
        if (value is not null)
        {
            Set(target, member, wrap(value));
        }
    }

    private static void Set(JsObject target, string member, JsValue value) =>
        target.DefineOwnProperty(member, PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
}
