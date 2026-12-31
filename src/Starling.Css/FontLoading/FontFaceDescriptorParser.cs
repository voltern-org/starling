// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Starling.Common.Text;
using Starling.Css.Cssom;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.FontLoading;

/// <summary>
/// Parses <c>@font-face</c> descriptor values with the CSS Fonts 4 §4
/// grammars and serializes the parsed value (CSS Font Loading 3 §2: "set
/// the attribute to the serialization of the parsed value").
/// </summary>
public static class FontFaceDescriptorParser
{
    private static readonly FrozenSet<string> s_widthKeywords = new[]
    {
        "ultra-condensed", "extra-condensed", "condensed", "semi-condensed", "normal",
        "semi-expanded", "expanded", "extra-expanded", "ultra-expanded",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_displayKeywords = new[]
    {
        "auto", "block", "swap", "fallback", "optional",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // <custom-ident> excludes the CSS-wide keywords and `default`. A family
    // name also excludes the generic families (CSS Fonts 4 §4.2).
    private static readonly FrozenSet<string> s_reservedFamilyIdents = new[]
    {
        "initial", "inherit", "unset", "revert", "revert-layer", "revert-rule", "default",
        "serif", "sans-serif", "cursive", "fantasy", "monospace", "system-ui", "emoji", "math", "fangsong",
        "ui-serif", "ui-sans-serif", "ui-monospace", "ui-rounded",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The serialization of <paramref name="text"/> parsed as
    /// <paramref name="descriptor"/>, or null when it does not match the grammar.</summary>
    public static string? Parse(FontFaceDescriptor descriptor, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (descriptor == FontFaceDescriptor.UnicodeRange)
        {
            return UrangeParser.Canonicalize(text);
        }

        // The draft parses family as <family-name>, but Chrome, Firefox and
        // Safari keep any string, and pages rely on names such as
        // "Font Awesome 6 Free" that <family-name> rejects.
        if (descriptor == FontFaceDescriptor.Family)
        {
            return text;
        }

        return FontValueReader.Create(text) is { } reader ? Parse(descriptor, reader) : null;
    }

    /// <summary>The serialization of a descriptor other than family and
    /// unicode-range given as component values, or null when they do not
    /// match the grammar.</summary>
    internal static string? Parse(FontFaceDescriptor descriptor, IReadOnlyList<Parser.CssComponentValue> values) =>
        Parse(descriptor, FontValueReader.Over(values));

    private static string? Parse(FontFaceDescriptor descriptor, FontValueReader reader) => descriptor switch
    {
        FontFaceDescriptor.Style => Style(reader),
        FontFaceDescriptor.Weight => Weight(reader),
        FontFaceDescriptor.Stretch => Width(reader),
        FontFaceDescriptor.FeatureSettings => FeatureSettings(reader),
        FontFaceDescriptor.VariationSettings => VariationSettings(reader),
        FontFaceDescriptor.Display => Keyword(reader, s_displayKeywords),
        FontFaceDescriptor.AscentOverride or FontFaceDescriptor.DescentOverride or FontFaceDescriptor.LineGapOverride => MetricOverride(reader),
        _ => throw new ArgumentOutOfRangeException(nameof(descriptor)),
    };

    /// <summary>The family name that <paramref name="serialized"/> names, for
    /// matching: the string's value or the identifiers joined by one space.</summary>
    public static string FamilyNameOf(string serialized)
    {
        if (FontValueReader.Create(serialized) is not { } reader)
        {
            return serialized;
        }

        return ReadFamilyName(reader, allowGeneric: true) is { } name && reader.AtEnd ? name.Name : serialized;
    }

    /// <summary>The weight range of a serialized <c>font-weight</c>
    /// descriptor. <c>auto</c> is the initial range of the property.</summary>
    internal static FontRange WeightRange(string serialized)
    {
        var parts = serialized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return FontRange.Single(400f);
        }

        var first = WeightNumber(parts[0]);
        var second = parts.Length > 1 ? WeightNumber(parts[1]) : first;
        return new FontRange(first, second);

        static float WeightNumber(string part) => part.ToLowerInvariant() switch
        {
            "normal" => 400f,
            "bold" => 700f,
            _ => float.Parse(part, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>The width range of a serialized <c>font-stretch</c>
    /// descriptor, in percent.</summary>
    internal static FontRange WidthRange(string serialized)
    {
        var parts = serialized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return FontRange.Single(100f);
        }

        var first = WidthPercent(parts[0]);
        var second = parts.Length > 1 ? WidthPercent(parts[1]) : first;
        return new FontRange(first, second);
    }

    /// <summary>The percentage that a <c>font-stretch</c> keyword or
    /// percentage stands for (CSS Fonts 4 §2.3).</summary>
    public static float WidthPercent(string keywordOrPercent) => keywordOrPercent.ToLowerInvariant() switch
    {
        "ultra-condensed" => 50f,
        "extra-condensed" => 62.5f,
        "condensed" => 75f,
        "semi-condensed" => 87.5f,
        "normal" => 100f,
        "semi-expanded" => 112.5f,
        "expanded" => 125f,
        "extra-expanded" => 150f,
        "ultra-expanded" => 200f,
        var p => float.Parse(p.TrimEnd('%'), CultureInfo.InvariantCulture),
    };

    /// <summary>The slope of a serialized <c>font-style</c> descriptor.</summary>
    internal static FontFaceSlope SlopeOf(string serialized)
    {
        var parts = serialized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return FontFaceSlope.Upright;
        }

        switch (parts[0].ToLowerInvariant())
        {
            case "italic":
                return FontFaceSlope.Italic;
            case "oblique":
                var min = parts.Length > 1 ? (float)AngleDegrees(parts[1]) : FontStyleRequest.DefaultObliqueAngle;
                var max = parts.Length > 2 ? (float)AngleDegrees(parts[2]) : min;
                return FontFaceSlope.Oblique(new FontRange(min, max));
            default:
                return FontFaceSlope.Upright;
        }
    }

    internal sealed record ParsedFamily(string Name, bool Quoted, bool IsGeneric, string Serialized);

    /// <summary>Reads one <c>&lt;family-name&gt;</c>, or a generic family when
    /// <paramref name="allowGeneric"/> is set.</summary>
    internal static ParsedFamily? ReadFamilyName(FontValueReader reader, bool allowGeneric)
    {
        if (reader.PeekToken() is { Type: CssTokenType.String } quoted)
        {
            reader.Next();
            return new ParsedFamily(quoted.Value, Quoted: true, IsGeneric: false, SelectorSerializer.SerializeString(quoted.Value));
        }

        var idents = new List<string>();
        while (reader.PeekToken() is { Type: CssTokenType.Ident } ident)
        {
            reader.Next();
            idents.Add(ident.Value);
        }

        if (idents.Count == 0)
        {
            return null;
        }

        if (idents.Count == 1 && s_reservedFamilyIdents.Contains(idents[0]))
        {
            var generic = !IsCssWideOrDefault(idents[0]);
            return allowGeneric && generic
                ? new ParsedFamily(idents[0].ToLowerInvariant(), Quoted: false, IsGeneric: true, idents[0].ToLowerInvariant())
                : null;
        }

        foreach (var ident in idents)
        {
            if (IsCssWideOrDefault(ident))
            {
                return null;
            }
        }

        return new ParsedFamily(string.Join(' ', idents), Quoted: false, IsGeneric: false,
            string.Join(' ', idents.Select(SelectorSerializer.SerializeIdent)));
    }

    internal static bool IsCssWideOrDefault(string ident) =>
        Properties.PropertyRegistry.IsCssWideKeyword(ident) || ident.Equals("default", StringComparison.OrdinalIgnoreCase);

    // auto | normal | italic | oblique [ <angle [-90deg,90deg]>{1,2} ]?
    private static string? Style(FontValueReader reader)
    {
        foreach (var keyword in (ReadOnlySpan<string>)["auto", "normal", "italic"])
        {
            if (reader.TryKeyword(keyword))
            {
                return reader.AtEnd ? keyword : null;
            }
        }

        if (!reader.TryKeyword("oblique"))
        {
            return null;
        }

        var sb = new StringBuilder("oblique");
        for (var i = 0; i < 2 && reader.PeekToken() is { } token && TryAngle(token, out var degrees, out var text); i++)
        {
            if (degrees is < -90 or > 90)
            {
                return null;
            }

            reader.Next();
            sb.Append(' ').Append(text);
        }

        return reader.AtEnd ? sb.ToString() : null;
    }

    private static bool TryAngle(CssToken token, out double degrees, out string serialized)
    {
        degrees = 0;
        serialized = string.Empty;
        if (token.Type == CssTokenType.Number && token.Number == 0)
        {
            serialized = "0deg";
            return true;
        }

        if (token.Type != CssTokenType.Dimension)
        {
            return false;
        }

        var unit = token.Unit.ToLowerInvariant();
        double? converted = unit switch
        {
            "deg" => token.Number,
            "grad" => token.Number * 0.9,
            "rad" => token.Number * 180 / Math.PI,
            "turn" => token.Number * 360,
            _ => null,
        };
        if (converted is not { } value)
        {
            return false;
        }

        degrees = value;
        serialized = CssValueSerializer.SerializeNumber(token.Number) + unit;
        return true;
    }

    private static double AngleDegrees(string serialized)
    {
        var tokens = CssTokenizer.Tokenize(serialized);
        return tokens.Count > 0 && TryAngle(tokens[0], out var degrees, out _) ? degrees : 0;
    }

    // auto | <font-weight-absolute>{1,2}
    // <font-weight-absolute> = normal | bold | <number [1,1000]>
    private static string? Weight(FontValueReader reader)
    {
        if (reader.TryKeyword("auto"))
        {
            return reader.AtEnd ? "auto" : null;
        }

        var parts = new List<string>(2);
        while (parts.Count < 2 && !reader.AtEnd)
        {
            if (reader.TryKeyword("normal"))
            {
                parts.Add("normal");
            }
            else if (reader.TryKeyword("bold"))
            {
                parts.Add("bold");
            }
            else if (reader.PeekToken() is { Type: CssTokenType.Number, Number: >= 1 and <= 1000 } number)
            {
                reader.Next();
                parts.Add(CssValueSerializer.SerializeNumber(number.Number));
            }
            else
            {
                return null;
            }
        }

        return parts.Count > 0 && reader.AtEnd ? string.Join(' ', parts) : null;
    }

    // auto | <'font-width'>{1,2}; <'font-width'> = normal | <percentage [0,∞]> | <keyword>
    private static string? Width(FontValueReader reader)
    {
        if (reader.TryKeyword("auto"))
        {
            return reader.AtEnd ? "auto" : null;
        }

        var parts = new List<string>(2);
        while (parts.Count < 2 && reader.PeekToken() is { } token)
        {
            if (token.Type == CssTokenType.Ident && s_widthKeywords.Contains(token.Value))
            {
                parts.Add(token.Value.ToLowerInvariant());
            }
            else if (token.Type == CssTokenType.Percentage && token.Number >= 0)
            {
                parts.Add(CssValueSerializer.SerializeNumber(token.Number) + "%");
            }
            else
            {
                return null;
            }

            reader.Next();
        }

        return parts.Count > 0 && reader.AtEnd ? string.Join(' ', parts) : null;
    }

    // normal | <feature-tag-value>#
    // <feature-tag-value> = <opentype-tag> [ <integer [0,∞]> | on | off ]?
    private static string? FeatureSettings(FontValueReader reader)
    {
        if (reader.TryKeyword("normal"))
        {
            return reader.AtEnd ? "normal" : null;
        }

        var items = new List<string>();
        do
        {
            if (!TryTag(reader, out var tag))
            {
                return null;
            }

            var value = 1L;
            if (reader.TryKeyword("on"))
            {
                value = 1;
            }
            else if (reader.TryKeyword("off"))
            {
                value = 0;
            }
            else if (reader.PeekToken() is { Type: CssTokenType.Number } number)
            {
                if (!number.IsInteger || number.Number < 0)
                {
                    return null;
                }

                reader.Next();
                value = (long)Math.Min(number.Number, long.MaxValue);
            }

            items.Add(value == 1 ? tag : $"{tag} {value.ToString(CultureInfo.InvariantCulture)}");
        }
        while (reader.TryComma());

        return reader.AtEnd ? string.Join(", ", items) : null;
    }

    // normal | [ <opentype-tag> <number> ]#
    private static string? VariationSettings(FontValueReader reader)
    {
        if (reader.TryKeyword("normal"))
        {
            return reader.AtEnd ? "normal" : null;
        }

        var items = new List<string>();
        do
        {
            if (!TryTag(reader, out var tag) || reader.PeekToken() is not { Type: CssTokenType.Number } number)
            {
                return null;
            }

            reader.Next();
            items.Add($"{tag} {CssValueSerializer.SerializeNumber(number.Number)}");
        }
        while (reader.TryComma());

        return reader.AtEnd ? string.Join(", ", items) : null;
    }

    // <opentype-tag> is a <string> of exactly four characters in U+20–7E.
    private static bool TryTag(FontValueReader reader, out string serialized)
    {
        serialized = string.Empty;
        if (reader.PeekToken() is not { Type: CssTokenType.String } token || token.Value.Length != 4)
        {
            return false;
        }

        foreach (var c in token.Value)
        {
            if (c is < ' ' or > '~')
            {
                return false;
            }
        }

        reader.Next();
        serialized = SelectorSerializer.SerializeString(token.Value);
        return true;
    }

    // normal | <percentage [0,∞]>
    private static string? MetricOverride(FontValueReader reader)
    {
        if (!TryMetric(reader, sizeAdjust: false, out var value))
        {
            return null;
        }

        return value is { } percentage ? CssValueSerializer.SerializeNumber(percentage) + "%" : "normal";
    }

    internal static bool TryMetric(FontValueReader reader, bool sizeAdjust, out double? percentage)
    {
        percentage = null;
        if (!sizeAdjust && reader.TryKeyword("normal"))
        {
            return reader.AtEnd;
        }

        if (reader.PeekToken() is not { Type: CssTokenType.Percentage, Number: >= 0 } percent || !double.IsFinite(percent.Number))
        {
            return false;
        }
        reader.Next();
        percentage = percent.Number;
        return reader.AtEnd;
    }

    private static string? Keyword(FontValueReader reader, FrozenSet<string> keywords)
    {
        if (reader.PeekToken() is not { Type: CssTokenType.Ident } token || !keywords.Contains(token.Value))
        {
            return null;
        }

        reader.Next();
        return reader.AtEnd ? token.Value.ToLowerInvariant() : null;
    }

    /// <summary>The ranges of a canonical <c>unicode-range</c> serialization.</summary>
    internal static Css.FontFace.UnicodeRangeSet UnicodeRanges(string canonical)
    {
        var ranges = new List<(int, int)>();
        foreach (var part in canonical.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var body = part.AsSpan(2);
            var dash = body.IndexOf('-');
            var start = int.Parse(dash < 0 ? body : body[..dash], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var end = dash < 0 ? start : int.Parse(body[(dash + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            ranges.Add((start, end));
        }

        return new Css.FontFace.UnicodeRangeSet(ranges);
    }
}
