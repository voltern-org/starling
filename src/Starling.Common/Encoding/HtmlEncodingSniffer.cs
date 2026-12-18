// SPDX-License-Identifier: Apache-2.0
using System.Text.RegularExpressions;

namespace Starling.Common.Encoding;

/// <summary>An HTML byte stream decoded to text.</summary>
/// <param name="Text">The decoded characters, without a byte order mark.</param>
/// <param name="EncodingName">The Encoding Standard name of the document's encoding.</param>
public sealed record DecodedHtml(string Text, string EncodingName);

/// <summary>
/// HTML "determining the character encoding" for a fetched document:
/// byte order mark, then the transport <c>Content-Type</c> charset, then a
/// <c>&lt;meta&gt;</c> prescan of the first bytes, then a same-origin parent's encoding, else UTF-8.
/// See <see href="https://html.spec.whatwg.org/multipage/parsing.html#determining-the-character-encoding"/>.
/// </summary>
public static partial class HtmlEncodingSniffer
{
    public const int PrescanLength = 1024 * 4;

    static HtmlEncodingSniffer()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    /// <summary>Decodes <paramref name="body"/> with the encoding the sniffing
    /// algorithm selects. <paramref name="contentType"/> may be null when the
    /// transport carries no type, as for a local file. <paramref name="parentEncoding"/> is the
    /// encoding a nested document inherits, or null; see <see cref="InheritedEncoding"/>.</summary>
    public static DecodedHtml Decode(string? contentType, ReadOnlySpan<byte> body, string? parentEncoding = null)
    {
        if (SniffBom(body) is { } bom)
        {
            return new DecodedHtml(DecoderFor(bom.Name).GetString(body[bom.Length..]), bom.Name);
        }

        var name = DetermineEncodingName(contentType, body, parentEncoding);

        return DecodeBody(body, name);
    }

    /// <summary>Decodes a text or XML document: byte order mark, then the
    /// transport charset, else UTF-8. Unlike <see cref="Decode"/>, the body's
    /// markup does not choose the encoding.</summary>
    public static DecodedHtml DecodeText(string? contentType, ReadOnlySpan<byte> body)
    {
        if (SniffBom(body) is { } bom)
        {
            return new DecodedHtml(DecoderFor(bom.Name).GetString(body[bom.Length..]), bom.Name);
        }

        var name = TransportEncoding(contentType) is { } transport
            ? transport
            : WhatwgEncodingLabels.Canonical.Utf8;
        return DecodeBody(body, name);
    }

    /// <summary>[Encoding] "decode": a byte order mark selects its encoding, else
    /// <paramref name="encodingName"/> decodes the bytes.</summary>
    public static DecodedHtml DecodeWith(string encodingName, ReadOnlySpan<byte> body)
    {
        if (SniffBom(body) is { } bom)
        {
            return new DecodedHtml(DecoderFor(bom.Name).GetString(body[bom.Length..]), bom.Name);
        }

        return DecodeBody(body, encodingName);
    }

    /// <summary>Decodes an XML document as RFC 7303 §3 and XML 1.0 Appendix F order it: the byte order
    /// mark, then the transport charset, then the bytes of a BOM-less UTF-16 <c>&lt;?xml</c>, then the
    /// <c>encoding</c> of the XML declaration, else UTF-8.</summary>
    /// <param name="contentType">The transport <c>Content-Type</c>, whose charset counts, or null.</param>
    /// <param name="body">The document bytes.</param>
    public static DecodedHtml DecodeXml(string? contentType, ReadOnlySpan<byte> body)
    {
        if (SniffBom(body) is { } bom)
        {
            return new DecodedHtml(DecoderFor(bom.Name).GetString(body[bom.Length..]), bom.Name);
        }

        var name = TransportEncoding(contentType) is { } transport
            ? transport
            : body switch
            {
                [0x3C, 0x00, 0x3F, 0x00, ..] => WhatwgEncodingLabels.Canonical.Utf16Le,
                [0x00, 0x3C, 0x00, 0x3F, ..] => WhatwgEncodingLabels.Canonical.Utf16Be,
                _ => XmlDeclarationEncoding(body) ?? WhatwgEncodingLabels.Canonical.Utf8,
            };
        return DecodeBody(body, name);
    }

    private static DecodedHtml DecodeBody(ReadOnlySpan<byte> body, string name)
    {
        if (name == WhatwgEncodingLabels.Canonical.Replacement)
        {
            return new DecodedHtml(body.IsEmpty ? "" : "\uFFFD", name);
        }

        return new DecodedHtml(LegacyDecoder.Create(name)?.Read(body, final: true) ?? DecoderFor(name).GetString(body), name);
    }

    // XML 1.0 §4.3.3: the EncodingDecl of an XML declaration at the very start. Bytes readable as ASCII
    // cannot be UTF-16, so a UTF-16 label there means UTF-8, as the HTML prescan rules it.
    private static string? XmlDeclarationEncoding(ReadOnlySpan<byte> body)
    {
        if (!body.StartsWith("<?xml"u8))
        {
            return null;
        }

        var end = body.IndexOf("?>"u8);
        var declaration = System.Text.Encoding.Latin1.GetString(end < 0 ? body[..Math.Min(body.Length, 1024)] : body[..end]);
        var match = XmlEncodingDeclRegex().Match(declaration);
        if (!match.Success || WhatwgEncodingLabels.TryGetCanonicalName(match.Groups["label"].ValueSpan) is not { } name)
        {
            return null;
        }

        return name is WhatwgEncodingLabels.Canonical.Utf16Le or WhatwgEncodingLabels.Canonical.Utf16Be
            ? WhatwgEncodingLabels.Canonical.Utf8
            : name;
    }

