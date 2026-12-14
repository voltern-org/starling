// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Collections.Frozen;
using System.Text;

namespace Starling.Net;

/// <summary>A parsed MIME type (<see href="https://mimesniff.spec.whatwg.org/#mime-type-representation"/>).
/// Type, subtype and parameter names are ASCII lowercase.</summary>
public sealed class MimeTypeRecord
{
    private static readonly SearchValues<char> TokenCodePoints =
        SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private readonly Dictionary<string, string>? _parameters;
    private string? _essence;

    private MimeTypeRecord(string type, string subtype, Dictionary<string, string>? parameters)
    {
        Type = type;
        Subtype = subtype;
        _parameters = parameters;
    }

    public string Type { get; }
    public string Subtype { get; }
    public string Essence => _essence ??= Type + "/" + Subtype;
    public IReadOnlyDictionary<string, string> Parameters => _parameters is null ? FrozenDictionary<string, string>.Empty : _parameters;

    /// <summary>"serialize a MIME type".</summary>
    public string Serialize()
    {
        if (_parameters is null)
        {
            return Essence;
        }

        var text = new StringBuilder(Type).Append('/').Append(Subtype);
        foreach (var (name, value) in _parameters)
        {
            text.Append(';').Append(name).Append('=');
            if (IsToken(value))
            {
                text.Append(value);
                continue;
            }

            text.Append('"');
            foreach (char ch in value)
            {
                if (ch is '"' or '\\')
                {
                    text.Append('\\');
                }

                text.Append(ch);
            }

            text.Append('"');
        }

        return text.ToString();
    }

    /// <summary>"parse a MIME type"; null on failure.</summary>
    public static MimeTypeRecord? Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var text = input.AsSpan().Trim("\t\n\r ");
        int slash = text.IndexOf('/');
        if (slash < 0)
        {
            return null;
        }

        var type = text[..slash];
        var rest = text[(slash + 1)..];
        int semicolon = rest.IndexOf(';');
        var subtype = (semicolon < 0 ? rest : rest[..semicolon]).TrimEnd("\t\n\r ");
        if (!IsToken(type) || !IsToken(subtype))
        {
            return null;
        }

        Dictionary<string, string>? parameters = null;
        int position = semicolon < 0 ? rest.Length : semicolon;
        while (position < rest.Length)
        {
            position++;
            while (position < rest.Length && rest[position] is '\t' or '\n' or '\r' or ' ')
            {
                position++;
            }

            int nameStart = position;
            while (position < rest.Length && rest[position] is not (';' or '='))
            {
                position++;
            }

            var name = rest[nameStart..position];
            if (position < rest.Length && rest[position] == ';')
            {
                continue;
            }

            position++;
            if (position >= rest.Length)
            {
                break;
            }

            string value;
            if (rest[position] == '"')
            {
                value = CollectQuotedString(rest, ref position);
                while (position < rest.Length && rest[position] != ';')
                {
                    position++;
                }
            }
            else
            {
                int valueStart = position;
                while (position < rest.Length && rest[position] != ';')
                {
                    position++;
                }

                value = rest[valueStart..position].TrimEnd("\t\n\r ").ToString();
                if (value.Length == 0)
                {
                    continue;
                }
            }

            if (IsToken(name) && IsQuotedStringTokens(value))
            {
                parameters ??= new(StringComparer.Ordinal);
                parameters.TryAdd(LowercaseToken(name), value);
            }
        }

        return new MimeTypeRecord(LowercaseToken(type), LowercaseToken(subtype), parameters);
    }

    internal static bool IsToken(ReadOnlySpan<char> value) => !value.IsEmpty && !value.ContainsAnyExcept(TokenCodePoints);

    // Token validation has already restricted these characters to ASCII.
    internal static string LowercaseToken(ReadOnlySpan<char> token) =>
        string.Create(token.Length, token, static (destination, source) => Ascii.ToLower(source, destination, out _));

    private static bool IsQuotedStringTokens(string value)
    {
        foreach (char ch in value)
        {
            if (ch != '\t' && (ch < 0x20 || ch == 0x7F || ch > 0xFF))
            {
                return false;
            }
        }

        return true;
    }

    // Fetch "collect an HTTP quoted string" with the extract-value flag set.
    private static string CollectQuotedString(ReadOnlySpan<char> input, ref int position)
    {
        StringBuilder? value = null;
        position++;
        while (true)
        {
            var remaining = input[position..];
            var stop = remaining.IndexOfAny('"', '\\');
            if (stop < 0 || remaining[stop] == '"' || stop == remaining.Length - 1)
            {
                var quoted = stop < 0 || remaining[stop] != '"' ? remaining : remaining[..stop];
                position += stop < 0 ? remaining.Length : stop + 1;
                return value is null ? quoted.ToString() : value.Append(quoted).ToString();
            }

            (value ??= new StringBuilder()).Append(remaining[..stop]).Append(remaining[stop + 1]);
            position += stop + 2;
        }
    }
}
