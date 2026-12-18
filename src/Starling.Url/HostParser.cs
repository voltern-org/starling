using System.Globalization;
using System.Text;
using Starling.Common.Text;

namespace Starling.Url;

/// <summary>
/// Host parser per WHATWG URL §3.5
/// (<see href="https://url.spec.whatwg.org/#host-parsing"/>).
/// </summary>
/// <remarks>
/// Implements the decision tree of IPv6 address, opaque host, domain and IPv4
/// number. A domain goes through UTS #46 mapping before Punycode conversion.
/// </remarks>
internal static class HostParser
{
    private static readonly IdnMapping Idna = new();

    public enum Error
    {
        Empty,
        IPv4NumberInvalid,
        IPv4TooBig,
        IPv6Invalid,
        InvalidCharacter,
    }

    public readonly record struct Result(string? Host, Error? Err)
    {
        public bool IsOk => Err is null;
        public static Result Ok(string host) => new(host, null);
        public static Result Fail(Error e) => new(null, e);
    }

    /// <summary>
    /// Parse a hostname for the given scheme. <paramref name="isSpecial"/>
    /// affects what's considered a forbidden character.
    /// </summary>
    public static Result Parse(string input, bool isSpecial)
    {
        if (input.Length == 0)
        {
            return Result.Fail(Error.Empty);
        }

        if (input[0] == '[')
        {
            return input.Length > 1 && input[^1] == ']' && TryParseIPv6(input.AsSpan(1, input.Length - 2), out var address)
                ? Result.Ok("[" + SerializeIPv6(address) + "]")
                : Result.Fail(Error.IPv6Invalid);
        }

        if (!isSpecial)
        {
            // §4.5 opaque-host parser: a forbidden host code point fails, the
            // C0 controls are percent-encoded and the rest stays verbatim.
            foreach (var ch in input)
            {
                if (IsForbiddenHostCodePoint(ch))
                {
                    return Result.Fail(Error.InvalidCharacter);
                }
            }

            return Result.Ok(OpaqueHostString(input));
        }

        var domain = Percent.Decode(input);
        // URL §3.3 tests the entire domain before mapping. Only an originally
        // ASCII domain bypasses Punycode validation in non-strict parsing.
        var ascii = Ascii.IsValid(domain);
        var decoded = ascii ? domain.ToLowerInvariant() : MapDomain(domain);
        if (decoded is null || (!ascii && HasInvalidPunycodeLabel(decoded)))
        {
            return Result.Fail(Error.InvalidCharacter);
        }

        if (!Ascii.IsValid(decoded))
        {
            try
            {
                decoded = Idna.GetAscii(decoded);
            }
            catch (ArgumentException)
            {
                return Result.Fail(Error.InvalidCharacter);
            }
        }

        if (decoded.Length == 0)
        {
            return Result.Fail(Error.Empty);
        }

        foreach (var ch in decoded)
        {
            if (IsForbiddenDomainCodePoint(ch))
            {
                return Result.Fail(Error.InvalidCharacter);
            }
        }

        // Attempt IPv4 numeric parse — spec is in §4.6 IPv4 parser. If the
        // input matches the IPv4 grammar, the result is canonicalized
        // (e.g. "0x7F.1" → "127.0.0.1"). For inputs that don't match, the
        // domain string is returned as-is.
        if (TryParseIPv4(decoded, out var ipv4))
        {
            return Result.Ok(ipv4);
        }

        // §4.5 step 9: a domain that ends in a number must be an IPv4 address.
        return EndsInANumber(decoded) ? Result.Fail(Error.IPv4NumberInvalid) : Result.Ok(decoded);
    }

