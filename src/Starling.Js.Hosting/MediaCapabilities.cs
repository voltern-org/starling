// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Collections.Frozen;
using Starling.Common.Media;
using Starling.Net;

namespace Starling.Js.Hosting;

/// <summary>Media Capabilities <c>MediaDecodingType</c>.</summary>
public enum MediaDecodingType
{
    Unknown = 0,
    File,
    MediaSource,
    Webrtc,
}

/// <summary>Media Capabilities <c>MediaEncodingType</c>.</summary>
public enum MediaEncodingType
{
    Unknown = 0,
    Record,
    Webrtc,
}

/// <summary>Media Capabilities <c>HdrMetadataType</c>.</summary>
public enum HdrMetadataType
{
    Unknown = 0,
    SmpteSt2086,
    SmpteSt209410,
    SmpteSt209440,
}

/// <summary>Media Capabilities <c>ColorGamut</c>.</summary>
public enum ColorGamut
{
    Unknown = 0,
    Srgb,
    P3,
    Rec2020,
}

/// <summary>Media Capabilities <c>TransferFunction</c>.</summary>
public enum TransferFunction
{
    Unknown = 0,
    Srgb,
    Pq,
    Hlg,
}

/// <summary>Encrypted Media Extensions <c>MediaKeysRequirement</c>.</summary>
public enum MediaKeysRequirement
{
    Unknown = 0,
    Required,
    Optional,
    NotAllowed,
}

/// <summary>Media Capabilities <c>VideoConfiguration</c>. A null optional member was not specified.</summary>
/// <param name="ContentType">The MIME type of the video track, as the caller wrote it.</param>
/// <param name="Width">Visible encoded pixels across.</param>
/// <param name="Height">Visible encoded pixels down.</param>
/// <param name="Bitrate">Bits per second.</param>
/// <param name="Framerate">Frames per second; finite.</param>
public sealed record VideoConfiguration(string ContentType, uint Width, uint Height, ulong Bitrate, double Framerate)
{
    public bool? HasAlphaChannel { get; init; }
    public HdrMetadataType? HdrMetadataType { get; init; }
    public ColorGamut? ColorGamut { get; init; }
    public TransferFunction? TransferFunction { get; init; }
    public string? ScalabilityMode { get; init; }
    public bool? SpatialScalability { get; init; }
}

/// <summary>Media Capabilities <c>AudioConfiguration</c>. A null optional member was not specified.</summary>
public sealed record AudioConfiguration(string ContentType)
{
    public string? Channels { get; init; }

    /// <summary>Bits per second.</summary>
    public ulong? Bitrate { get; init; }

    /// <summary>Samples per second.</summary>
    public uint? Samplerate { get; init; }

    public bool? SpatialRendering { get; init; }
}

/// <summary>Media Capabilities <c>KeySystemTrackConfiguration</c>.</summary>
public sealed record KeySystemTrackConfiguration(string Robustness, string? EncryptionScheme);

/// <summary>Media Capabilities <c>MediaCapabilitiesKeySystemConfiguration</c>.</summary>
public sealed record MediaCapabilitiesKeySystemConfiguration(
    string KeySystem, string InitDataType, MediaKeysRequirement DistinctiveIdentifier, MediaKeysRequirement PersistentState)
{
    /// <summary>Null when not specified.</summary>
    public IReadOnlyList<string>? SessionTypes { get; init; }

    public KeySystemTrackConfiguration? Audio { get; init; }
    public KeySystemTrackConfiguration? Video { get; init; }
}

/// <summary>Media Capabilities <c>MediaDecodingConfiguration</c>.</summary>
public sealed record MediaDecodingConfiguration(MediaDecodingType Type)
{
    public AudioConfiguration? Audio { get; init; }
    public VideoConfiguration? Video { get; init; }
    public MediaCapabilitiesKeySystemConfiguration? KeySystemConfiguration { get; init; }
}

/// <summary>Media Capabilities <c>MediaEncodingConfiguration</c>.</summary>
public sealed record MediaEncodingConfiguration(MediaEncodingType Type)
{
    public AudioConfiguration? Audio { get; init; }
    public VideoConfiguration? Video { get; init; }
}

/// <summary>Media Capabilities <c>MediaCapabilitiesInfo</c>.</summary>
public readonly record struct MediaCapabilitiesInfo(bool Supported, bool Smooth, bool PowerEfficient);

/// <summary>Media Capabilities §2.5 <c>MediaCapabilities</c>: whether Starling can decode or
/// encode a described stream. Decoding support comes from <see cref="MediaFormats"/>, the
/// formats that the media element plays.</summary>
public sealed class MediaCapabilities
{
    private static readonly MediaCapabilitiesInfo Unsupported = new(false, false, false);

