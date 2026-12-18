using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Starling.Common.Encoding;

namespace Starling.Url;

/// <summary>
/// Percent-encoding / -decoding helpers per WHATWG URL §1.3
/// (<see href="https://url.spec.whatwg.org/#percent-encoded-bytes"/>).
/// </summary>
/// <remarks>
/// The spec defines several "percent-encode sets" — distinct categories of
/// characters that must be percent-encoded in different URL components.
/// Sets are listed at §1.3:
/// <list type="bullet">
///   <item><b>C0 controls</b>: U+0000–U+001F + U+007E and above.</item>
///   <item><b>Fragment</b>: C0 controls + space, <c>"</c>, <c>&lt;</c>, <c>&gt;</c>, <c>`</c>.</item>
///   <item><b>Query</b>: C0 controls + space, <c>"</c>, <c>#</c>, <c>&lt;</c>, <c>&gt;</c>.</item>
///   <item><b>Special-query</b>: Query + <c>'</c>.</item>
///   <item><b>Path</b>: Query + <c>?</c>, <c>`</c>, <c>{</c>, <c>}</c>.</item>
///   <item><b>Userinfo</b>: Path + <c>/</c>, <c>:</c>, <c>;</c>, <c>=</c>, <c>@</c>, <c>[</c>–<c>^</c>, <c>|</c>.</item>
///   <item><b>Component</b>: Userinfo + <c>$</c>, <c>%</c>, <c>&amp;</c>, <c>+</c>, <c>,</c>.</item>
/// </list>
/// </remarks>
internal static class Percent
{
    public enum Set
    {
        C0Control,
        Fragment,
        Query,
        SpecialQuery,
        Path,
        Userinfo,
    }

    public static bool IsInSet(int c, Set set)
    {
        if (c <= 0x1F || c >= 0x7F)
        {
            return true; // C0 controls + > tilde
        }

        return set switch
        {
            Set.C0Control => false, // covered by the leading check
            Set.Fragment => c is ' ' or '"' or '<' or '>' or '`',
            Set.Query => c is ' ' or '"' or '#' or '<' or '>',
            Set.SpecialQuery => c is ' ' or '"' or '#' or '<' or '>' or '\'',
            Set.Path => c is ' ' or '"' or '#' or '<' or '>' or '?' or '^' or '`' or '{' or '}',
            Set.Userinfo => c is ' ' or '"' or '#' or '<' or '>' or '?' or '`'
                or '{' or '}' or '/' or ':' or ';' or '=' or '@'
                or '[' or '\\' or ']' or '^' or '|',
            _ => false,
        };
    }

    /// <summary>
    /// Append percent-encoded <paramref name="cp"/> to the buffer if it's in
    /// <paramref name="set"/>; otherwise append it verbatim. UTF-8 encoded
    /// for code points &gt; U+007F.
    /// </summary>
    public static void AppendEncoded(StringBuilder sb, int cp, Set set)
    {
        if (cp < 0x80 && !IsInSet(cp, set))
        {
            sb.Append((char)cp);
            return;
        }

        // UTF-8 encode the code point, then percent-encode each byte.
        Span<byte> buf = stackalloc byte[4];
        var rune = new Rune(cp);
        var n = rune.EncodeToUtf8(buf);
        for (var i = 0; i < n; i++)
        {
            sb.Append('%');
            sb.Append(HexUpper(buf[i] >> 4));
            sb.Append(HexUpper(buf[i] & 0xF));
        }
    }

    public static string EncodeQuery(ReadOnlySpan<char> input, string scheme, string encodingName)
    {
        var special = SpecialSchemes.IsSpecial(scheme);
        var set = special ? Set.SpecialQuery : Set.Query;
        var output = new StringBuilder(input.Length);
        if (!special || scheme is "ws" or "wss" || encodingName == WhatwgEncodingLabels.Canonical.Utf8)
        {
            foreach (var rune in input.EnumerateRunes())
            {
                AppendEncoded(output, rune.Value, set);
            }
        }
        else
        {
            // Encode the complete query so ISO-2022-JP can keep its shift state.
            foreach (byte b in WhatwgEncoder.EncodeQuery(input.ToString(), encodingName))
            {
                if (IsInSet(b, set))
                {
                    output.Append('%').Append(HexUpper(b >> 4)).Append(HexUpper(b & 15));
                }
                else
                {
                    output.Append((char)b);
                }
            }
        }

        return output.ToString();
    }