    // URL §3.5 IPv6 parser.
    private static bool TryParseIPv6(ReadOnlySpan<char> input, out ushort[] address)
    {
        address = new ushort[8];
        var pieceIndex = 0;
        int? compress = null;
        var pointer = 0;
        if (At(input, pointer) == ':')
        {
            if (At(input, pointer + 1) != ':')
            {
                return false;
            }

            pointer += 2;
            pieceIndex++;
            compress = pieceIndex;
        }

        while (pointer < input.Length)
        {
            if (pieceIndex == 8)
            {
                return false;
            }

            if (input[pointer] == ':')
            {
                if (compress is not null)
                {
                    return false;
                }

                pointer++;
                pieceIndex++;
                compress = pieceIndex;
                continue;
            }

            var value = 0;
            var length = 0;
            while (length < 4 && pointer < input.Length && char.IsAsciiHexDigit(input[pointer]))
            {
                var digit = input[pointer];
                value = (value * 0x10) + (char.IsAsciiDigit(digit) ? digit - '0' : (digit | 0x20) - 'a' + 10);
                pointer++;
                length++;
            }

            if (At(input, pointer) == '.')
            {
                if (length == 0 || pieceIndex > 6)
                {
                    return false;
                }

                pointer -= length;
                var numbersSeen = 0;
                while (pointer < input.Length)
                {
                    if (numbersSeen > 0)
                    {
                        if (input[pointer] != '.' || numbersSeen >= 4)
                        {
                            return false;
                        }

                        pointer++;
                    }

                    if (!char.IsAsciiDigit(At(input, pointer)))
                    {
                        return false;
                    }

                    int? ipv4Piece = null;
                    while (char.IsAsciiDigit(At(input, pointer)))
                    {
                        var number = input[pointer] - '0';
                        if (ipv4Piece is null)
                        {
                            ipv4Piece = number;
                        }
                        else if (ipv4Piece == 0)
                        {
                            return false;
                        }
                        else
                        {
                            ipv4Piece = (ipv4Piece * 10) + number;
                        }

                        if (ipv4Piece > 255)
                        {
                            return false;
                        }

                        pointer++;
                    }

                    address[pieceIndex] = (ushort)((address[pieceIndex] * 0x100) + ipv4Piece!.Value);
                    numbersSeen++;
                    if (numbersSeen is 2 or 4)
                    {
                        pieceIndex++;
                    }
                }

                if (numbersSeen != 4)
                {
                    return false;
                }

                break;
            }

            if (At(input, pointer) == ':')
            {
                pointer++;
                if (pointer >= input.Length)
                {
                    return false;
                }
            }
            else if (pointer < input.Length)
            {
                return false;
            }

            address[pieceIndex] = (ushort)value;
            pieceIndex++;
        }

        if (compress is { } start)
        {
            var swaps = pieceIndex - start;
            pieceIndex = 7;
            while (pieceIndex != 0 && swaps > 0)
            {
                (address[pieceIndex], address[start + swaps - 1]) = (address[start + swaps - 1], address[pieceIndex]);
                pieceIndex--;
                swaps--;
            }
        }
        else if (pieceIndex != 8)
        {
            return false;
        }

        return true;
    }

    private static char At(ReadOnlySpan<char> input, int index) => index < input.Length ? input[index] : '\0';

    // URL §3.7 host serializer for an IPv6 address: lowercase hex pieces, with the first
    // longest run of two or more zero pieces compressed to "::".
    private static string SerializeIPv6(ReadOnlySpan<ushort> address)
    {
        int? compress = null;
        var longest = 1;
        for (var i = 0; i < address.Length;)
        {
            var run = 0;
            while (i + run < address.Length && address[i + run] == 0)
            {
                run++;
            }

            if (run > longest)
            {
                longest = run;
                compress = i;
            }

            i += Math.Max(run, 1);
        }

        var output = new StringBuilder();
        for (var i = 0; i < address.Length; i++)
        {
            if (compress is { } start && i >= start && i < start + longest)
            {
                if (i == start)
                {
                    output.Append(i == 0 ? "::" : ":");
                }

                continue;
            }

            output.Append(address[i].ToString("x", CultureInfo.InvariantCulture));
            if (i != 7)
            {
                output.Append(':');
            }
        }

        return output.ToString();
    }

    private static string OpaqueHostString(string input)
    {
        var sb = new StringBuilder();
        foreach (var ch in input)
        {
            Percent.AppendEncoded(sb, ch, Percent.Set.C0Control);
        }
        return sb.ToString();
    }

