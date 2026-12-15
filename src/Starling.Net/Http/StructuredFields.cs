// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Text;

namespace Starling.Net.Http;

/// <summary>A bare item of an RFC 9651 structured field. Only the kinds a
/// caller reads keep their value.</summary>
internal abstract record StructuredItem
{
    private StructuredItem()
    {
    }

    public sealed record Token(string Value) : StructuredItem;

    public sealed record String(string Value) : StructuredItem;

    /// <summary>A valid Integer, Decimal, Byte Sequence, Boolean, Date or Display String.</summary>
    public sealed record Other : StructuredItem
    {
        public static Other Instance { get; } = new();
    }
}

/// <summary>A dictionary member value: an item or an inner list, with its parameters.</summary>
internal abstract record StructuredMember(ImmutableArray<KeyValuePair<string, StructuredItem>> Parameters)
{
    public sealed record Item(StructuredItem Value, ImmutableArray<KeyValuePair<string, StructuredItem>> Parameters)
        : StructuredMember(Parameters);

    public sealed record InnerList(ImmutableArray<StructuredItem> Items, ImmutableArray<KeyValuePair<string, StructuredItem>> Parameters)
        : StructuredMember(Parameters);
}

/// <summary>RFC 9651 §4.2 parsing of a Dictionary field. Every failure fails the whole field.</summary>
internal static class StructuredFields
{
    private static readonly StructuredItem True = StructuredItem.Other.Instance;

    /// <summary>Fetch "get a structured field value" with type "dictionary": the members in
    /// order, a later duplicate key replacing the value in place. Null when
    /// <paramref name="headers"/> lacks <paramref name="name"/> or its combined value fails to parse.</summary>
    public static ImmutableArray<KeyValuePair<string, StructuredMember>>? GetDictionary(HttpHeaders headers, string name)
    {
        ArgumentNullException.ThrowIfNull(headers);
        return headers.Get(name) is { } value ? ParseDictionary(value) : null;
    }

    /// <summary>RFC 9651 §4.2 with type "dictionary". Null when the input fails to parse.</summary>
    public static ImmutableArray<KeyValuePair<string, StructuredMember>>? ParseDictionary(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        foreach (var c in input)
        {
            if (!char.IsAscii(c))
            {
                return null;
            }
        }

        var reader = new Reader(input);
        reader.SkipSpaces();
        var members = ImmutableArray.CreateBuilder<KeyValuePair<string, StructuredMember>>();
        while (!reader.AtEnd)
        {
            if (reader.Key() is not { } key)
            {
                return null;
            }

            StructuredMember? member;
            if (reader.Peek == '=')
            {
                reader.Advance();
                member = reader.ItemOrInnerList();
            }
            else
            {
                member = reader.Parameters() is { } parameters ? new StructuredMember.Item(True, parameters) : null;
            }

            if (member is null)
            {
                return null;
            }

            var existing = IndexOf(members, key);
            if (existing >= 0)
            {
                members[existing] = new(key, member);
            }
            else
            {
                members.Add(new(key, member));
            }

            reader.SkipOptionalWhitespace();
            if (reader.AtEnd)
            {
                break;
            }

            if (reader.Peek != ',')
            {
                return null;
            }

            reader.Advance();
            reader.SkipOptionalWhitespace();
            if (reader.AtEnd)
            {
                return null;
            }
        }

        return members.ToImmutable();
    }

    private static int IndexOf(ImmutableArray<KeyValuePair<string, StructuredMember>>.Builder members, string key)
    {
        for (var i = 0; i < members.Count; i++)
        {
            if (members[i].Key == key)
            {
                return i;
            }
        }

        return -1;
    }

