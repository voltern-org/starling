// SPDX-License-Identifier: Apache-2.0
using Starling.Net;

namespace Starling.Js.Hosting;

/// <summary>
/// The recording formats of MediaStream Recording. Starling records one audio track as a 16-bit integer PCM WAVE
/// file, <c>audio/wav</c> with the <c>pcm</c> codec. It records no video and no other container or codec.
/// </summary>
public static class MediaRecorderFormats
{
    /// <summary>The type of a recording whose requested type named no codec.</summary>
    public const string WavPcm = "audio/wav;codecs=pcm";

    // MediaStream Recording §2.3 "list of synchronously exposed codec identifiers".
    private static readonly string[] SynchronouslyExposed = ["vp8", "vp9", "h264", "avc1", "av1", "av01", "hvc1", "hev1", "avc3", "opus", "pcm"];

    /// <summary>MediaStream Recording §2.3 "is type supported". A codec that is not synchronously exposed gives
    /// <paramref name="deferNewerCodecsCheck"/>, so the constructor accepts it and <c>start()</c> reports it.</summary>
    public static bool IsTypeSupported(string type, bool deferNewerCodecsCheck)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Length == 0)
        {
            return true;
        }

        if (!MediaCapabilities.IsValidMimeTypeString(type) || MimeTypeRecord.Parse(type) is not { } mimeType || mimeType.Essence != "audio/wav")
        {
            return false;
        }

        if (!mimeType.Parameters.TryGetValue("codecs", out var codecs))
        {
            return true;
        }

        var deferred = false;
        var audioCodecs = 0;
        foreach (var codec in codecs.Split(','))
        {
            var identifier = codec.Split('.')[0].ToLowerInvariant();
            if (!SynchronouslyExposed.Contains(identifier))
            {
                deferred = true;
            }
            else if (identifier != "pcm" || ++audioCodecs > 1)
            {
                return false;
            }
        }

        return !deferred || deferNewerCodecsCheck;
    }

    /// <summary>True when Starling records the type: an empty type, or <c>audio/wav</c> with no codec, with
    /// <c>pcm</c> or with the RFC 2361 integer PCM format tag <c>1</c>, which Media Capabilities uses.</summary>
    public static bool CanRecord(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Length == 0)
        {
            return true;
        }

        if (!MediaCapabilities.IsValidMimeTypeString(type) || MimeTypeRecord.Parse(type) is not { } mimeType || mimeType.Essence != "audio/wav")
        {
            return false;
        }

        return !mimeType.Parameters.TryGetValue("codecs", out var codecs)
            || codecs.Split('.')[0].ToLowerInvariant() is "pcm" or "1";
    }

    /// <summary>§2.3 <c>start()</c> step 15.3.2: the requested type, with the WAVE container and the <c>pcm</c> codec
    /// when it names none.</summary>
    public static string Extend(string type) =>
        type.Length == 0 || MimeTypeRecord.Parse(type) is not { } mimeType || !mimeType.Parameters.ContainsKey("codecs")
            ? WavPcm
            : type;
}
