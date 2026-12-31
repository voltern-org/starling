// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Common.Encoding;

public static partial class HtmlEncodingSniffer
{
    internal delegate int Prescan(ReadOnlySpan<byte> bytes, int offset, Span<int> result);

    private const int None = 1, Meta = 2, LittleEndian = 3, BigEndian = 4, Xml = 5, EncodedContent = 6;

    /// <summary>Returns the encoding declared in the initial HTML bytes, or null if none was found.</summary>
    public static string? PrescanMeta(ReadOnlySpan<byte> body) => PrescanMeta(body, scan: null);

    internal static string? PrescanMeta(ReadOnlySpan<byte> body, Prescan? scan, bool allowXmlFallback = true)
    {
        var bytes = body[..Math.Min(body.Length, PrescanLength)];
        Span<int> range = stackalloc int[4];
        int offset = 0;
        while (offset <= bytes.Length)
        {
            var kind = scan is null ? 0 : scan(bytes, offset, range);
            if (kind == 0)
            {
                kind = NextDeclaration(bytes, offset, range);
            }

            if (kind is LittleEndian or BigEndian)
            {
                return kind == LittleEndian ? WhatwgEncodingLabels.Canonical.Utf16Le : WhatwgEncodingLabels.Canonical.Utf16Be;
            }
            if (kind is not (Meta or Xml or EncodedContent) || (kind == Xml && !allowXmlFallback))
            {
                return null;
            }

            var label = bytes.Slice(range[0], range[1]).Trim("\t\n\f\r "u8);
            if (EncodingLabel(label, kind) is { } name)
            {
                // A declaration readable as ASCII cannot be in UTF-16.
                return name is WhatwgEncodingLabels.Canonical.Utf16Le or WhatwgEncodingLabels.Canonical.Utf16Be
                    ? WhatwgEncodingLabels.Canonical.Utf8
                    : name;
            }
            if (kind == Xml)
            {
                return null;
            }
            offset = range[2];
        }
        return null;
    }

    private static string? EncodingLabel(ReadOnlySpan<byte> label, int kind)
    {
        if (kind != Xml && label.Contains((byte)'&'))
        {
            var decoded = System.Net.WebUtility.HtmlDecode(System.Text.Encoding.Latin1.GetString(label));
            label = System.Text.Encoding.Latin1.GetBytes(decoded);
            if (kind == EncodedContent)
            {
                label = ContentLabel(label);
            }
            label = label.Trim("\t\n\f\r "u8);
        }
        return kind != Xml && Ascii.EqualsIgnoreCase(label, "x-user-defined"u8)
            ? WhatwgEncodingLabels.Canonical.Windows1252
            : WhatwgEncodingLabels.FromAscii(label);
    }

