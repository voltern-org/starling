// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Common.Canvas;
using Starling.Common.Text;
using Starling.Css.FontLoading;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>The font sizes relative canvas font sizes resolve against.</summary>
/// <param name="FontSizePx">The base for <c>em</c>, percentages, <c>larger</c> and <c>smaller</c>.</param>
/// <param name="RootFontSizePx">The base for <c>rem</c>.</param>
public readonly record struct CanvasFontBase(double FontSizePx, double RootFontSizePx)
{
    /// <summary>HTML §4.12.5.1.10: the bases of a canvas without a computed
    /// style, whose default font is 10px.</summary>
    public static CanvasFontBase Default { get; } = new(10, 16);

    internal double Weight { get; init; } = FontWeightValue.Normal;
    internal Func<string, double?>? UnitSize { get; init; }
}

/// <summary>A parsed canvas <c>font</c> value and its serialization.</summary>
public sealed record CanvasFontValue(CanvasFont Font, string Serialized)
{
    public static CanvasFontValue Default { get; } = new(new CanvasFont(["sans-serif"], 10, FontSelection.Default), "10px sans-serif");

    internal string? StyleKeyword { get; init; }
    internal string? WeightKeyword { get; init; }
    internal string SizeAndFamily { get; init; } = Serialized;
    internal CanvasFontStretch Stretch { get; init; }
    internal CanvasFontVariantCaps Variant { get; init; }

    internal string? VariantKeyword => Variant switch
    {
        CanvasFontVariantCaps.SmallCaps => "small-caps",
        CanvasFontVariantCaps.AllSmallCaps => "all-small-caps",
        CanvasFontVariantCaps.PetiteCaps => "petite-caps",
        CanvasFontVariantCaps.AllPetiteCaps => "all-petite-caps",
        CanvasFontVariantCaps.Unicase => "unicase",
        CanvasFontVariantCaps.TitlingCaps => "titling-caps",
        _ => null,
    };

    // Index by the CanvasFontStretch enum. The CSS font matcher owns the percentages.
    private static readonly string[] StretchKeywords =
    [
        "normal", "ultra-condensed", "extra-condensed", "condensed", "semi-condensed",
        "semi-expanded", "expanded", "extra-expanded", "ultra-expanded",
    ];

    internal static CanvasFontStretch? ParseStretch(string keyword)
    {
        var index = Array.IndexOf(StretchKeywords, keyword);
        return index < 0 ? null : (CanvasFontStretch)index;
    }

    internal CanvasFontValue WithStyles(CanvasFontStretch stretch, CanvasFontVariantCaps variant)
    {
        var width = StretchKeywords[(int)stretch];
        var percent = ComputedFontSelection.StretchKeywordPercent(width) ?? 100f;
        var serialized = new StringBuilder();
        if (StyleKeyword is not null)
        {
            serialized.Append(StyleKeyword).Append(' ');
        }
        if (variant == CanvasFontVariantCaps.SmallCaps)
        {
            serialized.Append("small-caps ");
        }
        if (WeightKeyword is not null)
        {
            serialized.Append(WeightKeyword).Append(' ');
        }
        if (stretch != CanvasFontStretch.Normal)
        {
            serialized.Append(width).Append(' ');
        }
        return this with
        {
            Font = Font.Selection.Width == percent ? Font : Font with { Selection = Font.Selection with { Width = percent } },
            Serialized = serialized.Append(SizeAndFamily).ToString(),
            Stretch = stretch,
            Variant = variant,
        };
    }
}

/// <summary>A CSS spacing length and its serialization.</summary>
public sealed record CanvasSpacingValue(double Pixels, string Serialized)
{
    public static CanvasSpacingValue Zero { get; } = new(0, "0px");

    // The specified length survives changes to the font, including size zero.
    internal CssLength? Relative { get; init; }

    internal double Resolve(double fontSize) =>
        Relative is null ? Pixels : CanvasCssSyntax.LengthInPixels(Relative, CanvasFontBase.Default with { FontSizePx = fontSize });
}