    private ref struct Reader(string input)
    {
        private readonly string _input = input;
        private int _position;

        public readonly bool AtEnd => _position >= _input.Length;

        public readonly char Peek => AtEnd ? '\0' : _input[_position];

        public void Advance() => _position++;

        public void SkipSpaces()
        {
            while (Peek == ' ')
            {
                _position++;
            }
        }

        public void SkipOptionalWhitespace()
        {
            while (Peek is ' ' or '\t')
            {
                _position++;
            }
        }

        // §4.2.1.2
        public StructuredMember? ItemOrInnerList() => Peek == '(' ? InnerList() : Item();

        // §4.2.1.2
        private StructuredMember.InnerList? InnerList()
        {
            Advance();
            var items = ImmutableArray.CreateBuilder<StructuredItem>();
            while (!AtEnd)
            {
                SkipSpaces();
                if (Peek == ')')
                {
                    Advance();
                    return Parameters() is { } parameters ? new StructuredMember.InnerList(items.ToImmutable(), parameters) : null;
                }

                if (BareItem() is not { } item || Parameters() is null)
                {
                    return null;
                }

                items.Add(item);
                if (Peek is not (' ' or ')'))
                {
                    return null;
                }
            }

            return null;
        }

        // §4.2.3
        private StructuredMember.Item? Item() =>
            BareItem() is { } item && Parameters() is { } parameters ? new StructuredMember.Item(item, parameters) : null;

        // §4.2.3.2
        public ImmutableArray<KeyValuePair<string, StructuredItem>>? Parameters()
        {
            var parameters = ImmutableArray.CreateBuilder<KeyValuePair<string, StructuredItem>>();
            while (Peek == ';')
            {
                Advance();
                SkipSpaces();
                if (Key() is not { } key)
                {
                    return null;
                }

                var value = True;
                if (Peek == '=')
                {
                    Advance();
                    if (BareItem() is not { } item)
                    {
                        return null;
                    }

                    value = item;
                }

                var replaced = false;
                for (var i = 0; i < parameters.Count; i++)
                {
                    if (parameters[i].Key == key)
                    {
                        parameters[i] = new(key, value);
                        replaced = true;
                        break;
                    }
                }

                if (!replaced)
                {
                    parameters.Add(new(key, value));
                }
            }

            return parameters.ToImmutable();
        }

        // §4.2.3.3
        public string? Key()
        {
            if (!(char.IsAsciiLetterLower(Peek) || Peek == '*'))
            {
                return null;
            }

            var start = _position;
            while (char.IsAsciiLetterLower(Peek) || char.IsAsciiDigit(Peek) || Peek is '_' or '-' or '.' or '*')
            {
                Advance();
            }

            return _input[start.._position];
        }

        // §4.2.3.1
        private StructuredItem? BareItem() => Peek switch
        {
            '-' or (>= '0' and <= '9') => Number(integerOnly: false) ? StructuredItem.Other.Instance : null,
            '"' => String() is { } text ? new StructuredItem.String(text) : null,
            '*' or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') => new StructuredItem.Token(Token()),
            ':' => ByteSequence() ? StructuredItem.Other.Instance : null,
            '?' => Boolean() ? StructuredItem.Other.Instance : null,
            '@' => Date() ? StructuredItem.Other.Instance : null,
            '%' => DisplayString() ? StructuredItem.Other.Instance : null,
            _ => null,
        };

        // §4.2.4
        private bool Number(bool integerOnly)
        {
            if (Peek == '-')
            {
                Advance();
            }

            if (!char.IsAsciiDigit(Peek))
            {
                return false;
            }

            var digits = 0;
            var integerDigits = -1;
            while (!AtEnd)
            {
                if (char.IsAsciiDigit(Peek))
                {
                    digits++;
                }
                else if (Peek == '.' && integerDigits < 0 && !integerOnly)
                {
                    if (digits > 12)
                    {
                        return false;
                    }

                    integerDigits = digits;
                }
                else
                {
                    break;
                }

                Advance();
                // 15 integer digits, or 16 characters of a decimal with its dot.
                if (digits > 15)
                {
                    return false;
                }
            }

            // A decimal has one to three fractional digits.
            return integerDigits < 0 || digits - integerDigits is >= 1 and <= 3;
        }

        // §4.2.5
        private string? String()
        {
            Advance();
            var text = new StringBuilder();
            while (!AtEnd)
            {
                var c = Peek;
                Advance();
                if (c == '\\')
                {
                    if (Peek is not ('"' or '\\'))
                    {
                        return null;
                    }

                    text.Append(Peek);
                    Advance();
                }
                else if (c == '"')
                {
                    return text.ToString();
                }
                else if (c is < '\x20' or > '\x7E')
                {
                    return null;
                }
                else
                {
                    text.Append(c);
                }
            }

            return null;
        }

        // §4.2.6
        private string Token()
        {
            var start = _position;
            Advance();
            while (!AtEnd && (IsTChar(Peek) || Peek is ':' or '/'))
            {
                Advance();
            }

            return _input[start.._position];
        }

        private static bool IsTChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '%' or '&' or '\''
            or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

        // §4.2.7. Missing '=' padding does not fail, as the RFC advises.
        private bool ByteSequence()
        {
            Advance();
            while (!AtEnd)
            {
                var c = Peek;
                Advance();
                if (c == ':')
                {
                    return true;
                }

                if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))
                {
                    return false;
                }
            }

            return false;
        }

        // §4.2.8
        private bool Boolean()
        {
            Advance();
            if (Peek is '0' or '1')
            {
                Advance();
                return true;
            }

            return false;
        }

        // §4.2.9
        private bool Date()
        {
            Advance();
            return Number(integerOnly: true);
        }

        // §4.2.10
        private bool DisplayString()
        {
            Advance();
            if (Peek != '"')
            {
                return false;
            }

            Advance();
            var bytes = new List<byte>();
            while (!AtEnd)
            {
                var c = Peek;
                Advance();
                if (c is < '\x20' or > '\x7E')
                {
                    return false;
                }

                if (c == '%')
                {
                    if (_position + 2 > _input.Length || !IsLowerHex(_input[_position]) || !IsLowerHex(_input[_position + 1]))
                    {
                        return false;
                    }

                    bytes.Add(Convert.ToByte(_input.Substring(_position, 2), 16));
                    _position += 2;
                }
                else if (c == '"')
                {
                    try
                    {
                        _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString([.. bytes]);
                        return true;
                    }
                    catch (DecoderFallbackException)
                    {
                        return false;
                    }
                }
                else
                {
                    bytes.Add((byte)c);
                }
            }

            return false;
        }

        private static bool IsLowerHex(char c) => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f';
    }
}