    // Portable path for HTML §13.2.3.2. Keep the cursor after an unknown
    // label so a later declaration can select the encoding.
    private static int NextDeclaration(ReadOnlySpan<byte> bytes, int offset, Span<int> result)
    {
        if (offset == 0)
        {
            if (bytes.StartsWith("<\0?\0x\0"u8))
            {
                return LittleEndian;
            }
            if (bytes.StartsWith("\0<\0?\0x"u8))
            {
                return BigEndian;
            }
        }

        var remaining = bytes[offset..];
        bool head = offset == 0 || result[3] == 0;
        while (remaining.IndexOf((byte)'<') is var i and >= 0 && i + 1 < remaining.Length)
        {
            head &= !remaining[..i].ContainsAnyExcept("\t\n\f\r "u8);
            if (!head && bytes.Length - remaining.Length + i >= 1024)
            {
                break;
            }
            remaining = remaining[(i + 1)..];
            if (remaining.StartsWith("!--"u8))
            {
                int close = remaining[1..].IndexOf("-->"u8);
                if (close < 0)
                {
                    break;
                }
                remaining = remaining[(close + 4)..];
                continue;
            }

            ReadOnlySpan<byte> raw = default;
            bool meta = remaining.Length > 4 && (IsSpace(remaining[4]) || remaining[4] == '/')
                && Ascii.EqualsIgnoreCase(remaining[..4], "meta"u8);
            if (meta)
            {
                remaining = remaining[4..];
            }
            else if (char.IsAsciiLetter((char)remaining[0]) ||
                (remaining is [(byte)'/', var next, ..] && char.IsAsciiLetter((char)next)))
            {
                bool closing = remaining[0] == '/';
                if (closing)
                {
                    remaining = remaining[1..];
                }
                int end = remaining.IndexOfAny("\t\n\f\r />"u8);
                if (end < 0)
                {
                    break;
                }
                var tag = remaining[..end];
                if (closing)
                {
                    if (Ascii.EqualsIgnoreCase(tag, "head"u8) || Ascii.EqualsIgnoreCase(tag, "body"u8) ||
                        Ascii.EqualsIgnoreCase(tag, "html"u8) || Ascii.EqualsIgnoreCase(tag, "br"u8))
                    {
                        head = false;
                    }
                }
                else
                {
                    if (Ascii.EqualsIgnoreCase(tag, "plaintext"u8))
                    {
                        break;
                    }
                    head &= IsHeadElement(tag);
                    if (IsTextElement(tag))
                    {
                        raw = tag;
                    }
                }
                remaining = remaining[end..];
            }
            else
            {
                if (remaining[0] is (byte)'!' or (byte)'/' or (byte)'?')
                {
                    int close = remaining.IndexOf((byte)'>');
                    if (close < 0)
                    {
                        break;
                    }
                    remaining = remaining[(close + 1)..];
                }
                continue;
            }

            ReadOnlySpan<byte> charset = default, content = default;
            bool? pragma = null;
            bool hasCharset = false, hasContent = false;
            ReadOnlySpan<byte> name, value;
            while (ReadAttribute(ref remaining, out name, out value))
            {
                if (!meta)
                {
                    continue;
                }
                if (!hasCharset && Ascii.EqualsIgnoreCase(name, "charset"u8))
                {
                    charset = value;
                    hasCharset = true;
                }
                else if (!hasContent && Ascii.EqualsIgnoreCase(name, "content"u8))
                {
                    content = value;
                    hasContent = true;
                }
                else if (pragma is null && Ascii.EqualsIgnoreCase(name, "http-equiv"u8))
                {
                    pragma = Ascii.EqualsIgnoreCase(value, "content-type"u8);
                }
            }
            if (remaining.IsEmpty)
            {
                break;
            }
            remaining = remaining[1..];
            if (!raw.IsEmpty)
            {
                remaining = AfterText(remaining, raw);
                continue;
            }
            bool encoded = !hasCharset && pragma == true && content.Contains((byte)'&');
            if (!hasCharset && pragma == true)
            {
                charset = encoded ? content : ContentLabel(content);
            }
            if (!charset.IsEmpty)
            {
                bytes.Overlaps(charset, out result[0]);
                result[1] = charset.Length;
                result[2] = bytes.Length - remaining.Length;
                result[3] = head ? 0 : 1;
                return encoded ? EncodedContent : Meta;
            }
        }

        // The HTML fallback accepts a looser declaration than XML parsing.
        if (bytes.StartsWith("<?xml"u8) && bytes.IndexOf((byte)'>') is var endXml and > 0)
        {
            var declaration = bytes[..endXml];
            int pos = declaration.IndexOf("encoding"u8);
            if (pos >= 0)
            {
                pos += 8;
                while (pos < endXml && declaration[pos] <= 32)
                {
                    pos++;
                }
                if (pos == endXml || declaration[pos++] != '=')
                {
                    return None;
                }
                while (pos < endXml && declaration[pos] <= 32)
                {
                    pos++;
                }
                var label = Quoted(declaration[pos..]);
                if (!label.IsEmpty && !label.ContainsAnyInRange((byte)0, (byte)32))
                {
                    result[0] = pos + 1;
                    result[1] = label.Length;
                    result[2] = bytes.Length;
                    return Xml;
                }
            }
        }
        return None;
    }

