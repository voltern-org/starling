// SPDX-License-Identifier: Apache-2.0
using Starling.Net;

namespace Starling.Js.Hosting;

public enum RecordingTracks
{
    Unknown,
    Audio,
    Video,
    AudioAndVideo,
}

/// <summary>
/// The recording formats of MediaStream Recording. Starling records one audio track as a 16-bit integer PCM WAVE
/// file, <c>audio/wav</c> with the <c>pcm</c> codec, and one video track, with up to one audio track, as Motion
/// JPEG and PCM in AVI, <c>video/x-msvideo</c> with the <c>mjpeg</c> and <c>pcm</c> codecs. It records no other
/// container or codec.
/// </summary>
public static class MediaRecorderFormats
{
    /// <summary>The type of a recording whose requested type named no codec.</summary>
    public const string WavPcm = "audio/wav;codecs=pcm";

    /// <summary>The type of a video recording whose requested type named no codec.</summary>
    public const string AviMotionJpeg = "video/x-msvideo;codecs=mjpeg";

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

        if (!MediaCapabilities.IsValidMimeTypeString(type) || MimeTypeRecord.Parse(type) is not { } mimeType
            || mimeType.Essence is not ("audio/wav" or "video/x-msvideo"))
        {
            return false;
        }

        if (!mimeType.Parameters.TryGetValue("codecs", out var codecs))
        {
            return true;
        }

        // Motion JPEG is not synchronously exposed, so an AVI type that names it defers to start().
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

    /// <summary>An empty type selects the default format. A codec may only constrain a track that is present.</summary>
    public static bool CanRecord(string type, RecordingTracks tracks)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (tracks == RecordingTracks.Unknown)
        {
            return false;
        }

        var video = tracks is RecordingTracks.Video or RecordingTracks.AudioAndVideo;
        if (type.Length == 0)
        {
            return true;
        }

        if (!MediaCapabilities.IsValidMimeTypeString(type) || MimeTypeRecord.Parse(type) is not { } mimeType
            || mimeType.Essence != (video ? "video/x-msvideo" : "audio/wav"))
        {
            return false;
        }

        if (!mimeType.Parameters.TryGetValue("codecs", out var codecs))
        {
            return true;
        }

        var videoCodecs = 0;
        var audioCodecs = 0;
        foreach (var codec in codecs.Split(','))
        {
            switch (codec.Trim().Split('.')[0].ToLowerInvariant())
            {
                case "mjpeg" or "mjpg" when video:
                    videoCodecs++;
                    break;
                case "pcm" or "1" when tracks is RecordingTracks.Audio or RecordingTracks.AudioAndVideo:
                    audioCodecs++;
                    break;
                default:
                    return false;
            }
        }

        return videoCodecs <= 1 && audioCodecs <= 1 && (video || audioCodecs == 1);
    }

    /// <summary>§2.3 <c>start()</c> step 15.3.2: the requested type, or <paramref name="recorded"/>, the type
    /// of the recording, when it names no codec.</summary>
    public static string Extend(string type, string recorded) =>
        type.Length == 0 || MimeTypeRecord.Parse(type) is not { } mimeType || !mimeType.Parameters.ContainsKey("codecs")
            ? recorded
            : type;
}
