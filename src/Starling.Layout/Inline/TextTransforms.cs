// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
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
    private static readonly SearchValues<char> LineControls = SearchValues.Create("\r\v\f\u0085");

    /// <summary>
    /// <paramref name="text"/> as <paramref name="style"/>'s <c>text-transform</c>
    /// renders it. When <paramref name="sourceIndex"/> is given, it is cleared
    /// and receives, for each character of the result, the index of the
    /// character of <paramref name="text"/> it came from.
    /// </summary>
    public static string Apply(string text, ComputedStyle? style, List<int>? sourceIndex = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        sourceIndex?.Clear();
        var kind = style?.Get(PropertyId.TextTransform) is CssKeyword { Name: var name } ? name : null;
        var controls = text.AsSpan().ContainsAny(LineControls);
        if (kind == "capitalize" || (kind == "uppercase" && (controls || !Ascii.IsValid(text))))
        {
            return ChangeCase(text, kind == "capitalize", controls, sourceIndex);
        }

        AppendIdentity(sourceIndex, text.Length);
        if (!controls)
        {
            return kind switch
            {
                "uppercase" => text.ToUpperInvariant(),
                "lowercase" => text.ToLowerInvariant(),
                _ => text,
            };
        }

        return string.Create(text.Length, (text, lower: kind == "lowercase"), static (output, state) =>
        {
            if (state.lower)
            {
                state.text.AsSpan().ToLowerInvariant(output);
            }
            else
            {
                state.text.CopyTo(output);
            }

            for (var i = output.IndexOfAny(LineControls); i >= 0;)
            {
                output[i] = NormalizeControl(output[i]);
                var next = output[(i + 1)..].IndexOfAny(LineControls);
                i = next < 0 ? -1 : i + 1 + next;
            }
        });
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
                return Capitalize(text);
            default:
                return text;
        }
    }

    // CSS Text 3 §4: carriage returns act as spaces. The other controls
    // become visible symbols before word boundaries are determined.
    private static char NormalizeControl(char c) => c switch
    {
        '\r' => ' ',
        '\v' => '\u240B',
        '\f' => '\u240C',
        '\u0085' => '\u2424',
        _ => c,
    };

    private static string Capitalize(string text)
    {
        var atWordStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (atWordStart && char.IsLetter(c) && char.ToUpperInvariant(c) != c)
            {
                return string.Create(text.Length, (text, i), static (output, state) =>
                {
                    state.text.CopyTo(output);
                    var atWordStart = true;
                    for (var j = state.i; j < output.Length; j++)
                    {
                        var c = output[j];
                        if (atWordStart && char.IsLetter(c))
                        {
                            output[j] = char.ToUpperInvariant(c);
                        }
                        atWordStart = char.IsWhiteSpace(c);
                    }
                });
            }
            atWordStart = char.IsWhiteSpace(c);
        }
        return text;
    }

    private static string ChangeCase(string text, bool title, bool controls, List<int>? sourceIndex)
    {
        // Count only the length-changing mappings. For title case only
        // the first character after a normalized separator can expand.
        var length = text.Length;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] >= 'ß' && Expansion(text[i], title) is { } expansion
                && (!title || i == 0 || char.IsWhiteSpace(NormalizeControl(text[i - 1]))))
            {
                length = checked(length + expansion.Length - 1);
            }
        }

        if (length == text.Length)
        {
            AppendIdentity(sourceIndex, length);
            if (!controls && title)
            {
                return Capitalize(text);
            }
            sourceIndex = null;
        }
        else
        {
            sourceIndex?.EnsureCapacity(length);
        }

        return string.Create(length, (text, title, sourceIndex), static (output, state) =>
        {
            var next = 0;
            var atWordStart = true;
            for (var i = 0; i < state.text.Length; i++)
            {
                var c = NormalizeControl(state.text[i]);
                var convert = !state.title || (atWordStart && char.IsLetter(c));
                atWordStart = char.IsWhiteSpace(c);
                if (convert && c >= 'ß' && Expansion(c, state.title) is { } expansion)
                {
                    foreach (var mapped in expansion)
                    {
                        output[next++] = mapped;
                        state.sourceIndex?.Add(i);
                    }
                }
                else
                {
                    output[next++] = convert ? char.ToUpperInvariant(c) : c;
                    state.sourceIndex?.Add(i);
                }
            }
        });
    }

    private static void AppendIdentity(List<int>? sourceIndex, int length)
    {
        if (sourceIndex is null)
        {
            return;
        }

        sourceIndex.EnsureCapacity(length);
        for (var i = 0; i < length; i++)
        {
            sourceIndex.Add(i);
        }
    }

    // Unicode SpecialCasing.txt unconditional mappings that change length.
    private static string? Expansion(char c, bool title) => c switch
    {
        'ß' => title ? "Ss" : "SS",
        'ŉ' => "ʼN",
        'ﬀ' => title ? "Ff" : "FF",
        'ﬁ' => title ? "Fi" : "FI",
        'ﬂ' => title ? "Fl" : "FL",
        'ﬃ' => title ? "Ffi" : "FFI",
        'ﬄ' => title ? "Ffl" : "FFL",
        'ﬅ' or 'ﬆ' => title ? "St" : "ST",
        _ => null,
    };
}