    private static bool ReadAttribute(scoped ref ReadOnlySpan<byte> source, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        name = value = default;
        source = source.TrimStart("\t\n\f\r /"u8);
        if (source.IsEmpty || source[0] == '>')
        {
            return false;
        }

        int end = source[1..].IndexOfAny("\t\n\f\r /=>"u8) + 1;
        if (end == 0)
        {
            source = default;
            return false;
        }
        name = source[..end];
        source = source[end..].TrimStart("\t\n\f\r "u8);
        if (!source.IsEmpty && source[0] == '=')
        {
            source = source[1..].TrimStart("\t\n\f\r "u8);
            if (!source.IsEmpty && source[0] is (byte)'"' or (byte)'\'')
            {
                end = source[1..].IndexOf(source[0]);
                if (end < 0)
                {
                    source = default;
                    return false;
                }
                value = source.Slice(1, end);
                source = source[(end + 2)..];
            }
            else
            {
                end = source.IndexOfAny("\t\n\f\r >"u8);
                if (end < 0)
                {
                    source = default;
                    return false;
                }
                value = source[..end];
                source = source[end..];
            }
        }
        return true;
    }

    private static ReadOnlySpan<byte> ContentLabel(ReadOnlySpan<byte> source)
    {
        while (source.Length >= 7)
        {
            if (!Ascii.EqualsIgnoreCase(source[..7], "charset"u8))
            {
                source = source[1..];
                continue;
            }
            source = source[7..].TrimStart("\t\n\f\r "u8);
            if (!source.IsEmpty && source[0] == '=')
            {
                source = source[1..].TrimStart("\t\n\f\r "u8);
                if (!source.IsEmpty && source[0] is (byte)'"' or (byte)'\'')
                {
                    return Quoted(source);
                }
                int end = source.IndexOfAny("\t\n\f\r ;"u8);
                return end < 0 ? source : source[..end];
            }
        }
        return default;
    }

    private static ReadOnlySpan<byte> Quoted(ReadOnlySpan<byte> source)
    {
        if (!source.IsEmpty && source[0] is (byte)'"' or (byte)'\'')
        {
            int end = source[1..].IndexOf(source[0]);
            if (end >= 0)
            {
                return source.Slice(1, end);
            }
        }
        return default;
    }

    private static bool IsHeadElement(ReadOnlySpan<byte> tag) =>
        Ascii.EqualsIgnoreCase(tag, "html"u8) || Ascii.EqualsIgnoreCase(tag, "head"u8) ||
        Ascii.EqualsIgnoreCase(tag, "link"u8) || Ascii.EqualsIgnoreCase(tag, "base"u8) ||
        Ascii.EqualsIgnoreCase(tag, "basefont"u8) || Ascii.EqualsIgnoreCase(tag, "bgsound"u8) ||
        Ascii.EqualsIgnoreCase(tag, "noscript"u8) || Ascii.EqualsIgnoreCase(tag, "noframes"u8) ||
        Ascii.EqualsIgnoreCase(tag, "title"u8) || Ascii.EqualsIgnoreCase(tag, "style"u8) ||
        Ascii.EqualsIgnoreCase(tag, "script"u8) || Ascii.EqualsIgnoreCase(tag, "meta"u8);

    private static bool IsTextElement(ReadOnlySpan<byte> tag) =>
        Ascii.EqualsIgnoreCase(tag, "script"u8) || Ascii.EqualsIgnoreCase(tag, "style"u8) ||
        Ascii.EqualsIgnoreCase(tag, "title"u8) || Ascii.EqualsIgnoreCase(tag, "textarea"u8) ||
        Ascii.EqualsIgnoreCase(tag, "xmp"u8) || Ascii.EqualsIgnoreCase(tag, "iframe"u8) ||
        Ascii.EqualsIgnoreCase(tag, "noembed"u8) || Ascii.EqualsIgnoreCase(tag, "noframes"u8);

    private static ReadOnlySpan<byte> AfterText(ReadOnlySpan<byte> source, ReadOnlySpan<byte> tag)
    {
        while (source.IndexOf("</"u8) is var start and >= 0 && source.Length - start > tag.Length + 2)
        {
            var end = source[start + 2 + tag.Length];
            if ((IsSpace(end) || end is (byte)'/' or (byte)'>') && Ascii.EqualsIgnoreCase(source.Slice(start + 2, tag.Length), tag))
            {
                return source[start..];
            }
            source = source[(start + 2)..];
        }
        return default;
    }

    private static bool IsSpace(byte c) => c is 9 or 10 or 12 or 13 or 32;
}