    // §4.5 forbidden host code points.
    private static bool IsForbiddenHostCodePoint(char c) => c is '\0' or '\t' or '\n' or '\r' or ' '
        or '#' or '/' or ':' or '<' or '>' or '?' or '@' or '[' or '\\' or ']' or '^' or '|';

    // §4.5 forbidden domain code points: the host ones, the C0 controls, % and U+007F.
    private static bool IsForbiddenDomainCodePoint(char c) => IsForbiddenHostCodePoint(c) || c <= 0x1F || c is '%' or '\u007F';

    // UTS #46 §4: decoded labels must already be valid, without further mapping.
    private static bool HasInvalidPunycodeLabel(string domain)
    {
        foreach (var range in domain.AsSpan().Split('.'))
        {
            var label = domain.AsSpan(range);
            if (!label.StartsWith("xn--", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var unicode = Idna.GetUnicode(label.ToString());
                if (Ascii.IsValid(unicode) || MapDomain(unicode) != unicode)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        return false;
    }

    // Invariant globalization supplies Punycode but skips UTS #46 mapping and NFC.
    private static string? MapDomain(string domain)
    {
        var sb = new StringBuilder(domain.Length);
        foreach (var rune in domain.EnumerateRunes())
        {
            var index = IdnaData.Starts.BinarySearch(rune.Value);
            if (index < 0)
            {
                index = ~index - 1;
            }

            var mapping = IdnaData.Mappings[IdnaData.Offsets[index]..IdnaData.Offsets[index + 1]];
            if (mapping is [0xFFFD])
            {
                return null;
            }

            if (mapping is [0])
            {
                sb.Append(rune);
                continue;
            }

            foreach (var unit in mapping)
            {
                sb.Append((char)unit);
            }
        }

        return StringNormalization.Normalize(sb.ToString(), compatibility: false, compose: true);
    }

    // §4.5 "ends in a number checker".
    private static bool EndsInANumber(ReadOnlySpan<char> input)
    {
        // The checker ignores exactly one empty trailing label.
        if (input.EndsWith('.'))
        {
            input = input[..^1];
        }

        var last = input[(input.LastIndexOf('.') + 1)..];
        if (!last.IsEmpty && !last.ContainsAnyExceptInRange('0', '9'))
        {
            return true;
        }

        if (!last.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (char c in last[2..])
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    // §4.6 IPv4 parser. Each non-final component fills one byte. The last
    // component fills all remaining bytes, so 127.1 is 127.0.0.1.
    private static bool TryParseIPv4(ReadOnlySpan<char> input, out string canonical)
    {
        canonical = "";
        input = input.TrimEnd('.');
        long addr = 0;
        int shift = 24;
        foreach (var range in input.Split('.'))
        {
            if (!TryParseIPv4Number(input[range], out long part))
            {
                return false;
            }

            if (range.End.Value == input.Length)
            {
                if (part >= 1L << (shift + 8))
                {
                    return false;
                }

                addr |= part;
            }
            else
            {
                if (shift == 0 || part > 255)
                {
                    return false;
                }

                addr |= part << shift;
                shift -= 8;
            }
        }

        canonical =
            $"{(addr >> 24) & 0xFF}.{(addr >> 16) & 0xFF}.{(addr >> 8) & 0xFF}.{addr & 0xFF}";
        return true;
    }

    private static bool TryParseIPv4Number(ReadOnlySpan<char> s, out long value)
    {
        value = 0;
        if (s.Length == 0)
        {
            return false;
        }

        // Most domains start with a non-numeric label. Reject it without
        // allocating a string or throwing a conversion exception.
        if (!char.IsAsciiDigit(s[0]) && s[0] is not ('+' or '-'))
        {
            return false;
        }

        int radix = 10;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            radix = 16;
            s = s[2..];
        }
        else if (s.Length >= 2 && s[0] == '0')
        {
            radix = 8;
            s = s[1..];
        }
        if (s.Length == 0)
        {
            return true; // "0" or "0x" → 0
        }

        if (radix == 10 && char.IsAsciiDigit(s[0]))
        {
            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        // Preserve Convert's handling of prefixed and signed numbers.
        try
        {
            value = Convert.ToInt64(s.ToString(), radix);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
