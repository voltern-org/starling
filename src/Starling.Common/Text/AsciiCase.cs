// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Text;

/// <summary>Infra ASCII case operations. They fold only A-Z, so non-ASCII
/// letters such as U+212A KELVIN SIGN or U+00C4 keep their case.</summary>
public static class AsciiCase
{
    /// <summary>Infra "ASCII lowercase". Returns <paramref name="value"/> itself when it has no A-Z.</summary>
    public static string Lowercase(string value) =>
        value.AsSpan().ContainsAnyInRange('A', 'Z')
            ? string.Create(value.Length, value, static (span, source) =>
            {
                for (var i = 0; i < source.Length; i++)
                {
                    span[i] = Lower(source[i]);
                }
            })
            : value;

    /// <summary>Infra "ASCII case-insensitive" match.</summary>
    public static bool EqualsIgnoreCase(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (Lower(a[i]) != Lower(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static bool StartsWithIgnoreCase(ReadOnlySpan<char> value, ReadOnlySpan<char> prefix) =>
        value.Length >= prefix.Length && EqualsIgnoreCase(value[..prefix.Length], prefix);

    public static bool EndsWithIgnoreCase(ReadOnlySpan<char> value, ReadOnlySpan<char> suffix) =>
        value.Length >= suffix.Length && EqualsIgnoreCase(value[^suffix.Length..], suffix);

    public static bool ContainsIgnoreCase(ReadOnlySpan<char> value, ReadOnlySpan<char> part)
    {
        for (var i = 0; i + part.Length <= value.Length; i++)
        {
            if (EqualsIgnoreCase(value.Slice(i, part.Length), part))
            {
                return true;
            }
        }

        return false;
    }

    private static char Lower(char ch) => ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch;
}
