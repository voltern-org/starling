using System.Runtime.CompilerServices;
using Starling.Css.Values;

namespace Starling.Css.Media;

// MQ5 §3-§17 evaluator. Pure function over (query, context).
public static class MediaQueryEvaluator
{
    public static bool Evaluate(MediaQueryList list, MediaContext ctx)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(ctx);
        if (list.Queries.Count == 0)
        {
            return true;
        }
        // Comma list = OR.
        foreach (var q in list.Queries)
        {
            if (Evaluate(q, ctx))
            {
                return true;
            }
        }

        return false;
    }

    public static bool Evaluate(MediaQuery query, MediaContext ctx)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(ctx);
        var typeMatch = MatchType(query.MediaType, ctx);
        bool? condition = query.Condition is null ? true : EvaluateCondition(query.Condition,
            feature => EvaluateFeature(feature, ctx, CssResolutionContext.Default));
        var result = typeMatch & condition;
        return (query.Modifier == MediaQueryModifier.Not ? !result : result) == true;
    }

    private static bool MatchType(string? mediaType, MediaContext ctx)
    {
        if (mediaType is null or "all")
        {
            return true;
        }

        return mediaType.Equals(ctx.MediaType, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool? EvaluateCondition(MediaCondition condition, Func<MediaFeature, bool?> evaluateFeature)
        => condition switch
        {
            MediaConditionFeature feature => evaluateFeature(feature.Feature),
            MediaConditionNot not => !EvaluateCondition(not.Inner, evaluateFeature),
            MediaConditionAnd and => EvaluateParts(and.Parts, evaluateFeature, all: true),
            MediaConditionOr or => EvaluateParts(or.Parts, evaluateFeature, all: false),
            _ => null,
        };

    private static bool? EvaluateParts(IReadOnlyList<MediaCondition> parts, Func<MediaFeature, bool?> evaluateFeature, bool all)
    {
        bool? result = all;
        foreach (var part in parts)
        {
            var value = EvaluateCondition(part, evaluateFeature);
            if (value == !all)
            {
                return value;
            }

            if (value is null)
            {
                result = null;
            }
        }

        return result;
    }

    internal static bool? EvaluateFeature(MediaFeature feat, MediaContext ctx, CssResolutionContext lengths)
        => feat switch
        {
            MediaFeatureBoolean b => EvaluateBoolean(b.Name, ctx),
            MediaFeaturePlain p => EvaluatePlain(p.Name, p.Value, ctx, lengths),
            MediaFeatureRange r => EvaluateRange(r, ctx, lengths),
            _ => null,
        };

    private static bool? EvaluateBoolean(string name, MediaContext ctx)
        => name switch
        {
            "width" => ctx.ViewportWidthPx > 0,
            "height" => ctx.ViewportHeightPx > 0,
            "orientation" or "color-gamut" or "display-mode" => true,
            "aspect-ratio" when ctx.VerticalContainer.HasValue => true,
            "color" => ctx.Color > 0,
            "monochrome" => ctx.Monochrome > 0,
            "hover" => ctx.Hover != Hover.None,
            "any-hover" => ctx.AnyHover != Hover.None,
            "pointer" => ctx.Pointer != Pointer.None,
            "any-pointer" => ctx.AnyPointer != Pointer.None,
            "grid" => false, // we render to a bitmap surface
            "scripting" => ctx.Scripting != Scripting.None,
            "update" => ctx.Update != UpdateFrequency.None,
            "prefers-reduced-motion" => ctx.ReducedMotion == ReducedMotion.Reduce,
            "prefers-reduced-transparency" => ctx.ReducedTransparency == ReducedTransparency.Reduce,
            "prefers-reduced-data" => ctx.ReducedData == ReducedData.Reduce,
            "prefers-contrast" => ctx.Contrast != Contrast.NoPreference,
            "prefers-color-scheme" => true,
            "forced-colors" => ctx.ForcedColors == ForcedColors.Active,
            "inverted-colors" => ctx.InvertedColors == InvertedColors.Inverted,
            _ => TryGetNumericContext(name, ctx, out var numeric) ? numeric != 0 : null,
        };

    private static bool? EvaluatePlain(string name, MediaFeatureValue? value, MediaContext ctx, CssResolutionContext lengths)
    {
        if (value is null)
        {
            return EvaluateBoolean(name, ctx);
        }

        // min-/max- prefixes are sugar for >= / <=.
        if (name.StartsWith("min-", StringComparison.OrdinalIgnoreCase))
        {
            return CompareNumeric(name[4..], value, ctx, lengths, RangeOp.GreaterOrEqual);
        }

        if (name.StartsWith("max-", StringComparison.OrdinalIgnoreCase))
        {
            return CompareNumeric(name[4..], value, ctx, lengths, RangeOp.LessOrEqual);
        }

        // discrete-keyword features
        return value is MediaFeatureIdent ident
            ? EvaluateKeyword(name, ident.Name, ctx)
            : CompareNumeric(name, value, ctx, lengths, RangeOp.Equal);
    }

    private static bool? EvaluateRange(MediaFeatureRange r, MediaContext ctx, CssResolutionContext lengths)
    {
        // double form: `v1 op1 name op2 v2` — treat as (name op1-rev v1) AND (name op2 v2)
        var first = r.V1 is null ? null : CompareNumeric(r.Name, r.V1, ctx, lengths, r.V2 is null ? r.Op1 : ReverseOp(r.Op1));
        if (r.V2 is null)
        {
            return first;
        }

        var second = CompareNumeric(r.Name, r.V2, ctx, lengths, r.Op2);
        return first.HasValue && second.HasValue ? first.Value && second.Value : null;
    }

    internal static RangeOp ReverseOp(RangeOp op) => op switch
    {
        RangeOp.Less => RangeOp.Greater,
        RangeOp.LessOrEqual => RangeOp.GreaterOrEqual,
        RangeOp.Greater => RangeOp.Less,
        RangeOp.GreaterOrEqual => RangeOp.LessOrEqual,
        _ => op,
    };

    private static bool? EvaluateKeyword(string name, string k, MediaContext ctx)
    {
        switch (name)
        {
            case "orientation":
                return k switch
                {
                    "portrait" => ctx.Orientation == Orientation.Portrait,
                    "landscape" => ctx.Orientation == Orientation.Landscape,
                    _ => null,
                };
            case "prefers-color-scheme":
                return k switch
                {
                    "dark" => ctx.PagePrefersDark,
                    "light" => !ctx.PagePrefersDark,
                    _ => null,
                };
            case "prefers-reduced-motion":
                return k switch
                {
                    "reduce" => ctx.ReducedMotion == ReducedMotion.Reduce,
                    "no-preference" => ctx.ReducedMotion == ReducedMotion.NoPreference,
                    _ => null,
                };
            case "prefers-contrast":
                return k switch
                {
                    "more" => ctx.Contrast == Contrast.More,
                    "less" => ctx.Contrast == Contrast.Less,
                    "custom" => ctx.Contrast == Contrast.Custom,
                    "no-preference" => ctx.Contrast == Contrast.NoPreference,
                    _ => null,
                };
            case "prefers-reduced-transparency":
                return k switch
                {
                    "reduce" => ctx.ReducedTransparency == ReducedTransparency.Reduce,
                    "no-preference" => ctx.ReducedTransparency == ReducedTransparency.NoPreference,
                    _ => null,
                };
            case "prefers-reduced-data":
                return k switch
                {
                    "reduce" => ctx.ReducedData == ReducedData.Reduce,
                    "no-preference" => ctx.ReducedData == ReducedData.NoPreference,
                    _ => null,
                };
            case "pointer":
                return MatchPointer(ctx.Pointer, k);
            case "any-pointer":
                return MatchPointer(ctx.AnyPointer, k);
            case "hover":
                return MatchHover(ctx.Hover, k);
            case "any-hover":
                return MatchHover(ctx.AnyHover, k);
            case "scripting":
                return k switch
                {
                    "none" => ctx.Scripting == Scripting.None,
                    "initial-only" => ctx.Scripting == Scripting.InitialOnly,
                    "enabled" => ctx.Scripting == Scripting.Enabled,
                    _ => null,
                };
            case "update":
                return k switch
                {
                    "none" => ctx.Update == UpdateFrequency.None,
                    "slow" => ctx.Update == UpdateFrequency.Slow,
                    "fast" => ctx.Update == UpdateFrequency.Fast,
                    _ => null,
                };
            case "color-gamut":
                return k switch
                {
                    "srgb" => ctx.ColorGamut is ColorGamut.Srgb or ColorGamut.P3 or ColorGamut.Rec2020,
                    "p3" => ctx.ColorGamut is ColorGamut.P3 or ColorGamut.Rec2020,
                    "rec2020" => ctx.ColorGamut == ColorGamut.Rec2020,
                    _ => null,
                };
            case "display-mode":
                return k switch
                {
                    "browser" => ctx.UsedDisplayMode == DisplayMode.Browser,
                    "standalone" => ctx.UsedDisplayMode == DisplayMode.Standalone,
                    "minimal-ui" => ctx.UsedDisplayMode == DisplayMode.MinimalUi,
                    "fullscreen" => ctx.UsedDisplayMode == DisplayMode.Fullscreen,
                    "picture-in-picture" => ctx.UsedDisplayMode == DisplayMode.PictureInPicture,
                    _ => null,
                };
            case "forced-colors":
                return k switch
                {
                    "active" => ctx.ForcedColors == ForcedColors.Active,
                    "none" => ctx.ForcedColors == ForcedColors.None,
                    _ => null,
                };
            case "inverted-colors":
                return k switch
                {
                    "inverted" => ctx.InvertedColors == InvertedColors.Inverted,
                    "none" => ctx.InvertedColors == InvertedColors.None,
                    _ => null,
                };
        }
        return null;
    }

    private static bool? MatchPointer(Pointer current, string keyword) => keyword switch
    {
        "none" => current == Pointer.None,
        "coarse" => current == Pointer.Coarse,
        "fine" => current == Pointer.Fine,
        _ => null,
    };

    private static bool? MatchHover(Hover current, string keyword) => keyword switch
    {
        "none" => current == Hover.None,
        "hover" => current == Hover.Hover,
        _ => null,
    };

    private static bool? CompareNumeric(string name, MediaFeatureValue value, MediaContext ctx, CssResolutionContext lengths, RangeOp op)
    {
        if (!TryGetNumericContext(name, ctx, out var contextValue))
        {
            return null;
        }

        var rhs = ResolveValue(name, value, ctx, lengths);
        if (double.IsNaN(rhs))
        {
            return null;
        }

        return op switch
        {
            RangeOp.Less => contextValue < rhs,
            RangeOp.LessOrEqual => contextValue <= rhs,
            RangeOp.Greater => contextValue > rhs,
            RangeOp.GreaterOrEqual => contextValue >= rhs,
            RangeOp.Equal => ApproxEquals(contextValue, rhs),
            _ => false,
        };
    }

    private static bool ApproxEquals(double a, double b)
        => Math.Abs(a - b) <= 1e-6 * Math.Max(1, Math.Max(Math.Abs(a), Math.Abs(b)));

    private static bool TryGetNumericContext(string name, MediaContext ctx, out double value)
    {
        switch (name)
        {
            case "width": value = ctx.ViewportWidthPx; return true;
            case "height": value = ctx.ViewportHeightPx; return true;
            case "inline-size" when ctx.VerticalContainer is bool verticalInline:
                value = verticalInline ? ctx.ViewportHeightPx : ctx.ViewportWidthPx;
                return true;
            case "block-size" when ctx.VerticalContainer is bool verticalBlock:
                value = verticalBlock ? ctx.ViewportWidthPx : ctx.ViewportHeightPx;
                return true;
            case "aspect-ratio": value = ctx.AspectRatio; return true;
            case "device-aspect-ratio": value = ctx.AspectRatio; return true;
            case "device-width": value = ctx.ViewportWidthPx; return true;
            case "device-height": value = ctx.ViewportHeightPx; return true;
            case "resolution": value = ctx.Resolution; return true;
            case "color": value = ctx.Color; return true;
            case "color-index": value = 0; return true;
            case "monochrome": value = ctx.Monochrome; return true;
            default: value = 0; return false;
        }
    }

    private static double ResolveValue(string featureName, MediaFeatureValue value, MediaContext ctx, CssResolutionContext lengths)
    {
        if (value is ContainerSizeExpression expression)
        {
            var resolved = CssCalcResolver.Resolve(expression.Value, ReferenceEquals(lengths, CssResolutionContext.Default)
                ? LengthsForViewport(ctx) : lengths);
            return resolved switch
            {
                CssLength length when featureName is "width" or "height" or "inline-size" or "block-size" => length.Value,
                CssNumber number when number.Value == 0 || featureName == "aspect-ratio" => number.Value,
                CssResolution density when featureName == "resolution" => density.InDppx,
                _ => double.NaN,
            };
        }

        if (featureName is "width" or "height" or "inline-size" or "block-size" or "device-width" or "device-height")
        {
            return value switch
            {
                MediaFeatureNumber { Value: 0 } => 0,
                MediaFeatureDimension d when CssLengthUnitExtensions.TryParse(d.Unit, out var unit) =>
                    CssCalcResolver.ToPx(d.Value, unit, unit.IsAbsolute() || !ReferenceEquals(lengths, CssResolutionContext.Default)
                        ? lengths : LengthsForViewport(ctx)),
                _ => double.NaN,
            };
        }

        if (featureName == "resolution" && value is MediaFeatureDimension resolution)
        {
            return resolution.Unit switch
            {
                "dppx" or "x" => resolution.Value,
                "dpi" => resolution.Value / 96d,
                "dpcm" => resolution.Value * 2.54d / 96d,
                _ => double.NaN,
            };
        }

        return value switch
        {
            MediaFeatureNumber n => n.Value,
            MediaFeatureRatio r => r.AsDouble,
            _ => double.NaN,
        };
    }

    private static readonly ConditionalWeakTable<MediaContext, CssResolutionContext> ViewportLengths = new();

    internal static CssResolutionContext LengthsForViewport(MediaContext ctx)
        => ViewportLengths.GetValue(ctx, CreateViewportLengths);

    // Media queries use initial font metrics. In the absence of an eligible
    // container, container units fall back to the small viewport.
    private static CssResolutionContext CreateViewportLengths(MediaContext ctx) => CssResolutionContext.Default with
    {
        ViewportWidthPx = ctx.ViewportWidthPx,
        ViewportHeightPx = ctx.ViewportHeightPx,
        SmallViewportWidthPx = ctx.ViewportWidthPx,
        SmallViewportHeightPx = ctx.ViewportHeightPx,
        LargeViewportWidthPx = ctx.ViewportWidthPx,
        LargeViewportHeightPx = ctx.ViewportHeightPx,
        DynamicViewportWidthPx = ctx.ViewportWidthPx,
        DynamicViewportHeightPx = ctx.ViewportHeightPx,
        ContainerWidthPx = ctx.ViewportWidthPx,
        ContainerHeightPx = ctx.ViewportHeightPx,
    };
}
