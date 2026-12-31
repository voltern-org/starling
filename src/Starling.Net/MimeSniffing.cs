// SPDX-License-Identifier: Apache-2.0
namespace Starling.Net;

/// <summary>
/// The MIME Sniffing Standard's computed MIME type of a resource that a
/// navigation loads (§7 "determining the computed MIME type of a resource"),
/// and the MIME type groups the HTML loading algorithm dispatches on.
/// </summary>
public static class MimeSniffing
{
    // §5.2 "reading the resource header": at most 1445 bytes take part.
    private const int ResourceHeaderLength = 1445;

    private static readonly byte[][] HtmlPatterns =
    [
        "<!DOCTYPE HTML"u8.ToArray(), "<HTML"u8.ToArray(), "<HEAD"u8.ToArray(), "<SCRIPT"u8.ToArray(), "<IFRAME"u8.ToArray(),
        "<H1"u8.ToArray(), "<DIV"u8.ToArray(), "<FONT"u8.ToArray(), "<TABLE"u8.ToArray(), "<A"u8.ToArray(), "<STYLE"u8.ToArray(),
        "<TITLE"u8.ToArray(), "<B"u8.ToArray(), "<BODY"u8.ToArray(), "<BR"u8.ToArray(), "<P"u8.ToArray(),
    ];

    /// <summary>§7.1 for a resource in a browsing context.</summary>
    /// <param name="contentType">The raw <c>Content-Type</c> value, or null when the response has none.</param>
    /// <param name="noSniff">True when the response carries <c>X-Content-Type-Options: nosniff</c>.</param>
    /// <param name="body">The response body. Only its first 1445 bytes are read.</param>
    public static MimeTypeRecord ComputedType(string? contentType, bool noSniff, ReadOnlySpan<byte> body)
    {
        var header = body[..Math.Min(body.Length, ResourceHeaderLength)];
        var supplied = contentType is null ? null : MimeTypeRecord.Parse(contentType);
        if (supplied is null || supplied.Essence is "unknown/unknown" or "application/unknown" or "*/*")
        {
            return IdentifyUnknown(header, sniffScriptable: !noSniff);
        }

        if (noSniff)
        {
            return supplied;
        }

        // §7.1 step 3: servers that label every file text/plain send exactly these values.
        if (NeedsBinaryCheck(contentType))
        {
            return HasTextBom(header) || !IsBinary(header) ? supplied : Parse("application/octet-stream");
        }

        if (supplied.Type == "image" && IdentifyImage(header) is { } image)
        {
            return image;
        }

        if (IsSupportedMedia(supplied) && IdentifyAudioOrVideo(header) is { } media)
        {
            return media;
        }

        return supplied;
    }

    internal static bool NeedsBinaryCheck(string? contentType) =>
        contentType is "text/plain" or "text/plain; charset=ISO-8859-1" or "text/plain; charset=iso-8859-1" or "text/plain; charset=UTF-8";

    /// <summary>The audio and video types a navigation shows as a media document: the containers that
    /// Chrome and Firefox both play. Other audio and video types download.</summary>
    public static bool IsSupportedMedia(MimeTypeRecord type) => type.Essence is
        "audio/aac" or "audio/flac" or "audio/mp3" or "audio/mp4" or "audio/mpeg" or "audio/ogg" or "audio/wav" or "audio/wave"
        or "audio/webm" or "audio/x-wav" or "video/mp4" or "video/ogg" or "video/webm" or "application/ogg";

    /// <summary>§4.6 "HTML MIME type".</summary>
    public static bool IsHtml(MimeTypeRecord type) => type.Essence == "text/html";

    /// <summary>§4.6 "XML MIME type": a <c>+xml</c> subtype, <c>text/xml</c> or <c>application/xml</c>.</summary>
    public static bool IsXml(MimeTypeRecord type) =>
        type.Subtype.EndsWith("+xml", StringComparison.Ordinal) || type.Essence is "text/xml" or "application/xml";