    /// <summary>
    /// Percent-decode <paramref name="s"/> assuming a UTF-8 underlying byte
    /// stream. Malformed escapes pass through as-is per spec leniency.
    /// </summary>
    public static string Decode(string s)
    {
        if (s.IndexOf('%') < 0)
        {
            return s;
        }

        var capacity = Ascii.IsValid(s) ? s.Length : checked((int)DecodedLength(s));
        byte[]? rented = null;
        Span<byte> bytes = capacity <= 256 ? stackalloc byte[256] : (rented = ArrayPool<byte>.Shared.Rent(capacity));
        try
        {
            var length = DecodeInto(s, bytes, replaceInvalid: false);
            return Encoding.UTF8.GetString(bytes[..length]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static long DecodedLength(ReadOnlySpan<char> input)
    {
        if (!input.Contains('%') && Ascii.IsValid(input))
        {
            return input.Length;
        }

        long length = input.Length;
        if (Vector128.IsHardwareAccelerated && input.Length >= 64 && Ascii.IsValid(input))
        {
            // Leave two characters of lookahead for the next block. An escape
            // consumes two extra characters only when both following digits are hex.
            var chars = MemoryMarshal.Cast<char, ushort>(input);
            while (chars.Length >= Vector128<byte>.Count)
            {
                var values = Vector128.Narrow(Vector128.Create(chars), Vector128.Create(chars[Vector128<ushort>.Count..]));
                var percent = Vector128.Equals(values, Vector128.Create((byte)'%')).ExtractMostSignificantBits();
                var numbers = Vector128.LessThanOrEqual(values - Vector128.Create((byte)'0'), Vector128.Create((byte)9));
                var lower = values | Vector128.Create((byte)0x20);
                var letters = Vector128.LessThanOrEqual(lower - Vector128.Create((byte)'a'), Vector128.Create((byte)5));
                var hex = (numbers | letters).ExtractMostSignificantBits();
                length -= 2 * BitOperations.PopCount(percent & (hex >> 1) & (hex >> 2));
                chars = chars[(Vector128<byte>.Count - 2)..];
            }

            input = input[^chars.Length..];
        }

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '%' && IsEscape(input, i))
            {
                length -= 2;
                i += 2;
            }
            else if (c >= 0x80)
            {
                length += c < 0x800 ? 1 : 2;
            }
        }

        return length;
    }

    public static int DecodeInto(ReadOnlySpan<char> input, Span<byte> bytes, bool replaceInvalid = true)
    {
        if (!input.Contains('%') && Ascii.IsValid(input))
        {
            return Encoding.UTF8.GetBytes(input, bytes);
        }

        var offset = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '%' && IsEscape(input, i))
            {
                bytes[offset++] = (byte)((HexVal(input[i + 1]) << 4) | HexVal(input[i + 2]));
                i += 2;
            }
            else if (c < 0x80)
            {
                bytes[offset++] = (byte)c;
            }
            else
            {
                var rune = replaceInvalid && char.IsSurrogate(c) ? Rune.ReplacementChar : new Rune(c);
                offset += rune.EncodeToUtf8(bytes[offset..]);
            }
        }
        return offset;
    }

    private static bool IsEscape(ReadOnlySpan<char> input, int i)
        => i + 2 < input.Length && char.IsAsciiHexDigit(input[i + 1]) && char.IsAsciiHexDigit(input[i + 2]);

    private static int HexVal(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    private static char HexUpper(int v) => (char)(v < 10 ? '0' + v : 'A' + v - 10);
}
