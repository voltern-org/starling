// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;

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

    internal static bool UsesTurkicCase(Element? element)
    {
        while (element is not null)
        {
            var language = element.GetAttributeNS("http://www.w3.org/XML/1998/namespace", "lang") ?? element.GetAttribute("lang");
            if (language is not null)
            {
                var separator = language.IndexOf('-');
                var primary = separator < 0 ? language.AsSpan() : language.AsSpan(0, separator);
                return primary.Equals("tr", StringComparison.OrdinalIgnoreCase) || primary.Equals("az", StringComparison.OrdinalIgnoreCase);
            }

            element = element.ParentNode is ShadowRoot shadow ? shadow.Host : element.ParentElement;
        }

        return false;
    }

    internal static string ApplyToRun(string text, ComputedStyle? style, TextBox run, bool keepLength)
    {
        if (style?.Get(PropertyId.TextTransform) is CssKeyword { Name: "uppercase" or "lowercase" or "capitalize" } transform
            && text.AsSpan().ContainsAny("iıIİ"))
        {
            var element = run.TextNode?.ParentElement;
            for (var box = run.Parent; element is null && box is not null; box = box.Parent)
            {
                element = box.Element;
            }

            if (UsesTurkicCase(element))
            {
                if (transform.Name != "lowercase")
                {
                    if (!keepLength)
                    {
                        return ChangeCase(text, transform.Name == "capitalize", text.AsSpan().ContainsAny(LineControls), null, turkic: true);
                    }

                    return transform.Name == "capitalize" ? Capitalize(text, turkic: true)
                        : text.Replace('i', 'İ').Replace('ı', 'I').ToUpperInvariant();
                }

                if (!keepLength)
                {
                    text = text.Replace("I\u0307", "İ", StringComparison.Ordinal);
                }

                text = text.Replace('I', 'ı').Replace('İ', 'i');
            }
        }

        return keepLength ? ApplyKeepingLength(text, style) : Apply(text, style);
    }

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
            return ChangeCase(text, kind == "capitalize", controls, sourceIndex, turkic: false);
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
                return Capitalize(text, turkic: false);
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

    private static char Upper(char c, bool turkic) => turkic && c is 'i' or 'ı'
        ? c == 'i' ? 'İ' : 'I'
        : char.ToUpperInvariant(c);

    private static string Capitalize(string text, bool turkic)
    {
        var atWordStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (atWordStart && char.IsLetter(c) && Upper(c, turkic) != c)
            {
                return string.Create(text.Length, (text, i, turkic), static (output, state) =>
                {
                    state.text.CopyTo(output);
                    var atWordStart = true;
                    for (var j = state.i; j < output.Length; j++)
                    {
                        var c = output[j];
                        if (atWordStart && char.IsLetter(c))
                        {
                            output[j] = Upper(c, state.turkic);
                        }
                        atWordStart = char.IsWhiteSpace(c);
                    }
                });
            }
            atWordStart = char.IsWhiteSpace(c);
        }
        return text;
    }

    private static string ChangeCase(string text, bool title, bool controls, List<int>? sourceIndex, bool turkic)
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
                return Capitalize(text, turkic);
            }
            sourceIndex = null;
        }
        else
        {
            sourceIndex?.EnsureCapacity(length);
        }

        return string.Create(length, (text, title, sourceIndex, turkic), static (output, state) =>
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
                    output[next++] = convert ? Upper(c, state.turkic) : c;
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