/// <summary>
/// The CSS syntax that canvas attributes take. A canvas that is not being
/// rendered resolves relative font sizes against the default
/// <c>10px sans-serif</c>, as HTML §4.12.5.1.10 requires, and this context
/// always uses that default.
/// </summary>
public static class CanvasCssSyntax
{
    /// <summary>Parses a CSS color, resolving currentcolor on demand.</summary>
    public static bool TryParseColor(string text, Func<CanvasColor> currentColor, out CanvasColor color)
    {
        ArgumentNullException.ThrowIfNull(currentColor);
        bool valid = TryParsePaintColor(text, () => (ToCssColor(currentColor()), false, null), out var parsed);
        color = CanvasColors.Paint(parsed, default);
        return valid;
    }

    internal static bool TryParsePaintColor(string text,
        Func<(CssColor Current, bool Dark, CssResolutionContext? Lengths)>? getStyle, out CssColor color)
    {
        ArgumentNullException.ThrowIfNull(text);
        var values = Significant(new CssParser(text).ParseComponentValueList());
        var resolved = values.Count == 1 ? ColorParser.ResolveColor(values, getStyle) : null;
        color = resolved ?? CssColor.Black;
        return resolved is not null;
    }

    internal static (CssColor Current, bool Dark, CssResolutionContext? Lengths) ColorContext(CanvasElementStyle? style)
    {
        if (style is null)
        {
            return (CssColor.Black, false, null);
        }

        CssColor current = style.ColorText is { Length: > 0 } computed
            && CssValueParser.Parse(new CssParser(computed).ParseComponentValueList()) is CssColor full
                ? full : ToCssColor(style.Color);
        var lengths = CssResolutionContext.Default with
        {
            FontSizePx = style.FontSizePx,
            RootFontSizePx = style.RootFontSizePx,
        };
        return (current, style.UsesDarkColorScheme, lengths);
    }

    private static CssColor ToCssColor(CanvasColor color)
        => new(color.R, color.G, color.B, (byte)Math.Round(color.Alpha * 255));

    /// <summary>HTML §4.12.5.1.4: <c>#rrggbb</c> for an opaque color,
    /// otherwise <c>rgba(r, g, b, a)</c>.</summary>
    public static string SerializeColor(CanvasColor color)
    {
        var alpha = (int)Math.Round(color.Alpha * 255);
        if (alpha == 255)
        {
            return string.Create(CultureInfo.InvariantCulture, $"#{color.R:x2}{color.G:x2}{color.B:x2}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"rgba({color.R}, {color.G}, {color.B}, {SerializeAlpha(alpha)})");
    }

    /// <summary>Parses a CSS <c>font</c> shorthand value as canvas accepts it.
    /// Relative sizes resolve against <paramref name="fontBase"/>, which runs
    /// only for such a size. Returns null for a value that is not valid, which
    /// the setter ignores.</summary>
    public static CanvasFontValue? ParseFont(string text, Func<CanvasFontBase> fontBase)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(fontBase);
        var values = Significant(new CssParser(text).ParseComponentValueList());
        string? style = null, variant = null, weightText = null;
        CanvasFontStretch? stretch = null;
        var weight = 400f;
        var slope = FontStyleRequest.Normal;
        var index = 0;
        double size = -1;
        for (; index < values.Count; index++)
        {
            if (TryFontSize(values[index], fontBase, out size))
            {
                break;
            }

            switch (values[index])
            {
                case CssTokenValue { Token.Type: CssTokenType.Ident } token:
                    var keyword = token.Token.Value.ToLowerInvariant();
                    if (keyword == "normal")
                    {
                        continue;
                    }

                    if (keyword == "italic" && style is null)
                    {
                        style = keyword;
                        slope = FontStyleRequest.Italic;
                    }
                    else if (keyword == "oblique" && style is null)
                    {
                        // CSS Fonts 4 §2.4: oblique takes an optional angle.
                        style = keyword;
                        slope = FontStyleRequest.Oblique(FontStyleRequest.DefaultObliqueAngle);
                        if (index + 1 < values.Count && ObliqueAngle(values[index + 1]) is { } angle)
                        {
                            slope = FontStyleRequest.Oblique(angle.Degrees);
                            style = angle.Degrees == FontStyleRequest.DefaultObliqueAngle ? keyword : $"oblique {angle.Serialized}";
                            index++;
                        }
                    }
                    else if (keyword == "small-caps" && variant is null)
                    {
                        variant = keyword;
                    }
                    else if (keyword is "bold" or "bolder" or "lighter" && weightText is null)
                    {
                        weight = keyword == "bold" ? (float)FontWeightValue.Bold
                            : (float)(FontWeightValue.Compute(new CssKeyword(keyword), fontBase().Weight) ?? FontWeightValue.Normal);
                        weightText = keyword == "bold" ? "bold" : weight == FontWeightValue.Normal ? null : FormatNumber(weight);
                    }
                    else if (stretch is null && CanvasFontValue.ParseStretch(keyword) is { } width)
                    {
                        stretch = width;
                    }
                    else
                    {
                        return null;
                    }

                    break;
                case CssTokenValue { Token.Type: CssTokenType.Number } number when weightText is null && number.Token.Number is >= 1 and <= 1000:
                    weight = (float)number.Token.Number;
                    weightText = weight == 400f ? null : FormatNumber(number.Token.Number);
                    break;
                default:
                    return null;
            }
        }

        if (size < 0 || index >= values.Count)
        {
            return null;
        }

        index++;
        if (index < values.Count && values[index] is CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '/' } })
        {
            // The line height is valid but has no effect on canvas text.
            if (index + 1 >= values.Count || !IsLineHeight(values[index + 1]))
            {
                return null;
            }

            index += 2;
        }

