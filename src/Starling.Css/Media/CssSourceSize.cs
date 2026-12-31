// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Media;

internal enum ImageSourceFit
{
    Width,
    Contain,
    Cover,
}

internal readonly record struct ImageSourceSize(double Width, double Height = 0, ImageSourceFit Fit = ImageSourceFit.Width);

/// <summary>HTML §4.8.4.3.11, parse a sizes attribute against the initial
/// viewport and font metrics. Functions and blocks keep their own commas.</summary>
internal static class CssSourceSize
{
    internal static ImageSourceSize Parse(string? sizes, MediaContext media, double initialFontSize, ImageSourceSize? autoSize)
    {
        if (string.IsNullOrEmpty(sizes))
        {
            return new ImageSourceSize(media.ViewportWidthPx);
        }

        var tokens = new CssParser(sizes).ParseComponentValueList();
        var lengths = MediaQueryEvaluator.LengthsForViewport(media);
        if (initialFontSize != lengths.FontSizePx)
        {
            var scale = initialFontSize / lengths.FontSizePx;
            lengths = lengths with
            {
                FontSizePx = initialFontSize,
                RootFontSizePx = initialFontSize,
                LineHeightPx = lengths.LineHeightPx * scale,
                RootLineHeightPx = lengths.RootLineHeightPx * scale,
                XHeightPx = lengths.XHeightPx * scale,
                CapHeightPx = lengths.CapHeightPx * scale,
                ZeroAdvancePx = lengths.ZeroAdvancePx * scale,
                IcAdvancePx = lengths.IcAdvancePx * scale,
            };
        }

        for (var start = 0; start < tokens.Count;)
        {
            var end = start;
            while (end < tokens.Count && tokens[end] is not CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                end++;
            }

            var first = start;
            start = end + 1;
            while (first < end && tokens[first] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                first++;
            }
            while (end > first && tokens[end - 1] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                end--;
            }

            if (end <= first)
            {
                continue;
            }

            if (autoSize.HasValue && first == end - 1 && tokens[first] is CssTokenValue
                { Token: { Type: CssTokenType.Ident, Value: var name } } && name.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                return autoSize.Value;
            }

            if (Length(tokens[end - 1], lengths) is not { } last)
            {
                continue;
            }
            var boundary = end - 1;
            var size = new ImageSourceSize(last);
            // A two-dimensional source size ends in a fit keyword and two
            // lengths. A media condition, if present, precedes all three.
            var beforeLast = Previous(tokens, first, boundary);
            var fit = Previous(tokens, first, beforeLast);
            if (fit >= first && tokens[fit] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } }
                && Fit(keyword) is { } mode && Length(tokens[beforeLast], lengths) is { } width)
            {
                boundary = fit;
                size = new ImageSourceSize(width, last, mode);
            }
            if (first == boundary || MediaQueryParser.ParseCondition(tokens, first, boundary) is { } condition
                && MediaQueryEvaluator.EvaluateCondition(condition,
                    feature => MediaQueryEvaluator.EvaluateFeature(feature, media, lengths)) == true)
            {
                return size;
            }
        }
        return new ImageSourceSize(media.ViewportWidthPx);
    }

    private static int Previous(IReadOnlyList<CssComponentValue> tokens, int start, int end)
    {
        while (--end >= start && tokens[end] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
        }
        return end;
    }

    private static ImageSourceFit? Fit(string keyword)
    {
        if (keyword.Equals("contain", StringComparison.OrdinalIgnoreCase))
        {
            return ImageSourceFit.Contain;
        }
        return keyword.Equals("cover", StringComparison.OrdinalIgnoreCase) ? ImageSourceFit.Cover : null;
    }

    private static double? Length(CssComponentValue token, CssResolutionContext context)
    {
        if (token is CssTokenValue { Token: { Type: CssTokenType.Number, Number: 0 } })
        {
            return 0;
        }

        if (token is CssTokenValue { Token: { Type: CssTokenType.Dimension, Number: >= 0 } dimension }
            && CssLengthUnitExtensions.TryParse(dimension.Unit, out var unit))
        {
            return CssCalcResolver.ToPx(dimension.Number, unit, context);
        }

        if (token is CssFunction function && MediaQueryParser.TryParseMath(function) is { } expression)
        {
            var resolved = expression is CssCalc calc
                ? CalcEvaluator.ToCssValue(CssCalcResolver.ResolveNode(calc.Expression, context)) : expression;
            if (resolved is CssLength length && double.IsFinite(length.Value))
            {
                // A math expression is range-clamped after evaluation.
                return Math.Max(0, CssCalcResolver.ResolveToPx(length, context));
            }
        }
        return null;
    }
}