    // Containers that carry one of several codecs, so §2.3.3 requires a codecs parameter that
    // names one. RFC 2361 registers WAVE and AVI with a parameter for their many codecs.
    private static readonly FrozenSet<string> CodecContainers = FrozenSet.Create(StringComparer.Ordinal,
        "audio/webm", "video/webm", "audio/mp4", "video/mp4", "application/mp4", "audio/ogg", "video/ogg", "application/ogg",
        "audio/x-matroska", "video/x-matroska", "video/mp2t", "audio/3gpp", "video/3gpp", "audio/3gpp2", "video/3gpp2",
        "video/quicktime", "audio/wav", "audio/wave", "audio/x-wav", "audio/vnd.wave", "video/avi", "video/x-msvideo", "video/vnd.avi");

    // RFC 6381 and WebM codec names by their first dot-separated part, with the track kind each one carries.
    private static readonly FrozenDictionary<string, string> CodecKinds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["opus"] = "audio",
        ["vorbis"] = "audio",
        ["flac"] = "audio",
        ["mp3"] = "audio",
        ["mp4a"] = "audio",
        ["ac-3"] = "audio",
        ["ec-3"] = "audio",
        ["alac"] = "audio",
        ["speex"] = "audio",
        ["1"] = "audio",
        ["3"] = "audio",
        ["vp8"] = "video",
        ["vp9"] = "video",
        ["vp08"] = "video",
        ["vp09"] = "video",
        ["av01"] = "video",
        ["avc1"] = "video",
        ["avc3"] = "video",
        ["hev1"] = "video",
        ["hvc1"] = "video",
        ["dvh1"] = "video",
        ["dvhe"] = "video",
        ["theora"] = "video",
        ["mp4v"] = "video",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> CodecKindLookup =
        CodecKinds.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<char> TokenChars =
        SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    /// <summary>§2.1.1 "valid MediaDecodingConfiguration".</summary>
    public static bool IsValid(MediaDecodingConfiguration configuration)
    {
        bool color = configuration.Type is MediaDecodingType.File or MediaDecodingType.MediaSource;
        if (!IsValidMedia(configuration.Audio, configuration.Video, color, scalabilityMode: false, spatialScalability: true))
        {
            return false;
        }

        if (configuration.KeySystemConfiguration is not { } keySystem)
        {
            return true;
        }

        return color
            && (keySystem.Audio is null || configuration.Audio is not null)
            && (keySystem.Video is null || configuration.Video is not null);
    }

    /// <summary>§2.1.1 "valid MediaConfiguration" for encoding.</summary>
    public static bool IsValid(MediaEncodingConfiguration configuration) =>
        IsValidMedia(configuration.Audio, configuration.Video, color: false,
            scalabilityMode: configuration.Type == MediaEncodingType.Webrtc, spatialScalability: false);

    /// <summary>§2.3.2 "create a MediaCapabilitiesDecodingInfo" for a valid configuration.
    /// Starling supports no Key System, so a configuration with a key system configuration
    /// is unsupported and its <c>keySystemAccess</c> is null.</summary>
    public MediaCapabilitiesInfo DecodingInfo(MediaDecodingConfiguration configuration)
    {
        if (configuration.KeySystemConfiguration is not null)
        {
            return Unsupported;
        }

        if (configuration.Video is { } video && !CanDecode(video, configuration.Type))
        {
            return Unsupported;
        }

        if (configuration.Audio is { } audio && !CanDecode(audio.ContentType, "audio", configuration.Type))
        {
            return Unsupported;
        }

        // The decoders run on the CPU. Audio decodes far faster than real time; no
        // measurement shows that a video of the given size and rate decodes without drops.
        bool audioOnly = configuration.Video is null;
        return new MediaCapabilitiesInfo(true, audioOnly, audioOnly);
    }

    /// <summary>§2.3.1: the CPU JPEG encoder has no measured frame rate or power guarantee.</summary>
    public MediaCapabilitiesInfo EncodingInfo(MediaEncodingConfiguration configuration)
    {
        if (configuration.Type != MediaEncodingType.Record
            || (configuration.Audio is null && configuration.Video is null)
            || (configuration.Audio is { } audio && !MediaRecorderFormats.CanRecord(audio.ContentType, RecordingTracks.Audio))
            || (configuration.Video is { } video && !MediaRecorderFormats.CanRecord(video.ContentType, RecordingTracks.Video)))
        {
            return Unsupported;
        }

        bool audioOnly = configuration.Video is null;
        return new MediaCapabilitiesInfo(true, audioOnly, audioOnly);
    }