        var families = ParseFamilies(values, index);
        if (families is null)
        {
            return null;
        }

        var sizeAndFamily = new StringBuilder().Append(FormatNumber(size)).Append("px ")
            .AppendJoin(", ", families.Select(f => f.Serialized)).ToString();
        var font = new CanvasFont([.. families.Select(f => f.Name)], size, new FontSelection(weight, 100f, slope));
        var parsed = new CanvasFontValue(font, sizeAndFamily) { StyleKeyword = style, WeightKeyword = weightText };
        return parsed.WithStyles(stretch ?? CanvasFontStretch.Normal,
            variant is null ? CanvasFontVariantCaps.Normal : CanvasFontVariantCaps.SmallCaps);
    }

    /// <summary>Parses a CSS length for canvas letter or word spacing.</summary>
    public static CanvasSpacingValue? ParseSpacing(string text, double fontSize)
    {
        ArgumentNullException.ThrowIfNull(text);
        var values = Significant(new CssParser(text).ParseComponentValueList());
        if (values.Count != 1 || values[0] is not CssTokenValue token)
        {
            return null;
        }

        if (token.Token.Type == CssTokenType.Number && token.Token.Number == 0)
        {
            return CanvasSpacingValue.Zero;
        }

        if (token.Token.Type != CssTokenType.Dimension || CssValueParser.Parse(values) is not CssLength length)
        {
            return null;
        }

        var pixels = LengthInPixels(length, CanvasFontBase.Default with { FontSizePx = fontSize });
        return double.IsFinite(pixels)
            ? new CanvasSpacingValue(pixels, length.ToString()) { Relative = length.Unit.IsAbsolute() ? null : length }
            : null;
    }

    internal static double LengthInPixels(CssLength length, CanvasFontBase fontBase)
    {
        if (length.Unit.IsAbsolute())
        {
            return length.Unit.AbsoluteToPx(length.Value);
        }
        if (fontBase.UnitSize?.Invoke(length.Unit.ToCssText()) is { } unitSize)
        {
            return length.Value * unitSize;
        }
        return CssCalcResolver.ResolveToPx(length, CssResolutionContext.Default with
        {
            FontSizePx = fontBase.FontSizePx,
            RootFontSizePx = fontBase.RootFontSizePx,
            XHeightPx = fontBase.FontSizePx * .5,
            ZeroAdvancePx = fontBase.FontSizePx * .5,
            CapHeightPx = fontBase.FontSizePx * .7,
            IcAdvancePx = fontBase.FontSizePx,
            LineHeightPx = fontBase.FontSizePx * 1.2,
            RootLineHeightPx = fontBase.RootFontSizePx * 1.2,
        });
    }

    private static List<CssComponentValue> Significant(IReadOnlyList<CssComponentValue> values)
    {
        var result = new List<CssComponentValue>(values.Count);
        foreach (var value in values)
        {
            if (value is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static bool TryFontSize(CssComponentValue value, Func<CanvasFontBase> fontBase, out double size)
    {
        size = -1;
        if (value is not CssTokenValue token)
        {
            return false;
        }

        switch (token.Token.Type)
        {
            case CssTokenType.Number when token.Token.Number == 0:
                size = 0;
                return true;
            case CssTokenType.Dimension when CssValueParser.Parse([token]) is CssLength length:
                size = LengthInPixels(length, length.Unit.IsAbsolute() ? CanvasFontBase.Default : fontBase());
                return size >= 0 && double.IsFinite(size);
            case CssTokenType.Percentage when token.Token.Number >= 0:
                size = fontBase().FontSizePx * token.Token.Number / 100;
                return true;
            case CssTokenType.Ident:
                size = token.Token.Value.ToLowerInvariant() switch
                {
                    "xx-small" => 9,
                    "x-small" => 10,
                    "small" => 13,
                    "medium" or "math" => 16,
                    "large" => 18,
                    "x-large" => 24,
                    "xx-large" => 32,
                    "xxx-large" => 48,
                    "smaller" => fontBase().FontSizePx / 1.2,
                    "larger" => fontBase().FontSizePx * 1.2,
                    _ => -1,
                };
                return size >= 0;
            default:
                return false;
        }
    }

    private static bool IsLineHeight(CssComponentValue value) => value is CssTokenValue token && token.Token.Type switch
    {
        CssTokenType.Number or CssTokenType.Percentage => token.Token.Number >= 0,
        CssTokenType.Dimension => token.Token.Number >= 0 && CssValueParser.Parse([token]) is CssLength,
        CssTokenType.Ident => string.Equals(token.Token.Value, "normal", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    // An <angle> from -90deg to 90deg, as font-style: oblique accepts.
    private static (float Degrees, string Serialized)? ObliqueAngle(CssComponentValue value)
    {
        if (value is not CssTokenValue { Token.Type: CssTokenType.Dimension } token)
        {
            return null;
        }

        double? degrees = token.Token.Unit.ToLowerInvariant() switch
        {
            "deg" => token.Token.Number,
            "grad" => token.Token.Number * 0.9,
            "rad" => token.Token.Number * 180 / Math.PI,
            "turn" => token.Token.Number * 360,
            _ => null,
        };
        return degrees is >= -90 and <= 90 ? ((float)degrees.Value, FormatNumber(degrees.Value) + "deg") : null;
    }

    private static List<(string Name, string Serialized)>? ParseFamilies(List<CssComponentValue> values, int index)
    {
        var families = new List<(string, string)>();
        var words = new List<string>();
        for (var i = index; i <= values.Count; i++)
        {
            if (i == values.Count || values[i] is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                if (words.Count == 0)
                {
                    return null;
                }

                var name = string.Join(' ', words);
                if (words.Count == 1 && name.ToLowerInvariant() is "inherit" or "initial" or "unset" or "default" or "revert" or "revert-layer" or "revert-rule")
                {
                    return null;
                }

                if (words.Count == 1)
                {
                    name = ComputedFontSelection.GenericFamilyKeyword(name) ?? name;
                }
                families.Add((name, name));
                words.Clear();
                continue;
            }

            switch (values[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Ident } ident:
                    words.Add(ident.Token.Value);
                    break;
                case CssTokenValue { Token.Type: CssTokenType.String } quoted when words.Count == 0:
                    families.Add((quoted.Token.Value, Quote(quoted.Token.Value)));
                    if (i + 1 < values.Count && values[i + 1] is not CssTokenValue { Token.Type: CssTokenType.Comma })
                    {
                        return null;
                    }

                    i++;
                    break;
                default:
                    return null;
            }
        }

        return families.Count == 0 ? null : families;
    }

    private static string Quote(string name) => "\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    // CSS Color 4 §15.2: the shortest of two or three decimals that maps back
    // to the same 8-bit alpha.
    private static string SerializeAlpha(int alpha)
    {
        var twoDigits = Math.Round(alpha / 255.0, 2);
        var value = (int)Math.Round(twoDigits * 255) == alpha ? twoDigits : Math.Round(alpha / 255.0, 3);
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string FormatNumber(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
