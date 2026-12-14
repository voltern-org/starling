// SPDX-License-Identifier: Apache-2.0
using System.Buffers;

namespace Starling.Common.Text;

/// <summary>UTF-16 validation and repair for ECMAScript strings and Web IDL USVString.</summary>
public static class Utf16
{
    private static readonly SearchValues<char> Surrogates = CreateSurrogateSearch();

    private static SearchValues<char> CreateSurrogateSearch()
    {
        Span<char> range = stackalloc char[0x800];
        for (int i = 0; i < range.Length; i++)
        {
            range[i] = (char)('\uD800' + i);
        }
        return SearchValues.Create(range);
    }

    public static bool IsWellFormed(ReadOnlySpan<char> text) => FirstUnpaired(text) < 0;

    /// <summary>Returns the original string if valid. Replaces each unpaired surrogate with U+FFFD.</summary>
    public static string ToWellFormed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int first = FirstUnpaired(text);
        if (first < 0)
        {
            return text;
        }

        return string.Create(text.Length, (text, first), static (destination, state) =>
        {
            state.text.CopyTo(destination);
            for (int i = state.first; i >= 0; i = FindUnpaired(destination, i + 1))
            {
                destination[i] = '\uFFFD';
            }
        });
    }

    private static int FirstUnpaired(ReadOnlySpan<char> text)
    {
        int first = text.IndexOfAny(Surrogates);
        return first < 0 ? -1 : FindUnpaired(text, first);
    }

    // After the first surrogate, scan pairs directly. Malformed strings can
    // have an unpaired surrogate at every position.
    private static int FindUnpaired(ReadOnlySpan<char> text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            if (char.IsSurrogate(text[i]))
            {
                if (i + 1 == text.Length || !char.IsSurrogatePair(text[i], text[i + 1]))
                {
                    return i;
                }
                i++;
            }
        }
        return -1;
    }
}