    private static bool IsValidMedia(AudioConfiguration? audio, VideoConfiguration? video, bool color, bool scalabilityMode, bool spatialScalability)
    {
        if (audio is null && video is null)
        {
            return false;
        }

        if (audio is not null && !IsValidMimeType(audio.ContentType, "audio"))
        {
            return false;
        }

        if (video is null)
        {
            return true;
        }

        // §2.1.4 "valid video configuration", with the applicability rules of each optional member.
        return video.Framerate > 0
            && (color || (video.HdrMetadataType is null && video.ColorGamut is null && video.TransferFunction is null))
            && (scalabilityMode || video.ScalabilityMode is null)
            && (spatialScalability || video.SpatialScalability is null)
            && IsValidMimeType(video.ContentType, "video");
    }

    // §2.1.4 and §2.1.8 parse the content type, then §2.3.3 "check MIME type validity".
    private static bool IsValidMimeType(string contentType, string media)
    {
        if (!IsValidMimeTypeString(contentType) || MimeTypeRecord.Parse(contentType) is not { } mimeType)
        {
            return false;
        }

        if (mimeType.Type != media && mimeType.Type != "application")
        {
            return false;
        }

        var parameters = mimeType.Parameters;
        if (!CodecContainers.Contains(mimeType.Essence))
        {
            return parameters.Count == 0;
        }

        if (parameters.Count != 1 || !parameters.TryGetValue("codecs", out var codecs) || codecs.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        // An application type names no track kind, so its codec must name the requested one.
        return mimeType.Type != "application" || CodecKind(codecs) == media;
    }

    // MIME Sniffing "valid MIME type string": type "/" subtype *(OWS ";" OWS name "=" value),
    // where the value is a token or a quoted string. Parsing alone also accepts "audio/mpeg;".
    internal static bool IsValidMimeTypeString(string text)
    {
        var rest = text.AsSpan();
        if (!SkipToken(ref rest) || !rest.StartsWith('/'))
        {
            return false;
        }

        rest = rest[1..];
        if (!SkipToken(ref rest))
        {
            return false;
        }

        while (!rest.IsEmpty)
        {
            rest = rest.TrimStart(" \t");
            if (!rest.StartsWith(';'))
            {
                return false;
            }

            rest = rest[1..].TrimStart(" \t");
            if (!SkipToken(ref rest) || !rest.StartsWith('='))
            {
                return false;
            }

            rest = rest[1..];
            if (!(rest.StartsWith('"') ? SkipQuotedString(ref rest) : SkipToken(ref rest)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SkipToken(ref ReadOnlySpan<char> rest)
    {
        int length = rest.IndexOfAnyExcept(TokenChars);
        length = length < 0 ? rest.Length : length;
        rest = rest[length..];
        return length > 0;
    }

    private static bool SkipQuotedString(ref ReadOnlySpan<char> rest)
    {
        for (int i = 1; i < rest.Length; i++)
        {
            char ch = rest[i];
            if (ch == '"')
            {
                rest = rest[(i + 1)..];
                return true;
            }

            if (ch == '\\')
            {
                i++;
                if (i == rest.Length || !IsQuotedPairChar(rest[i]))
                {
                    return false;
                }
            }
            else if (ch is not ('\t' or ' ' or '!' or (>= '#' and <= '[') or (>= ']' and <= '~') or (>= '\u0080' and <= '\u00ff')))
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsQuotedPairChar(char ch) => ch is '\t' or (>= ' ' and <= '~') or (>= '\u0080' and <= '\u00ff');

    private static string? CodecKind(string codec)
    {
        var name = codec.AsSpan().Trim(" \t");
        int dot = name.IndexOf('.');
        return CodecKindLookup.TryGetValue(dot < 0 ? name : name[..dot], out var kind) ? kind : null;
    }

    private static bool CanDecode(VideoConfiguration video, MediaDecodingType type) =>
        // CPU paint composites in sRGB and maps no HDR metadata, so wider gamuts and other transfer functions are unsupported.
        video.HdrMetadataType is null
        && video.ColorGamut is null or ColorGamut.Srgb
        && video.TransferFunction is null or TransferFunction.Srgb
        && CanDecode(video.ContentType, "video", type);

    // §2.3.4: a media source plays what MediaSource.isTypeSupported() accepts. WebRTC carries data only.
    private static bool CanDecode(string contentType, string media, MediaDecodingType type)
    {
        if (type == MediaDecodingType.MediaSource)
        {
            return media == "audio" && Dom.Media.MediaSource.IsTypeSupported(contentType);
        }

        if (type != MediaDecodingType.File)
        {
            return false;
        }

        var mimeType = MimeTypeRecord.Parse(contentType)!;
        if (mimeType.Parameters.TryGetValue("codecs", out var codec) && CodecKind(codec) is { } kind && kind != media)
        {
            return false;
        }

        return MediaFormats.CanPlayType(contentType).Length > 0;
    }
}