    /// <summary>Returns the Encoding Standard name the sniffing algorithm selects.</summary>
    public static string DetermineEncodingName(string? contentType, ReadOnlySpan<byte> body, string? parentEncoding = null)
    {
        if (SniffBom(body) is { } bom)
        {
            return bom.Name;
        }

        if (TransportEncoding(contentType) is { } transport)
        {
            return transport;
        }

        if (PrescanMeta(body) is { } declared)
        {
            return declared;
        }

        return parentEncoding ?? WhatwgEncodingLabels.Canonical.Utf8;
    }

    /// <summary>HTML "determining the character encoding" step 8: the encoding a document in a
    /// navigable inherits from its same-origin container document, or null. UTF-16 is not inherited.</summary>
    public static string? InheritedEncoding(string containerEncoding, bool sameOrigin) =>
        sameOrigin && containerEncoding is not (WhatwgEncodingLabels.Canonical.Utf16Le or WhatwgEncodingLabels.Canonical.Utf16Be)
            ? containerEncoding
            : null;

    /// <summary>Returns a decoder for an Encoding Standard name. Names that .NET
    /// cannot decode, and the replacement encoding, fall back to UTF-8.</summary>
    public static System.Text.Encoding DecoderFor(string encodingName) => encodingName switch
    {
        WhatwgEncodingLabels.Canonical.Utf8 => System.Text.Encoding.UTF8,
        WhatwgEncodingLabels.Canonical.Utf16Le => System.Text.Encoding.Unicode,
        WhatwgEncodingLabels.Canonical.Utf16Be => System.Text.Encoding.BigEndianUnicode,
        WhatwgEncodingLabels.Canonical.Replacement => System.Text.Encoding.UTF8,
        _ => TryGetEncoding(encodingName) ?? System.Text.Encoding.UTF8,
    };

    public static (string Name, int Length)? SniffBom(ReadOnlySpan<byte> body) => body switch
    {
        [0xEF, 0xBB, 0xBF, ..] => (WhatwgEncodingLabels.Canonical.Utf8, 3),
        [0xFE, 0xFF, ..] => (WhatwgEncodingLabels.Canonical.Utf16Be, 2),
        [0xFF, 0xFE, ..] => (WhatwgEncodingLabels.Canonical.Utf16Le, 2),
        _ => null,
    };

    private static System.Text.Encoding? TryGetEncoding(string name)
    {
        try
        {
            return System.Text.Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static string? TransportEncoding(string? contentType)
    {
        var header = contentType.AsSpan();
        foreach (Range range in header.Split(';'))
        {
            var part = header[range].Trim();
            const string prefix = "charset=";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return WhatwgEncodingLabels.TryGetCanonicalName(part[prefix.Length..].Trim().Trim("\"'"));
            }
        }

        return null;
    }

    /// <summary>Returns the encoding declared in the initial HTML bytes, or null if none was found.</summary>
    public static string? PrescanMeta(ReadOnlySpan<byte> body)
    {
        var bytes = body[..Math.Min(body.Length, PrescanLength)];
        while (true)
        {
            int start = bytes.IndexOf((byte)'<');
            if (start < 0 || bytes.Length - start < 5)
            {
                return null;
            }

            bytes = bytes[start..];
            if (System.Text.Ascii.EqualsIgnoreCase(bytes[..5], "<meta"u8))
            {
                break;
            }

            bytes = bytes[1..];
        }

        var prefix = System.Text.Encoding.Latin1.GetString(bytes);
        var name = MetaLabel(MetaCharsetRegex().Match(prefix)) ?? MetaLabel(MetaPragmaRegex().Match(prefix));

        // HTML prescan: a UTF-16 declaration cannot be true of bytes that were
        // readable as ASCII, so it means UTF-8.
        return name is WhatwgEncodingLabels.Canonical.Utf16Le or WhatwgEncodingLabels.Canonical.Utf16Be
            ? WhatwgEncodingLabels.Canonical.Utf8
            : name;
    }

    private static string? MetaLabel(Match match)
    {
        if (!match.Success)
        {
            return null;
        }

        var label = match.Groups["label"].ValueSpan.Trim("\t\n\f\r ");

        // HTML prescan maps x-user-defined, which has no .NET decoder, to windows-1252.
        if (label.Equals("x-user-defined", StringComparison.OrdinalIgnoreCase))
        {
            return WhatwgEncodingLabels.Canonical.Windows1252;
        }

        return WhatwgEncodingLabels.TryGetCanonicalName(label);
    }

    [GeneratedRegex("""^<\?xml\s+version\s*=\s*(?:"[^"]*"|'[^']*')\s+encoding\s*=\s*(?:"(?<label>[A-Za-z][A-Za-z0-9._-]*)"|'(?<label>[A-Za-z][A-Za-z0-9._-]*)')""", RegexOptions.CultureInvariant)]
    private static partial Regex XmlEncodingDeclRegex();

    [GeneratedRegex("""<meta\s[^>]*?charset\s*=\s*(?:"(?<label>[^"]*)"|'(?<label>[^']*)'|(?<label>[^\s"'>;/]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaCharsetRegex();

    [GeneratedRegex("""<meta\s[^>]*http-equiv\s*=\s*["']?\s*content-type[^>]*content\s*=\s*["'][^"']*charset\s*=\s*["']?(?<label>[^\s"';]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaPragmaRegex();
}