    /// <summary>§4.6 "JavaScript MIME type".</summary>
    public static bool IsJavaScript(MimeTypeRecord type) => type.Essence is
        "application/ecmascript" or "application/javascript" or "application/x-ecmascript" or "application/x-javascript"
        or "text/ecmascript" or "text/javascript" or "text/javascript1.0" or "text/javascript1.1" or "text/javascript1.2"
        or "text/javascript1.3" or "text/javascript1.4" or "text/javascript1.5" or "text/jscript" or "text/livescript"
        or "text/x-ecmascript" or "text/x-javascript";

    /// <summary>§4.6 "JSON MIME type": a <c>+json</c> subtype, <c>application/json</c> or <c>text/json</c>.</summary>
    public static bool IsJson(MimeTypeRecord type) =>
        type.Subtype.EndsWith("+json", StringComparison.Ordinal) || type.Essence is "application/json" or "text/json";

    /// <summary>MIME Sniffing §4.6, minimize a supported MIME type.</summary>
    public static string Minimize(MimeTypeRecord type)
    {
        var essence = type.Essence;
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HtmlResourceType(essence, mode: 1) is { } group)
        {
            return group switch
            {
                1 => "text/javascript",
                2 => "application/json",
                3 or 5 => essence,
                4 => "application/xml",
                6 when essence != "image/avif" || Starling.Codecs.ImageDecodeSupport.CanDecode(essence) => essence,
                _ => string.Empty,
            };
        }
#endif
        return IsJavaScript(type) ? "text/javascript"
            : IsJson(type) ? "application/json"
            : essence == "image/svg+xml" ? essence
            : IsXml(type) ? "application/xml"
            : IsSupportedMedia(type) || Starling.Codecs.ImageDecodeSupport.CanDecode(essence)
                || essence is "text/html" or "text/plain" or "text/css" or "text/vtt"
                or "font/woff" or "font/woff2" or "font/otf"
                or "font/ttf" or "application/wasm" ? essence : string.Empty;
    }

    // §7.1 "rules for identifying an unknown MIME type".
    private static MimeTypeRecord IdentifyUnknown(ReadOnlySpan<byte> header, bool sniffScriptable)
    {
        if (sniffScriptable)
        {
            var start = SkipWhitespace(header);
            foreach (var pattern in HtmlPatterns)
            {
                if (MatchesTag(header[start..], pattern))
                {
                    return Parse("text/html");
                }
            }

            // The comment pattern takes no tag-terminating byte.
            if (header[start..].StartsWith("<!--"u8))
            {
                return Parse("text/html");
            }

            if (header[start..].StartsWith("<?xml"u8))
            {
                return Parse("text/xml");
            }

            if (header.StartsWith("%PDF-"u8))
            {
                return Parse("application/pdf");
            }
        }

        if (header.StartsWith("%!PS-Adobe-"u8))
        {
            return Parse("application/postscript");
        }

        if (HasTextBom(header))
        {
            return Parse("text/plain");
        }

        if (IdentifyImage(header) is { } image)
        {
            return image;
        }

        if (IdentifyAudioOrVideo(header) is { } media)
        {
            return media;
        }

        if (header is [0x1F, 0x8B, 0x08, ..])
        {
            return Parse("application/x-gzip");
        }

        if (header.StartsWith("PK\u0003\u0004"u8))
        {
            return Parse("application/zip");
        }

        if (header.StartsWith("Rar!\u001A\u0007\u0000"u8))
        {
            return Parse("application/x-rar-compressed");
        }

        return IsBinary(header) ? Parse("application/octet-stream") : Parse("text/plain");
    }

    // §6.1 "matching an image type pattern".
    private static MimeTypeRecord? IdentifyImage(ReadOnlySpan<byte> header)
    {
        string? essence = header switch
        {
            [0x00, 0x00, 0x01, 0x00, ..] => "image/x-icon",
            [0x00, 0x00, 0x02, 0x00, ..] => "image/x-icon",
            [(byte)'B', (byte)'M', ..] => "image/bmp",
            [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
            [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",
            _ when header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8) => "image/gif",
            _ when header.Length >= 14 && header.StartsWith("RIFF"u8) && header[8..14].SequenceEqual("WEBPVP"u8) => "image/webp",
            _ => null,
        };
        return essence is null ? null : Parse(essence);
    }

    // §6.2 "matching an audio or video type pattern".
    private static MimeTypeRecord? IdentifyAudioOrVideo(ReadOnlySpan<byte> header)
    {
        string? essence = header switch
        {
            _ when MatchesMasked(header, "FORM\0\0\0\0AIFF"u8, 0x0F0F) => "audio/aiff",
            _ when header.StartsWith("ID3"u8) => "audio/mpeg",
            _ when header.StartsWith("OggS\0"u8) => "application/ogg",
            _ when header.StartsWith("MThd\0\0\0\u0006"u8) => "audio/midi",
            _ when MatchesMasked(header, "RIFF\0\0\0\0AVI "u8, 0x0F0F) => "video/avi",
            _ when MatchesMasked(header, "RIFF\0\0\0\0WAVE"u8, 0x0F0F) => "audio/wave",
            _ when IsMp4(header) => "video/mp4",
            _ when IsWebM(header) => "video/webm",
            _ when IsMp3WithoutId3(header) => "audio/mpeg",
            _ => null,
        };
        return essence is null ? null : Parse(essence);
    }

    // The table rows compare 12 bytes and ignore bytes 4 to 7, the chunk size. Bit i of
    // significant marks byte i of the pattern as compared.
    private static bool MatchesMasked(ReadOnlySpan<byte> header, ReadOnlySpan<byte> pattern, int significant)
    {
        if (header.Length < pattern.Length)
        {
            return false;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            if ((significant & (1 << i)) != 0 && header[i] != pattern[i])
            {
                return false;
            }
        }

        return true;
    }

    // §6.2.1 "signature for MP4".
    private static bool IsMp4(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
        {
            return false;
        }

        var boxSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
        if (header.Length < boxSize || boxSize % 4 != 0 || !header[4..8].SequenceEqual("ftyp"u8))
        {
            return false;
        }

        if (header[8..11].SequenceEqual("mp4"u8))
        {
            return true;
        }

        // The compatible brands follow the major brand and its version.
        for (var read = 16; read + 3 <= boxSize; read += 4)
        {
            if (header.Slice(read, 3).SequenceEqual("mp4"u8))
            {
                return true;
            }
        }

        return false;
    }

    // §6.2.2 "signature for WebM": an EBML header whose DocType element (0x42 0x82) says "webm".
    private static bool IsWebM(ReadOnlySpan<byte> header)
    {
        if (!header.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
        {
            return false;
        }

        for (var iter = 4; iter < header.Length && iter < 38; iter++)
        {
            if (header[iter] != 0x42 || iter + 1 >= header.Length || header[iter + 1] != 0x82)
            {
                continue;
            }

            var at = iter + 2;
            if (at >= header.Length)
            {
                return false;
            }

            at += VintLength(header[at]);
            if (at >= header.Length - 4)
            {
                return false;
            }

            // "Matching a padded sequence": zero bytes may precede the pattern.
            while (at < header.Length && header[at] == 0)
            {
                at++;
            }

            if (header[at..].StartsWith("webm"u8))
            {
                return true;
            }
        }

        return false;
    }

    // §6.2.2 "parse a vint": the count of leading zero bits, plus one, gives the length.
    private static int VintLength(byte first)
    {
        var length = 1;
        for (var mask = 0x80; length < 8 && (first & mask) == 0; mask >>= 1)
        {
            length++;
        }

        return length;
    }

    // §6.2.3 "signature for MP3 without ID3": a Layer III frame header, and another one
    // where the frame size says the next frame starts.
    private static bool IsMp3WithoutId3(ReadOnlySpan<byte> header)
    {
        if (!MatchesMp3Header(header, 0))
        {
            return false;
        }

        var frameSize = Mp3FrameSize(header);
        return frameSize >= 4 && frameSize <= header.Length && MatchesMp3Header(header, frameSize);
    }

    // §6.2.3 "match an mp3 header".
    private static bool MatchesMp3Header(ReadOnlySpan<byte> header, int s)
    {
        if (header.Length - s < 4 || header[s] != 0xFF || (header[s + 1] & 0xE0) != 0xE0)
        {
            return false;
        }

        var layer = (header[s + 1] & 0x06) >> 1;
        var bitRate = (header[s + 2] & 0xF0) >> 4;
        var sampleRate = (header[s + 2] & 0x0C) >> 2;
        return layer != 0 && bitRate != 15 && sampleRate != 3 && 4 - layer == 3;
    }

    private static readonly int[] Mpeg1Layer3Rates = [0, 32000, 40000, 48000, 56000, 64000, 80000, 96000, 112000, 128000, 160000, 192000, 224000, 256000, 320000];
    private static readonly int[] Mpeg2Layer3Rates = [0, 8000, 16000, 24000, 32000, 40000, 48000, 56000, 64000, 80000, 96000, 112000, 128000, 144000, 160000];
    private static readonly int[] Mp3SampleRates = [44100, 48000, 32000];

    // §6.2.3 "parse an mp3 frame" and "compute an mp3 frame size". The standard's text pairs
    // the bit rate tables and the scale with the version bits the other way round. This follows
    // the MPEG audio header: version 3 is MPEG-1, which has the higher rates and 144 samples per byte.
    private static int Mp3FrameSize(ReadOnlySpan<byte> header)
    {
        var version = (header[1] & 0x18) >> 3;
        var mpeg1 = version == 3;
        var bitRate = (mpeg1 ? Mpeg1Layer3Rates : Mpeg2Layer3Rates)[(header[2] & 0xF0) >> 4];
        var sampleRate = Mp3SampleRates[(header[2] & 0x0C) >> 2] / version switch
        {
            2 => 2,
            0 => 4,
            _ => 1,
        };
        var pad = (header[2] & 0x02) >> 1;
        return (bitRate * (mpeg1 ? 144 : 72) / sampleRate) + pad;
    }

    // §7.2 "distinguishing if a resource is text or binary", steps 2 and 3.
    private static bool HasTextBom(ReadOnlySpan<byte> header) =>
        header is [0xFE, 0xFF, ..] or [0xFF, 0xFE, ..] or [0xEF, 0xBB, 0xBF, ..];

    // §7.2 "binary data byte".
    private static bool IsBinary(ReadOnlySpan<byte> header)
    {
        foreach (var b in header)
        {
            if (b is <= 0x08 or 0x0B or (>= 0x0E and <= 0x1A) or (>= 0x1C and <= 0x1F))
            {
                return true;
            }
        }

        return false;
    }

    private static int SkipWhitespace(ReadOnlySpan<byte> header)
    {
        var i = 0;
        while (i < header.Length && header[i] is 0x09 or 0x0A or 0x0C or 0x0D or 0x20)
        {
            i++;
        }

        return i;
    }

    // The HTML patterns match ASCII case-insensitively and end at a tag-terminating byte.
    private static bool MatchesTag(ReadOnlySpan<byte> data, ReadOnlySpan<byte> pattern)
    {
        if (data.Length <= pattern.Length)
        {
            return false;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            var b = data[i];
            if (b is >= (byte)'a' and <= (byte)'z')
            {
                b -= 0x20;
            }

            if (b != pattern[i])
            {
                return false;
            }
        }

        return data[pattern.Length] is 0x20 or 0x3E;
    }

    private static MimeTypeRecord Parse(string essence) =>
        MimeTypeRecord.Parse(essence) ?? throw new InvalidOperationException($"'{essence}' is not a MIME type.");
}
