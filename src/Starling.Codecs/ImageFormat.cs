using System.Buffers.Binary;

namespace Starling.Codecs;

/// <summary>The image container formats Starling recognises.</summary>
internal enum ImageFormat
{
    Unknown = 0,
    Png,
    Jpeg,
    Webp,
    Gif,
    Bmp,
    /// <summary>
    /// Scalable Vector Graphics — an XML document, not a raster container.
    /// Detected from a text prefix (see <see cref="ImageFormatSniffer"/>) rather
    /// than magic bytes. The OS-native backends cannot decode it; the engine
    /// routes SVG to the pure-managed rasterizer in <c>Starling.Paint</c>.
    /// </summary>
    Svg,
    /// <summary>A Windows icon or cursor (ICO or CUR) directory.</summary>
    Ico,
    /// <summary>AV1 Image File Format: an ISO base media file whose file type
    /// box names the <c>avif</c> or <c>avis</c> brand.</summary>
    Avif,
}

/// <summary>
/// Classifies an encoded image by its content, never by its URL or declared
/// type. [Spec] MIME Sniffing §6.1 "matching an image type pattern" gives the
/// raster signatures. The specification has no AVIF row, so AVIF follows the
/// ISO base media file type box rule of §6.2.1 with the AVIF brands.
/// </summary>
public static class ImageFormatSniffer
{
    /// <summary>
    /// Inspect the header of <paramref name="bytes"/> and return the detected
    /// <see cref="ImageFormat"/>, or <see cref="ImageFormat.Unknown"/> if no
    /// signature matches.
    /// </summary>
    internal static ImageFormat Detect(ReadOnlySpan<byte> bytes)
    {
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ImageFormat.Png;
        }

        // JPEG: FF D8 FF
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ImageFormat.Jpeg;
        }

        // WebP: "RIFF" .... "WEBPVP"
        if (bytes.Length >= 14 &&
            bytes[..4].SequenceEqual("RIFF"u8) &&
            bytes[8..14].SequenceEqual("WEBPVP"u8))
        {
            return ImageFormat.Webp;
        }

        // ICO and CUR: 00 00 01 00 and 00 00 02 00.
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] is 1 or 2 && bytes[3] == 0)
        {
            return ImageFormat.Ico;
        }

        if (HasAvifBrand(bytes))
        {
            return ImageFormat.Avif;
        }

        // GIF: "GIF87a" / "GIF89a"
        if (bytes.Length >= 6 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
            bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
        {
            return ImageFormat.Gif;
        }

        // BMP: "BM"
        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            return ImageFormat.Bmp;
        }

        // SVG: an XML document. Checked last because — unlike the raster
        // formats above — it has no single magic number; it is text that, after
        // an optional UTF-8 BOM and leading whitespace, opens with "<?xml",
        // "<svg", or "<!DOCTYPE svg" (case-insensitive on the element name).
        if (LooksLikeSvg(bytes))
        {
            return ImageFormat.Svg;
        }

        return ImageFormat.Unknown;
    }

    /// <summary>
    /// True when the content prefix identifies an SVG document.
    /// </summary>
    public static bool LooksLikeSvg(ReadOnlySpan<byte> bytes)
    {
        // Skip a UTF-8 BOM (EF BB BF) if present.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        // Skip ASCII leading whitespace (space, tab, CR, LF, FF).
        int i = 0;
        while (i < bytes.Length &&
               (bytes[i] == (byte)' ' || bytes[i] == (byte)'\t' ||
                bytes[i] == (byte)'\r' || bytes[i] == (byte)'\n' || bytes[i] == 0x0C))
        {
            i++;
        }
        var rest = bytes[i..];
        if (rest.IsEmpty || rest[0] != (byte)'<')
        {
            return false;
        }

        // Decode an ASCII prefix for the prologue/root-element check. SVG markup
        // is ASCII at the top regardless of the declared encoding, so a bounded
        // prefix is enough and never throws on multi-byte tails. The window must
        // be large enough to clear an XML declaration *and* a leading generator
        // comment before the root element — Adobe Illustrator emits
        // "<?xml …?>\r\n<!-- Generator: Adobe Illustrator …, SVG Export … -->"
        // which pushes "<svg" well past 100 bytes. 1 KiB covers real-world
        // generator preambles with margin.
        Span<char> prefix = stackalloc char[1024];
        int n = 0;
        for (int j = 0; j < rest.Length && n < prefix.Length; j++)
        {
            byte b = rest[j];
            prefix[n++] = b < 0x80 ? (char)b : '?';
        }
        var head = prefix[..n];

        // "<?xml" prologue — accept only if the document is plausibly SVG.
        if (StartsWith(head, "<?xml"))
        {
            return ContainsSvgRoot(head);
        }

        // "<!DOCTYPE svg" or "<!doctype svg".
        if (StartsWith(head, "<!DOCTYPE") || StartsWith(head, "<!doctype"))
        {
            return ContainsToken(head, "svg");
        }

        // "<svg" possibly followed by whitespace or '>' or ':' (namespaced).
        if (StartsWith(head, "<svg"))
        {
            char after = head.Length > 4 ? head[4] : '>';
            return after is ' ' or '\t' or '\r' or '\n' or '>' or '/' or ':';
        }

        // A leading comment ("<!--") before <svg> is common (Illustrator emits
        // a generator comment). If the prefix is just a comment opener, accept
        // when "svg" appears nearby.
        if (StartsWith(head, "<!--"))
        {
            return ContainsToken(head, "svg");
        }

        return false;
    }

    /// <summary>The file type box test of MIME Sniffing §6.2.1 with the AVIF
    /// image brand <c>avif</c> and sequence brand <c>avis</c> in place of
    /// <c>mp4</c>. HEIF files with only HEVC brands do not match.</summary>
    private static bool HasAvifBrand(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12)
        {
            return false;
        }

        var boxSize = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (boxSize < 16 || bytes.Length < boxSize || boxSize % 4 != 0 || !bytes[4..8].SequenceEqual("ftyp"u8))
        {
            return false;
        }

        if (IsAvifBrand(bytes[8..12]))
        {
            return true;
        }

        for (var at = 16; at + 4 <= boxSize; at += 4)
        {
            if (IsAvifBrand(bytes.Slice(at, 4)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAvifBrand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8);

    private static bool ContainsSvgRoot(ReadOnlySpan<char> head)
        // After an XML prologue the root may not fit in the prefix window; the
        // common case (xml decl then "<svg" on the same/next line) does. Accept
        // when "<svg" or "svg" appears in the window; the prologue itself is a
        // strong signal that this is XML, and the managed decoder fails soft if
        // it turns out not to be SVG.
        => ContainsToken(head, "<svg") || ContainsToken(head, "svg");

    private static bool StartsWith(ReadOnlySpan<char> span, string value)
        => span.StartsWith(value.AsSpan(), StringComparison.Ordinal);

    private static bool ContainsToken(ReadOnlySpan<char> span, string token)
        => span.ToString().Contains(token, StringComparison.OrdinalIgnoreCase);
}
