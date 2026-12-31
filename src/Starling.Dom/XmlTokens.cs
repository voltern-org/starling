// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

internal enum XmlTokenKind
{
    Characters,
    NCName,
    Name,
    Comment,
    ProcessingInstruction,
    CData,
}

// The DOM, XPath and the XML serializer share the XML 1.0 (Fifth Edition)
// character classes. A Name permits colons. An NCName excludes them.
internal static class XmlTokens
{
    internal static bool IsValid(string data, XmlTokenKind kind)
    {
        if (kind is XmlTokenKind.Name or XmlTokenKind.NCName)
        {
            return data.Length > 0 && NameEnd(data, 0, kind == XmlTokenKind.Name) == data.Length;
        }

#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.XmlToken(data, (int)kind) is { } valid)
        {
            return valid == data.Length;
        }
#endif
        for (var i = 0; i < data.Length;)
        {
            int code = Common.Text.UnicodeSegmentation.CodePointAt(data, i, out int width);
            if (!IsCharacter((uint)code))
            {
                return false;
            }
            i += width;
        }
        return kind switch
        {
            XmlTokenKind.Comment => !data.EndsWith('-') && !data.Contains("--", StringComparison.Ordinal),
            XmlTokenKind.ProcessingInstruction => !data.Contains("?>", StringComparison.Ordinal),
            XmlTokenKind.CData => !data.Contains("]]>", StringComparison.Ordinal),
            _ => true,
        };
    }

    internal static bool IsCharacter(uint code) =>
        code is 0x9 or 0xA or 0xD or (>= 0x20 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or (>= 0x10000 and <= 0x10FFFF);

    internal static int NameEnd(string text, int start, bool allowColon)
    {
        if (start >= text.Length)
        {
            return start;
        }
#if STARLING_BLOOD_ENGINE
        var kind = allowColon ? XmlTokenKind.Name : XmlTokenKind.NCName;
        if (Codecs.BloodNative.XmlToken(text.AsSpan(start), (int)kind) is { } length)
        {
            return start + length;
        }
#endif
        int i = start;
        while (i < text.Length)
        {
            int c = Common.Text.UnicodeSegmentation.CodePointAt(text, i, out int width);
            if (!IsNameStart(c) && !(allowColon && c == ':') && !(i > start && IsNameExtra(c)))
            {
                break;
            }
            i += width;
        }
        return i;
    }

    private static bool IsNameStart(int c) =>
        c is (>= 'A' and <= 'Z') or '_' or (>= 'a' and <= 'z')
            or (>= 0xc0 and <= 0xd6) or (>= 0xd8 and <= 0xf6) or (>= 0xf8 and <= 0x2ff)
            or (>= 0x370 and <= 0x37d) or (>= 0x37f and <= 0x1fff) or (>= 0x200c and <= 0x200d)
            or (>= 0x2070 and <= 0x218f) or (>= 0x2c00 and <= 0x2fef) or (>= 0x3001 and <= 0xd7ff)
            or (>= 0xf900 and <= 0xfdcf) or (>= 0xfdf0 and <= 0xfffd) or (>= 0x10000 and <= 0xeffff);

    private static bool IsNameExtra(int c) =>
        c is '-' or '.' or (>= '0' and <= '9') or 0xb7 or (>= 0x300 and <= 0x36f) or (>= 0x203f and <= 0x2040);
}
