// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

/// <summary>
/// CSS Text 3 §2.1 <c>text-transform</c>: the text a run renders. Uppercase
/// and capitalize use the full case mappings that change a string's length,
/// such as <c>ß</c> to <c>SS</c>, so script geometry can map each rendered
/// character back to the source character it came from.
/// </summary>
public static class TextTransforms
{
    private static readonly System.Buffers.SearchValues<char> LineControls = System.Buffers.SearchValues.Create("\r\v\f\u0085");

    /// <summary>
    /// <paramref name="text"/> as <paramref name="style"/>'s <c>text-transform</c>
    /// renders it. When <paramref name="sourceIndex"/> is given, it is cleared
    /// and receives, for each character of the result, the index of the
    /// character of <paramref name="text"/> it came from.
    /// </summary>
    public static string Apply(string text, ComputedStyle? style, List<int>? sourceIndex = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        // CSS Text 3 §4: DOM carriage returns act as spaces. The other
        // line-control characters need visible symbols before shaping.
        if (text.AsSpan().IndexOfAny(LineControls) >= 0)
        {
            text = string.Create(text.Length, text, static (output, source) =>
            {
                for (var i = 0; i < source.Length; i++)
                {
                    output[i] = source[i] switch
                    {
                        '\r' => ' ',
                        '\v' => '\u240B',
                        '\f' => '\u240C',
                        '\u0085' => '\u2424',
                        _ => source[i],
                    };
                }
            });
        }
        sourceIndex?.Clear();
        var kind = style?.Get(PropertyId.TextTransform) is CssKeyword { Name: var name } ? name : null;
        if (kind is not ("uppercase" or "lowercase" or "capitalize"))
        {
            AppendIdentity(sourceIndex, text.Length);
            return text;
        }

        if (kind == "lowercase")
        {
            AppendIdentity(sourceIndex, text.Length);
            return text.ToLowerInvariant();
        }

        StringBuilder? changed = null;
        var atWordStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            // Null when the character renders unchanged.
            string? replacement;
            if (kind == "uppercase")
            {
                replacement = FullUppercase(c);
            }
            else if (char.IsWhiteSpace(c))
            {
                atWordStart = true;
                replacement = null;
            }
            else
            {
                replacement = atWordStart && char.IsLetter(c) ? FullTitlecase(c) : null;
                atWordStart = false;
            }

            if (replacement is null)
            {
                changed?.Append(c);
                sourceIndex?.Add(i);
                continue;
            }

            changed ??= new StringBuilder(text.Length + 4).Append(text, 0, i);
            changed.Append(replacement);
            for (var k = 0; k < replacement.Length; k++)
            {
                sourceIndex?.Add(i);
            }
        }

        return changed?.ToString() ?? text;
    }

    /// <summary>
    /// <paramref name="text"/> with <paramref name="style"/>'s <c>text-transform</c>
    /// applied one character for one, using simple case mappings, so offsets
    /// into the result index <paramref name="text"/> directly.
    /// </summary>
    public static string ApplyKeepingLength(string text, ComputedStyle? style)
    {
        ArgumentNullException.ThrowIfNull(text);
        switch (style?.Get(PropertyId.TextTransform) is CssKeyword { Name: var name } ? name : null)
        {
            case "uppercase":
                return text.ToUpperInvariant();
            case "lowercase":
                return text.ToLowerInvariant();
            case "capitalize":
                var chars = text.ToCharArray();
                var atWordStart = true;
                for (var i = 0; i < chars.Length; i++)
                {
                    if (char.IsWhiteSpace(chars[i]))
                    {
                        atWordStart = true;
                    }
                    else
                    {
                        if (atWordStart && char.IsLetter(chars[i]))
                        {
                            chars[i] = char.ToUpperInvariant(chars[i]);
                        }

                        atWordStart = false;
                    }
                }

                return new string(chars);
            default:
                return text;
        }
    }

    private static void AppendIdentity(List<int>? sourceIndex, int length)
    {
        if (sourceIndex is null)
        {
            return;
        }

        for (var i = 0; i < length; i++)
        {
            sourceIndex.Add(i);
        }
    }

    // Unicode SpecialCasing.txt unconditional mappings that change length.
    private static string? FullUppercase(char c) => c switch
    {
        'ß' => "SS",
        'ŉ' => "ʼN",
        'ﬀ' => "FF",
        'ﬁ' => "FI",
        'ﬂ' => "FL",
        'ﬃ' => "FFI",
        'ﬄ' => "FFL",
        'ﬅ' or 'ﬆ' => "ST",
        _ => char.ToUpperInvariant(c) is var upper && upper != c ? upper.ToString() : null,
    };

    private static string? FullTitlecase(char c) => c switch
    {
        'ß' => "Ss",
        'ŉ' => "ʼN",
        'ﬀ' => "Ff",
        'ﬁ' => "Fi",
        'ﬂ' => "Fl",
        'ﬃ' => "Ffi",
        'ﬄ' => "Ffl",
        'ﬅ' or 'ﬆ' => "St",
        _ => char.ToUpperInvariant(c) is var upper && upper != c ? upper.ToString() : null,
    };
}
