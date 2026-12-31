// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>
/// The specified values in an element's computed style that depend on its
/// font or its parent's. An animated or transitioning font re-resolves them
/// for a frame without running the cascade again.
/// </summary>
/// <param name="FontSize">The specified font size when it is relative to the parent's or root's font, <c>1em</c> when inherited; null when absolute.</param>
/// <param name="LineHeight">The specified line height when it is a font-relative length; a number or <c>normal</c> follows the font without it.</param>
/// <param name="Lengths">Other properties specified with font-relative or root-relative units.</param>
/// <param name="Inherited">Inherited properties taken from a parent whose value depends on the font.</param>
/// <param name="UsesRootUnits">True when a recorded value has rem or rlh, so it follows the root's font too.</param>
internal sealed record FontDependents(
    CssValue? FontSize,
    CssValue? LineHeight,
    IReadOnlyList<KeyValuePair<PropertyId, CssValue>> Lengths,
    IReadOnlyList<PropertyId> Inherited,
    bool UsesRootUnits)
{
    /// <summary>The common case: an inherited font size and nothing else.</summary>
    public static FontDependents InheritedFontSize { get; } = new(new CssLength(1, CssLengthUnit.Em), null, [], [], UsesRootUnits: false);

    /// <summary>Registered custom properties that compute on the element from
    /// font- or root-relative values, with their values before computing.</summary>
    public IReadOnlyList<KeyValuePair<string, IReadOnlyList<CssComponentValue>>> CustomLengths { get; init; } = [];

    /// <summary>Custom properties taken from a parent whose value depends on the font.</summary>
    public IReadOnlyList<string> InheritedCustom { get; init; } = [];

    /// <summary>True when an element inheriting the custom property <paramref name="name"/> from this one inherits a font-dependent value.</summary>
    public bool CoversCustom(string name)
    {
        foreach (var length in CustomLengths)
        {
            if (string.Equals(length.Key, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var inherited in InheritedCustom)
        {
            if (string.Equals(inherited, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="values"/> holds a font-relative
    /// length; <paramref name="usesRoot"/> tells whether one is root-relative.</summary>
    public static bool UseFontUnits(IReadOnlyList<CssComponentValue> values, out bool usesRoot)
    {
        usesRoot = false;
        var usesFont = false;
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token: { Type: CssTokenType.Dimension, Unit: var unit } }:
                    if (IsRootUnit(unit))
                    {
                        usesRoot = true;
                        usesFont = true;
                    }
                    else if (IsFontUnit(unit))
                    {
                        usesFont = true;
                    }

                    break;
                case CssFunction function when UseFontUnits(function.Values, out var root):
                    usesRoot |= root;
                    usesFont = true;
                    break;
                case CssSimpleBlock block when UseFontUnits(block.Values, out var root):
                    usesRoot |= root;
                    usesFont = true;
                    break;
            }
        }

        return usesFont;
    }

    // CSS Values 4 §6.1.1.
    private static bool IsFontUnit(string unit)
        => unit.Equals("em", StringComparison.OrdinalIgnoreCase) || unit.Equals("ex", StringComparison.OrdinalIgnoreCase)
            || unit.Equals("cap", StringComparison.OrdinalIgnoreCase) || unit.Equals("ch", StringComparison.OrdinalIgnoreCase)
            || unit.Equals("ic", StringComparison.OrdinalIgnoreCase) || unit.Equals("lh", StringComparison.OrdinalIgnoreCase);

    private static bool IsRootUnit(string unit)
        => unit.Length > 1 && (unit[0] is 'r' or 'R') && IsFontUnit(unit[1..]);

    /// <summary>True when an element inheriting <paramref name="property"/> from this one inherits a font-dependent value.</summary>
    public bool Covers(PropertyId property)
    {
        if (property == PropertyId.LineHeight && LineHeight is not null)
        {
            return true;
        }

        // Index loops: a foreach over the interface boxes an enumerator, and
        // the cascade asks once per property of every child.
        for (var i = 0; i < Lengths.Count; i++)
        {
            if (Lengths[i].Key == property)
            {
                return true;
            }
        }

        for (var i = 0; i < Inherited.Count; i++)
        {
            if (Inherited[i] == property)
            {
                return true;
            }
        }

        return false;
    }

    private bool Overlaps(IReadOnlyDictionary<PropertyId, CssValue> overridden)
    {
        if ((FontSize is not null && overridden.ContainsKey(PropertyId.FontSize))
            || (LineHeight is not null && overridden.ContainsKey(PropertyId.LineHeight)))
        {
            return true;
        }

        foreach (var length in Lengths)
        {
            if (overridden.ContainsKey(length.Key))
            {
                return true;
            }
        }

        foreach (var inherited in Inherited)
        {
            if (overridden.ContainsKey(inherited))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>These dependents without <paramref name="overridden"/>, whose values now come from elsewhere; null when none remain.</summary>
    public FontDependents? Without(IReadOnlyDictionary<PropertyId, CssValue> overridden)
    {
        if (!Overlaps(overridden))
        {
            return this;
        }

        var fontSize = overridden.ContainsKey(PropertyId.FontSize) ? null : FontSize;
        var lineHeight = overridden.ContainsKey(PropertyId.LineHeight) ? null : LineHeight;
        var lengths = Lengths.Where(l => !overridden.ContainsKey(l.Key)).ToArray();
        var inherited = Inherited.Where(p => !overridden.ContainsKey(p)).ToArray();
        if (fontSize is null && lineHeight is null && lengths.Length == 0 && inherited.Length == 0
            && CustomLengths.Count == 0 && InheritedCustom.Count == 0)
        {
            return null;
        }

        return lengths.Length == Lengths.Count && inherited.Length == Inherited.Count
            && ReferenceEquals(fontSize, FontSize) && ReferenceEquals(lineHeight, LineHeight)
            ? this
            : new FontDependents(fontSize, lineHeight, lengths, inherited, UsesRootUnits)
            {
                CustomLengths = CustomLengths,
                InheritedCustom = InheritedCustom,
            };
    }
}

/// <summary>
/// The root element's font size and line height for one frame, which
/// <c>rem</c> and <c>rlh</c> resolve against when the root's font animates.
/// </summary>
public readonly record struct RootFontFrame(double FontSizePx, double LineHeightPx);

/// <summary>
/// Resolves an element's font-dependent values for one frame, when its own
/// font or its parent's is animated (CSS Values 4 §6.1.1: font-relative
/// lengths compute against the element's computed font).
/// </summary>
internal static class FontFrame
{
    /// <summary>
    /// <paramref name="style"/> under a parent whose frame style is
    /// <paramref name="parentFrame"/>, or the cascade's parent when null, in
    /// a document whose root font for the frame is <paramref name="root"/>,
    /// or the cascade's when null: the font size, line height and font- or
    /// root-relative lengths resolve again, and the values the element
    /// inherited come from the parent's frame.
    /// </summary>
    public static ComputedStyle FollowParent(Element element, ComputedStyle style, ComputedStyle? parentFrame, RootFontFrame? root)
    {
        CssValue? adjustment = null;
        if (parentFrame is not null && style.Inherited is { } inherited)
        {
            var taken = new Dictionary<PropertyId, CssValue>();
            inherited.Follow(style, parentFrame, taken);
            taken.Remove(PropertyId.FontSizeAdjust, out adjustment);
            if (taken.Count > 0)
            {
                style = style.WithFrame(taken, style.CustomProperties);
            }
        }

        // The parent can animate a fixed length or a number even when
        // neither cascade has a font-relative declaration to recompute.
        var followsLineHeight = parentFrame is not null && style.Inherited?.Contains(PropertyId.LineHeight) == true
            && !style.SameValue(PropertyId.LineHeight, parentFrame);
        var dependents = style.FontDependents;
        if (!followsLineHeight && adjustment is null && (dependents is null || (parentFrame is null && (root is null || !dependents.UsesRootUnits))))
        {
            return style;
        }

        var parentFontPx = parentFrame?.LengthContext.FontSizePx ?? style.FontSizeContext.FontSizePx;
        var fontSizeContext = style.FontSizeContext with
        {
            FontSizePx = parentFontPx,
            LineHeightPx = parentFrame?.LengthContext.LineHeightPx ?? style.FontSizeContext.LineHeightPx,
            XHeight = parentFrame?.LengthContext.XHeight ?? style.FontSizeContext.XHeight,
            CapHeight = parentFrame?.LengthContext.CapHeight ?? style.FontSizeContext.CapHeight,
            ZeroAdvance = parentFrame?.LengthContext.ZeroAdvance ?? style.FontSizeContext.ZeroAdvance,
            IcAdvance = parentFrame?.LengthContext.IcAdvance ?? style.FontSizeContext.IcAdvance,
            PercentageBasisPx = parentFontPx,
            RootFontSizePx = root?.FontSizePx ?? style.FontSizeContext.RootFontSizePx,
            RootLineHeightPx = root?.LineHeightPx ?? style.FontSizeContext.RootLineHeightPx,
        };

        var fontPx = dependents?.FontSize is { } fontSize
            ? StyleEngine.ResolveFontSizeValue(fontSize, parentFontPx, fontSizeContext)
            : style.LengthContext.FontSizePx;
        var overrides = new Dictionary<PropertyId, CssValue>();
        if (adjustment is not null)
        {
            overrides[PropertyId.FontSizeAdjust] = adjustment;
        }
        var customProperties = style.CustomProperties;
        var context = Resolve(element, style, fontPx, fontSizeContext, parentFrame, animatedLineHeight: null, overrides, root, isRoot: false, ref customProperties);
        return overrides.Count == 0 && context.Equals(style.LengthContext) && ReferenceEquals(customProperties, style.CustomProperties)
            ? style
            : style.WithFrameFont(overrides, context, fontSizeContext, customProperties);
    }

    /// <summary>
    /// Adds to <paramref name="overrides"/> the element's font-dependent
    /// values for a font of <paramref name="fontPx"/>, and returns the length
    /// context they resolved against. <paramref name="parentFrame"/>, when
    /// given, supplies inherited values; <paramref name="animatedLineHeight"/>,
    /// when given, is the frame's computed line height; <paramref name="root"/>,
    /// when given, is the frame's root font. The root element's own rem and
    /// rlh follow its own frame font instead. <paramref name="customProperties"/>
    /// takes the frame's values of the element's font-dependent custom
    /// properties, and the declarations that read them resolve again.
    /// </summary>
    public static CssResolutionContext Resolve(
        Element element,
        ComputedStyle style,
        double fontPx,
        CssResolutionContext fontSizeContext,
        ComputedStyle? parentFrame,
        CssValue? animatedLineHeight,
        Dictionary<PropertyId, CssValue> overrides,
        RootFontFrame? root,
        bool isRoot,
        ref IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties)
    {
        var dependents = style.FontDependents;
        var context = style.LengthContext;
        var scale = context.FontSizePx > 0 ? fontPx / context.FontSizePx : 1;
        // The previous frame may have reduced glyphs to zero. Resolve the
        // new ratio against the original face, never the adjusted glyphs.
        FontMetrics? source = null;
        var metricScale = scale;
        var sizeScale = context.FontSizeScale;
        var adjustment = overrides.TryGetValue(PropertyId.FontSizeAdjust, out var sample)
            ? sample : ResolveAdjustment(style, fontPx, root, isRoot);
        if (adjustment is not null)
        {
            source = context.FontMetricsForAdjustment;
            var (value, ratio) = FontAdjustment.Compute(adjustment, context.FontSizeForAdjustment, source);
            overrides[PropertyId.FontSizeAdjust] = value;
            sizeScale = fontPx * ratio <= float.MaxValue ? ratio : 1;
            metricScale = context.FontSizeForAdjustment > 0 ? sizeScale * fontPx / context.FontSizeForAdjustment : 0;
        }

        var scaled = context with
        {
            FontSizePx = fontPx,
            FontSizeScale = sizeScale,
            UnadjustedMetrics = source ?? context.UnadjustedMetrics ?? (scale != 1 ? context.XHeight.DeferredMetrics : null),
            MetricSizePx = scale == 1 ? context.MetricSizePx : context.FontSizeForAdjustment,
            XHeightPx = (source?.XHeightPx ?? context.XHeightPx) * metricScale,
            CapHeightPx = (source?.CapHeightPx ?? context.CapHeightPx) * metricScale,
            ZeroAdvancePx = (source?.ZeroAdvancePx ?? context.ZeroAdvancePx) * metricScale,
            IcAdvancePx = (source?.IcAdvancePx ?? context.IcAdvancePx) * metricScale,
            RootFontSizePx = root?.FontSizePx ?? context.RootFontSizePx,
            RootLineHeightPx = root?.LineHeightPx ?? context.RootLineHeightPx,
        };

        if (fontPx != context.FontSizePx)
        {
            overrides[PropertyId.FontSize] = new CssLength(fontPx, CssLengthUnit.Px);
        }

        // A normal line height scales with the font's metrics.
        var normalPx = source is not null ? source.NormalLineHeightPx * metricScale
            : style.Get(PropertyId.LineHeight) is CssKeyword ? context.LineHeightPx * scale : fontPx * 1.2;
        CssValue lineHeight;
        if (animatedLineHeight is not null)
        {
            lineHeight = animatedLineHeight;
        }
        else if (dependents?.LineHeight is { } specified)
        {
            lineHeight = CssCalcResolver.Resolve(specified, scaled with { LineHeightPx = fontSizeContext.LineHeightPx, PercentageBasisPx = fontPx });
            overrides[PropertyId.LineHeight] = lineHeight;
        }
        else if (parentFrame is not null && style.Inherited?.Contains(PropertyId.LineHeight) == true)
        {
            lineHeight = parentFrame.Get(PropertyId.LineHeight);
            overrides[PropertyId.LineHeight] = lineHeight;
        }
        else
        {
            lineHeight = style.Get(PropertyId.LineHeight);
        }

        scaled = scaled with { LineHeightPx = StyleEngine.LineHeightPx(lineHeight, fontPx, normalPx, scaled) };
        if (isRoot)
        {
            scaled = scaled with { RootFontSizePx = fontPx, RootLineHeightPx = scaled.LineHeightPx };
        }
        if (dependents is null)
        {
            return scaled;
        }

        foreach (var (property, specified) in dependents.Lengths)
        {
            if (property != PropertyId.FontSizeAdjust)
            {
                overrides[property] = CssCalcResolver.Resolve(specified, scaled);
            }
        }

        if (parentFrame is not null)
        {
            foreach (var property in dependents.Inherited)
            {
                overrides[property] = parentFrame.Get(property);
            }
        }

        ResolveCustom(element, style, dependents, scaled, parentFrame, overrides, ref customProperties);
        return scaled;
    }

    // Font-relative lengths in the adjustment itself use the unadjusted
    // font. Resolving them with the other lengths would create a cycle.
    private static CssValue? ResolveAdjustment(ComputedStyle style, double fontPx, RootFontFrame? root, bool isRoot)
    {
        if (style.FontDependents is not { Lengths.Count: > 0 } dependents
            || style.Get(PropertyId.FontSizeAdjust) is CssKeyword { Name: "none" })
        {
            return null;
        }
        foreach (var (property, specified) in dependents.Lengths)
        {
            if (property == PropertyId.FontSizeAdjust)
            {
                var context = style.LengthContext;
                var metrics = context.FontMetricsForAdjustment;
                var ratio = context.FontSizeForAdjustment > 0 ? fontPx / context.FontSizeForAdjustment : 0;
                return CssCalcResolver.Resolve(specified, context with
                {
                    FontSizePx = fontPx,
                    RootFontSizePx = isRoot ? fontPx : root?.FontSizePx ?? context.RootFontSizePx,
                    RootLineHeightPx = root?.LineHeightPx ?? context.RootLineHeightPx,
                    XHeightPx = metrics.XHeightPx * ratio,
                    CapHeightPx = metrics.CapHeightPx * ratio,
                    ZeroAdvancePx = metrics.ZeroAdvancePx * ratio,
                    IcAdvancePx = metrics.IcAdvancePx * ratio,
                });
            }
        }
        return null;
    }

    // Registered custom properties compute against the frame's font, and the
    // declarations that read them follow (CSS Properties and Values API 1 §2.4).
    private static void ResolveCustom(
        Element element,
        ComputedStyle style,
        FontDependents dependents,
        CssResolutionContext context,
        ComputedStyle? parentFrame,
        Dictionary<PropertyId, CssValue> overrides,
        ref IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties)
    {
        Dictionary<string, IReadOnlyList<CssComponentValue>>? changed = null;
        foreach (var (name, specified) in dependents.CustomLengths)
        {
            // A custom property the frame animates keeps its animated value.
            if (customProperties.TryGetValue(name, out var current) && style.CustomProperties.TryGetValue(name, out var own)
                && !ReferenceEquals(current, own))
            {
                continue;
            }

            if (style.Registrations.TryGetValue(name, out var registration))
            {
                (changed ??= new(StringComparer.Ordinal))[name] = registration.Syntax.Compute(specified, context, CustomPropertyCascade.BaseUrlOf(specified, element.OwnerDocument?.BaseUrl));
            }
        }

        if (parentFrame is not null)
        {
            foreach (var name in dependents.InheritedCustom)
            {
                if (parentFrame.CustomProperties.TryGetValue(name, out var value))
                {
                    (changed ??= new(StringComparer.Ordinal))[name] = value;
                }
            }
        }

        if (changed is null)
        {
            return;
        }

        customProperties = CustomPropertyMap.Create(customProperties, changed);
        if (style.VarDependents is not { } varDependents)
        {
            return;
        }

        var names = new HashSet<string>(changed.Keys, StringComparer.Ordinal);
        foreach (var dependent in varDependents.Properties)
        {
            // The font itself resolved before these values, so it cannot follow them.
            if (dependent.Property is not (PropertyId.FontSize or PropertyId.LineHeight) && VarReferences.ReadsAny(dependent.References, names))
            {
                overrides[dependent.Property] = StyleEngine.ComputeFrameValue(
                    dependent, customProperties, element, style, context, parentFrame?.Get(dependent.Property));
            }
        }
    }
}
