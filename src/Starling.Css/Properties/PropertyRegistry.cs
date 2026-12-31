using System.Collections.Frozen;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.Properties;


public static partial class PropertyRegistry
{
    // Build-once / read-many name→id table, read on every declaration parse:
    // FrozenDictionary per the repo C# performance policy (hot lookup path).
    private static readonly FrozenDictionary<string, PropertyId> Names =
        Enum.GetValues<PropertyId>().ToFrozenDictionary(ToCssName, id => id, StringComparer.OrdinalIgnoreCase);

    // Compatibility Standard §3.4.1 legacy name aliases and §3.4.4 property
    // mappings whose target the engine implements, plus the legacy names
    // in CSS Overflow 4 §4.2 and CSS Fonts 4 §2.3. -webkit-mask parses as its own
    // shorthand. Any other -webkit- name is unknown.
    private static readonly FrozenDictionary<string, string> LegacyAliases = new Dictionary<string, string>
    {
        ["-webkit-align-items"] = "align-items",
        ["-webkit-align-content"] = "align-content",
        ["-webkit-align-self"] = "align-self",
        ["-webkit-animation-name"] = "animation-name",
        ["-webkit-animation-duration"] = "animation-duration",
        ["-webkit-animation-timing-function"] = "animation-timing-function",
        ["-webkit-animation-iteration-count"] = "animation-iteration-count",
        ["-webkit-animation-direction"] = "animation-direction",
        ["-webkit-animation-play-state"] = "animation-play-state",
        ["-webkit-animation-delay"] = "animation-delay",
        ["-webkit-animation-fill-mode"] = "animation-fill-mode",
        ["-webkit-animation"] = "animation",
        ["-webkit-backface-visibility"] = "backface-visibility",
        ["-webkit-background-clip"] = "background-clip",
        ["-webkit-background-origin"] = "background-origin",
        ["-webkit-background-size"] = "background-size",
        ["-webkit-border-bottom-left-radius"] = "border-bottom-left-radius",
        ["-webkit-border-bottom-right-radius"] = "border-bottom-right-radius",
        ["-webkit-border-top-left-radius"] = "border-top-left-radius",
        ["-webkit-border-top-right-radius"] = "border-top-right-radius",
        ["-webkit-border-radius"] = "border-radius",
        ["-webkit-box-shadow"] = "box-shadow",
        ["-webkit-box-sizing"] = "box-sizing",
        ["-webkit-flex"] = "flex",
        ["-webkit-flex-basis"] = "flex-basis",
        ["-webkit-flex-direction"] = "flex-direction",
        ["-webkit-flex-flow"] = "flex-flow",
        ["-webkit-flex-grow"] = "flex-grow",
        ["-webkit-flex-shrink"] = "flex-shrink",
        ["-webkit-flex-wrap"] = "flex-wrap",
        ["-webkit-filter"] = "filter",
        ["-webkit-justify-content"] = "justify-content",
        ["-webkit-mask-clip"] = "mask-clip",
        ["-webkit-mask-composite"] = "mask-composite",
        ["-webkit-mask-image"] = "mask-image",
        ["-webkit-mask-origin"] = "mask-origin",
        ["-webkit-mask-position"] = "mask-position",
        ["-webkit-mask-repeat"] = "mask-repeat",
        ["-webkit-mask-size"] = "mask-size",
        ["-webkit-order"] = "order",
        ["-webkit-perspective"] = "perspective",
        ["-webkit-perspective-origin"] = "perspective-origin",
        ["-webkit-transform-origin"] = "transform-origin",
        ["-webkit-transform-style"] = "transform-style",
        ["-webkit-transform"] = "transform",
        ["-webkit-transition-delay"] = "transition-delay",
        ["-webkit-transition-duration"] = "transition-duration",
        ["-webkit-transition-property"] = "transition-property",
        ["-webkit-transition-timing-function"] = "transition-timing-function",
        ["-webkit-transition"] = "transition",
        ["-webkit-box-orient"] = "box-orient",
        ["-webkit-line-clamp"] = "line-clamp",
        ["font-stretch"] = "font-width",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The property that a legacy alias names, or
    /// <paramref name="name"/> itself when it is not an alias.</summary>
    public static string Unalias(string name)
        => LegacyAliases.TryGetValue(name, out var target) ? target : name;

    private static readonly PropertyId[] s_all = Enum.GetValues<PropertyId>();
    private static readonly bool[] Inherited = InheritanceTable(
    [
        PropertyId.InterpolateSize,
        PropertyId.Color,
        PropertyId.FontFamily,
        PropertyId.FontSize,
        PropertyId.FontStretch,
        PropertyId.FontStyle,
        PropertyId.FontVariationSettings,
        PropertyId.FontFeatureSettings,
        PropertyId.FontKerning,
        PropertyId.FontOpticalSizing,
        PropertyId.FontSynthesisWeight,
        PropertyId.FontSynthesisStyle,
        PropertyId.FontSynthesisSmallCaps,
        PropertyId.FontSynthesisPosition,
        PropertyId.FontSizeAdjust,
        PropertyId.FontVariantLigatures,
        PropertyId.FontVariantCaps,
        PropertyId.FontVariantAlternates,
        PropertyId.FontVariantNumeric,
        PropertyId.FontVariantEastAsian,
        PropertyId.FontVariantPosition,
        PropertyId.FontVariantEmoji,
        PropertyId.FontLanguageOverride,
        PropertyId.FontWeight,
        PropertyId.LineHeight,
        PropertyId.Orphans,
        PropertyId.Widows,
        PropertyId.TextAlign,
        PropertyId.TextAlignAll,
        PropertyId.TextAlignLast,
        PropertyId.TextJustify,
        PropertyId.TextDecorationSkip,
        PropertyId.TextDecorationSkipBox,
        PropertyId.TextDecorationSkipSpaces,
        PropertyId.TextDecorationSkipInk,
        PropertyId.TextUnderlineOffset,
        PropertyId.TextUnderlinePosition,
        PropertyId.TextEmphasis,
        PropertyId.TextEmphasisStyle,
        PropertyId.TextEmphasisColor,
        PropertyId.TextEmphasisPosition,
        PropertyId.TextEmphasisSkip,
        PropertyId.TextShadow,
        PropertyId.TextTransform,
        PropertyId.TextIndent,
        PropertyId.TextOrientation,
        PropertyId.WhiteSpace,
        PropertyId.WhiteSpaceCollapse,
        PropertyId.TextWrap,
        PropertyId.TextWrapMode,
        PropertyId.TextWrapStyle,
        PropertyId.WordBreak,
        PropertyId.OverflowWrap,
        PropertyId.Hyphens,
        PropertyId.HyphenateCharacter,
        PropertyId.HyphenateLimitChars,
        PropertyId.HyphenateLimitLines,
        PropertyId.LineBreak,
        PropertyId.TabSize,
        PropertyId.WordSpacing,
        PropertyId.LetterSpacing,
        PropertyId.Direction,
        PropertyId.WritingMode,
        PropertyId.Visibility,
        PropertyId.Cursor,
        PropertyId.PointerEvents,
        PropertyId.CaretColor,
        PropertyId.AccentColor,
        PropertyId.ColorScheme,
        // CSS Scrollbars 1 §2: scrollbar-color is inherited. §3: scrollbar-width is not.
        PropertyId.ScrollbarColor,
        // CSS Lists 3 §2: list-style-* are inherited so a marker type set on
        // the list container applies to every list item descendant. `quotes`
        // is inherited per CSS Content 3 §5.
        PropertyId.ListStyleType,
        PropertyId.ListStylePosition,
        PropertyId.ListStyleImage,
        PropertyId.Quotes,
        PropertyId.Fill,
        PropertyId.Stroke,
        PropertyId.StrokeWidth,
        PropertyId.FillOpacity,
        PropertyId.FillRule,
        PropertyId.StrokeOpacity,
        PropertyId.StrokeDasharray,
        PropertyId.StrokeDashoffset,
        PropertyId.StrokeLinecap,
        PropertyId.StrokeLinejoin,
        PropertyId.StrokeMiterlimit,
        PropertyId.PaintOrder,
        PropertyId.MarkerStart,
        PropertyId.MarkerMid,
        PropertyId.MarkerEnd,
        PropertyId.ClipRule,
        PropertyId.CaptionSide,
        PropertyId.BorderSpacing,
        PropertyId.BorderCollapse,
    ]);

    private static bool[] InheritanceTable(ReadOnlySpan<PropertyId> properties)
    {
        var inherited = new bool[s_all.Length];
        foreach (var property in properties)
        {
            inherited[(int)property] = true;
        }

        return inherited;
    }

    public static IReadOnlyList<PropertyId> All { get; } = s_all;

    /// <summary>Every property, as a span a loop walks without an enumerator.</summary>
    internal static ReadOnlySpan<PropertyId> Ids => s_all;

    public static bool TryGetPropertyId(string name, out PropertyId id)
    {
        if (Names.TryGetValue(name, out id))
        {
            return true;
        }

        return LegacyAliases.TryGetValue(name, out var target) && Names.TryGetValue(target, out id);
    }

    public static string Name(PropertyId id) => ToCssName(id);

    /// <summary>The longhands that <paramref name="shorthand"/> sets, in the
    /// order of the shorthand's grammar.</summary>
    public static bool TryGetLonghands(string shorthand, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyList<PropertyId>? longhands)
    {
        if (ShorthandLonghands.TryGetValue(shorthand, out var ids))
        {
            longhands = ids;
            return true;
        }

        longhands = null;
        return false;
    }

    public static bool Inherits(PropertyId id) => (uint)id < (uint)Inherited.Length && Inherited[(int)id];

    /// <summary>True for a longhand whose value is a single <c>&lt;color&gt;</c>
    /// or a keyword alternative to one.</summary>
    public static bool IsColorProperty(PropertyId id) => id is PropertyId.Color or PropertyId.BackgroundColor
        or PropertyId.BorderTopColor or PropertyId.BorderRightColor or PropertyId.BorderBottomColor or PropertyId.BorderLeftColor
        or PropertyId.BorderInlineStartColor or PropertyId.BorderInlineEndColor
        or PropertyId.BorderBlockStartColor or PropertyId.BorderBlockEndColor
        or PropertyId.ColumnRuleColor or PropertyId.AccentColor or PropertyId.CaretColor or PropertyId.OutlineColor
        or PropertyId.TextDecorationColor or PropertyId.TextEmphasisColor or PropertyId.StopColor or PropertyId.FloodColor;

    /// <summary>True when a change to <paramref name="id"/> can alter box
    /// geometry, as <see cref="ChangeOf"/> classifies it.</summary>
    public static bool AffectsLayout(PropertyId id) => ChangeOf(id) is PropertyChange.Layout or PropertyChange.BoxTree;

    public static IEnumerable<PropertyDeclaration> Parse(CssDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (declaration.Name.StartsWith("--", StringComparison.Ordinal))
        {
            yield break;
        }

        var name = Unalias(declaration.Name.ToLowerInvariant());

        // CSS Variables 1 §3: a value with a substitution function is valid at
        // parse time and is parsed only after substitution, so the grammar of
        // the declared property applies to the substituted tokens.
        if (CssValueParser.ContainsSubstitutionFunction(declaration.Value))
        {
            if (!TryGetDeclaredLonghands(name, out var longhands) || !CssAttrArgument.ValidReferences(declaration.Value))
            {
                yield break;
            }

            foreach (var longhand in longhands)
            {
                yield return new PropertyDeclaration(
                    longhand,
                    new CssPendingSubstitution(name, declaration.Value, longhand) { BaseUrl = declaration.BaseUrl },
                    declaration.Important);
            }

            yield break;
        }

        if (ImageSetParser.Normalize(declaration.Value) is not { } normalized)
        {
            yield break;
        }
        if (!ReferenceEquals(normalized, declaration.Value))
        {
            declaration = declaration with { Value = normalized };
        }

        // CSS Syntax 3 §8.2: a value that does not match the property's
        // grammar makes the declaration invalid.
        if (!PropertyGrammar.Matches(name, declaration.Value))
        {
            yield break;
        }

        if (name is "font-variant" || name.StartsWith("font-variant-", StringComparison.Ordinal))
        {
            foreach (var parsed in ExpandVariant(name, declaration))
            {
                yield return parsed;
            }

            yield break;
        }

        // font-family idents are family names, not CSS keywords — the value
        // parser lowercases idents which would mangle "Helvetica Neue" to
        // "helvetica neue". Family matching is case-insensitive at lookup
        // time, but we keep the authored case here so the cascaded value
        // round-trips and DevTools-style inspection sees the original text.
        var values = name == "font-family"
            ? FontFamilyValueParser.Parse(declaration.Value)
            : CssValueParser.ParseComponents(declaration.Value,
                gridLine: name is "grid-row" or "grid-column" or "grid-area" || GridPlacement.IsLine(name));
        foreach (var parsed in Expand(name, values, declaration.Important))
        {
            yield return name == "font" && parsed.Id == PropertyId.FontFamily
                ? parsed with { Value = FontShorthandFamily(declaration.Value, values.Count, parsed.Value) }
                : parsed;
        }
    }

    /// <summary>
    /// Reparses the family list of an expanded <c>font</c> shorthand from its
    /// tokens with <see cref="FontFamilyValueParser"/>, as <c>font-family</c> is
    /// parsed. <paramref name="family"/> holds the last values of the shorthand;
    /// each value came from one non-whitespace component.
    /// </summary>
    private static CssValue FontShorthandFamily(IReadOnlyList<CssComponentValue> components, int valueCount, CssValue family)
    {
        // A font-size always precedes the family. Without one the family came
        // from a system font keyword, not from the authored tokens.
        var skip = valueCount - (family is CssValueList list ? list.Values.Count : 1);
        if (skip < 1)
        {
            return family;
        }

        var start = 0;
        for (var seen = 0; start < components.Count && seen < skip; start++)
        {
            if (components[start] is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                seen++;
            }
        }

        var families = FontFamilyValueParser.Parse(components.Skip(start).ToList());
        return families.Count switch
        {
            0 => family,
            1 => families[0],
            _ => new CssValueList(families),
        };
    }

    public static CssValue InitialValue(PropertyId id)
    {
        // The cascade asks for the initial value of most properties of every
        // element, and each value is a constant.
        var cache = s_initialValues;
        if ((uint)id >= (uint)cache.Length)
        {
            return CreateInitialValue(id);
        }

        return cache[(int)id] ??= CreateInitialValue(id);
    }

    private static readonly CssValue?[] s_initialValues = new CssValue?[All.Count];

    private static CssValue CreateInitialValue(PropertyId id)
        => id switch
        {
            PropertyId.Display => new CssKeyword("inline"),
            PropertyId.Position => new CssKeyword("static"),
            PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left => new CssKeyword("auto"),
            PropertyId.ZIndex => new CssKeyword("auto"),
            PropertyId.Float or PropertyId.Clear => new CssKeyword("none"),
            PropertyId.Width or PropertyId.Height => new CssKeyword("auto"),
            PropertyId.MinWidth or PropertyId.MinHeight => new CssKeyword("auto"),
            PropertyId.MaxWidth or PropertyId.MaxHeight => new CssKeyword("none"),
            PropertyId.InterpolateSize => new CssKeyword("numeric-only"),
            PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft => CssLength.Zero,
            PropertyId.PaddingTop or PropertyId.PaddingRight or PropertyId.PaddingBottom or PropertyId.PaddingLeft => CssLength.Zero,
            PropertyId.BoxSizing => new CssKeyword("content-box"),
            PropertyId.OverflowX or PropertyId.OverflowY => new CssKeyword("visible"),
            PropertyId.OverflowClipMargin => CssLength.Zero,
            PropertyId.BorderTopWidth or PropertyId.BorderRightWidth or PropertyId.BorderBottomWidth or PropertyId.BorderLeftWidth => new CssLength(3, CssLengthUnit.Px),
            PropertyId.BorderTopStyle or PropertyId.BorderRightStyle or PropertyId.BorderBottomStyle or PropertyId.BorderLeftStyle => new CssKeyword("none"),
            PropertyId.BorderTopColor or PropertyId.BorderRightColor or PropertyId.BorderBottomColor or PropertyId.BorderLeftColor => new CssKeyword("currentColor"),
            PropertyId.BorderTopLeftRadius or PropertyId.BorderTopRightRadius or PropertyId.BorderBottomRightRadius or PropertyId.BorderBottomLeftRadius => CssLength.Zero,
            PropertyId.Color => CssColor.Black,
            PropertyId.BackgroundColor => CssColor.Transparent,
            PropertyId.BackgroundImage => new CssKeyword("none"),
            // CSS Backgrounds 4 §3 — background-position-x/y longhands, initial 0%.
            PropertyId.BackgroundPositionX or PropertyId.BackgroundPositionY => new CssPercentage(0),
            PropertyId.BackgroundSize => new CssKeyword("auto"),
            PropertyId.BackgroundRepeat => new CssKeyword("repeat"),
            // CSS Backgrounds 3 §3 — initial values for attachment/origin/clip.
            PropertyId.BackgroundAttachment => new CssKeyword("scroll"),
            PropertyId.BackgroundOrigin => new CssKeyword("padding-box"),
            PropertyId.BackgroundClip => new CssKeyword("border-box"),
            PropertyId.Opacity => new CssNumber(1),
            PropertyId.Visibility => new CssKeyword("visible"),
            PropertyId.FontFamily => new CssKeyword("serif"),
            PropertyId.FontSize => new CssLength(16, CssLengthUnit.Px),
            PropertyId.FontStretch => new CssKeyword("normal"),
            PropertyId.FontStyle => new CssKeyword("normal"),
            PropertyId.FontVariationSettings => new CssKeyword("normal"),
            PropertyId.FontOpticalSizing or PropertyId.FontKerning => new CssKeyword("auto"),
            PropertyId.FontSynthesisWeight or PropertyId.FontSynthesisStyle
                or PropertyId.FontSynthesisSmallCaps or PropertyId.FontSynthesisPosition => new CssKeyword("auto"),
            PropertyId.FontSizeAdjust => new CssKeyword("none"),
            PropertyId.FontVariantLigatures or PropertyId.FontVariantCaps or PropertyId.FontVariantAlternates
                or PropertyId.FontVariantNumeric or PropertyId.FontVariantEastAsian or PropertyId.FontVariantPosition
                or PropertyId.FontVariantEmoji or PropertyId.FontLanguageOverride => new CssKeyword("normal"),
            // CSS Fonts 4 §6.11 (font-feature-settings) / §9.5 (size-adjust).
            PropertyId.FontFeatureSettings => new CssKeyword("normal"),
            PropertyId.SizeAdjust => new CssPercentage(100),
            PropertyId.FontWeight => new CssNumber(400),
            PropertyId.LineHeight => new CssKeyword("normal"),
            PropertyId.TextAlign or PropertyId.TextAlignAll => new CssKeyword("start"),
            PropertyId.TextAlignLast or PropertyId.TextJustify => new CssKeyword("auto"),
            PropertyId.TextDecoration => new CssKeyword("none"),
            PropertyId.TextDecorationLine => new CssKeyword("none"),
            PropertyId.TextDecorationStyle => new CssKeyword("solid"),
            PropertyId.TextDecorationColor => new CssKeyword("currentColor"),
            PropertyId.TextDecorationThickness => new CssKeyword("auto"),
            PropertyId.TextDecorationInset => new CssLength(0, CssLengthUnit.Px),
            PropertyId.TextDecorationSkip or PropertyId.TextDecorationSkipSelf or PropertyId.TextDecorationSkipInk => new CssKeyword("auto"),
            PropertyId.TextDecorationSkipBox => new CssKeyword("none"),
            PropertyId.TextDecorationSkipSpaces => new CssValueList([new CssKeyword("start"), new CssKeyword("end")]),
            PropertyId.TextEmphasis or PropertyId.TextEmphasisStyle => new CssKeyword("none"),
            PropertyId.TextEmphasisColor => new CssKeyword("currentColor"),
            PropertyId.TextEmphasisPosition => new CssKeyword("auto"),
            PropertyId.TextEmphasisSkip => new CssValueList([new CssKeyword("spaces"), new CssKeyword("punctuation")]),
            PropertyId.TextUnderlineOffset => new CssKeyword("auto"),
            PropertyId.TextUnderlinePosition => new CssKeyword("auto"),
            PropertyId.TextShadow => CssTextShadow.None,
            PropertyId.TextTransform => new CssKeyword("none"),
            PropertyId.TextIndent => CssLength.Zero,
            PropertyId.WhiteSpace => new CssKeyword("normal"),
            PropertyId.WhiteSpaceCollapse => new CssKeyword("collapse"),
            PropertyId.WhiteSpaceTrim => new CssKeyword("none"),
            PropertyId.TextWrap or PropertyId.TextWrapMode => new CssKeyword("wrap"),
            PropertyId.TextWrapStyle => new CssKeyword("auto"),
            PropertyId.WordBreak => new CssKeyword("normal"),
            PropertyId.OverflowWrap => new CssKeyword("normal"),
            PropertyId.Hyphens => new CssKeyword("manual"),
            PropertyId.HyphenateCharacter or PropertyId.HyphenateLimitChars => new CssKeyword("auto"),
            PropertyId.HyphenateLimitLines => new CssKeyword("no-limit"),
            PropertyId.TabSize => new CssNumber(8),
            PropertyId.LineBreak => new CssKeyword("auto"),
            PropertyId.WordSpacing => new CssKeyword("normal"),
            PropertyId.LetterSpacing => new CssKeyword("normal"),
            PropertyId.Direction => new CssKeyword("ltr"),
            PropertyId.WritingMode => new CssKeyword("horizontal-tb"),
            PropertyId.TextOrientation => new CssKeyword("mixed"),
            PropertyId.UnicodeBidi => new CssKeyword("normal"),
            // CSS Inline 3 §3/§4 — vertical-align (initial baseline) + baseline-source.
            PropertyId.VerticalAlign => new CssKeyword("baseline"),
            PropertyId.BaselineSource => new CssKeyword("auto"),

            // Flexbox
            PropertyId.FlexDirection => new CssKeyword("row"),
            PropertyId.FlexWrap => new CssKeyword("nowrap"),
            PropertyId.FlexLineCount => new CssNumber(1),
            PropertyId.FlexGrow => new CssNumber(0),
            PropertyId.FlexShrink => new CssNumber(1),
            PropertyId.FlexBasis => new CssKeyword("auto"),
            PropertyId.Order => new CssNumber(0),
            PropertyId.JustifyContent => new CssKeyword("normal"),
            PropertyId.AlignItems => new CssKeyword("normal"),
            PropertyId.AlignSelf => new CssKeyword("auto"),
            PropertyId.AlignContent => new CssKeyword("normal"),
            PropertyId.JustifyItems => new CssKeyword("legacy"),
            PropertyId.JustifySelf => new CssKeyword("auto"),

            // Grid
            PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows or PropertyId.GridTemplateAreas => new CssKeyword("none"),
            PropertyId.GridAutoColumns or PropertyId.GridAutoRows => new CssKeyword("auto"),
            PropertyId.GridAutoFlow => new CssKeyword("row"),
            PropertyId.FitTolerance or PropertyId.GridLanesDirection or PropertyId.GridLanesPack => new CssKeyword("normal"),
            PropertyId.GridColumnStart or PropertyId.GridColumnEnd or PropertyId.GridRowStart or PropertyId.GridRowEnd => new CssKeyword("auto"),

            // Gap
            PropertyId.RowGap or PropertyId.ColumnGap => new CssKeyword("normal"),

            // CSS Multicol 1 §3-§5 initial values.
            PropertyId.ColumnCount or PropertyId.ColumnWidth => new CssKeyword("auto"),
            PropertyId.ColumnRuleWidth => new CssKeyword("medium"),
            PropertyId.ColumnRuleStyle => new CssKeyword("none"),
            PropertyId.ColumnRuleColor => new CssKeyword("currentColor"),
            PropertyId.ColumnSpan => new CssKeyword("none"),
            PropertyId.ColumnFill => new CssKeyword("balance"),
            PropertyId.BreakBefore or PropertyId.BreakAfter or PropertyId.BreakInside => new CssKeyword("auto"),
            PropertyId.Orphans or PropertyId.Widows => new CssNumber(2),

            // Sizing
            PropertyId.AspectRatio => new CssKeyword("auto"),
            PropertyId.ObjectFit => new CssKeyword("fill"),
            PropertyId.ObjectPosition => new CssKeyword("50% 50%"),
            // CSS Sizing 4 §4 — contain-intrinsic-size longhands, initial `none`.
            PropertyId.ContainIntrinsicWidth or PropertyId.ContainIntrinsicHeight
                or PropertyId.ContainIntrinsicInlineSize or PropertyId.ContainIntrinsicBlockSize => new CssKeyword("none"),

            // Visual effects
            PropertyId.Transform or PropertyId.Translate or PropertyId.Scale or PropertyId.Rotate => new CssKeyword("none"),
            PropertyId.TransformOrigin => new CssKeyword("50% 50% 0"),
            PropertyId.TransformBox => new CssKeyword("view-box"),
            PropertyId.Perspective => new CssKeyword("none"),
            PropertyId.PerspectiveOrigin => new CssKeyword("50% 50%"),
            // CSS Transforms 2 §5.
            PropertyId.TransformStyle => new CssKeyword("flat"),
            PropertyId.BackfaceVisibility => new CssKeyword("visible"),
            PropertyId.Filter or PropertyId.BackdropFilter => new CssKeyword("none"),
            PropertyId.MixBlendMode or PropertyId.BackgroundBlendMode => new CssKeyword("normal"),
            PropertyId.ClipPath or PropertyId.D => new CssKeyword("none"),
            // CSS Shapes 1 §2-§3.
            PropertyId.ShapeOutside => new CssKeyword("none"),
            PropertyId.ShapeMargin => CssLength.Zero,
            PropertyId.ShapeImageThreshold => new CssNumber(0),
            PropertyId.BoxShadow => new CssKeyword("none"),
            PropertyId.MaskImage => new CssKeyword("none"),
            PropertyId.MaskPosition => new CssKeyword("0% 0%"),
            PropertyId.MaskSize => new CssKeyword("auto"),
            PropertyId.MaskRepeat => new CssKeyword("repeat"),
            PropertyId.MaskClip or PropertyId.MaskOrigin => new CssKeyword("border-box"),
            PropertyId.MaskComposite => new CssKeyword("add"),
            PropertyId.MaskMode => new CssKeyword("match-source"),

            // Containment / rendering
            PropertyId.Contain => new CssKeyword("none"),
            PropertyId.ContentVisibility => new CssKeyword("visible"),
            PropertyId.WillChange => new CssKeyword("auto"),
            PropertyId.Isolation => new CssKeyword("auto"),
            PropertyId.BoxDecorationBreak => new CssKeyword("slice"),
            PropertyId.Container => new CssKeyword("none"),
            PropertyId.ContainerType => new CssKeyword("normal"),
            PropertyId.ContainerName => new CssKeyword("none"),

            // Scrolling
            PropertyId.ScrollBehavior => new CssKeyword("auto"),
            PropertyId.ScrollSnapType => new CssKeyword("none"),
            PropertyId.ScrollSnapAlign => new CssKeyword("none"),
            PropertyId.ScrollSnapStop => new CssKeyword("normal"),
            PropertyId.ScrollMarginTop or PropertyId.ScrollMarginRight or PropertyId.ScrollMarginBottom or PropertyId.ScrollMarginLeft => CssLength.Zero,
            PropertyId.ScrollPaddingTop or PropertyId.ScrollPaddingRight or PropertyId.ScrollPaddingBottom or PropertyId.ScrollPaddingLeft => new CssKeyword("auto"),
            PropertyId.OverscrollBehaviorX or PropertyId.OverscrollBehaviorY or PropertyId.OverscrollBehaviorInline or PropertyId.OverscrollBehaviorBlock => new CssKeyword("auto"),
            // CSS Scrollbars 1 §3/§4 — both default to `auto`.
            PropertyId.ScrollbarWidth or PropertyId.ScrollbarColor => new CssKeyword("auto"),
            // CSS Overflow 3 §3.2 — scrollbar-gutter initial `auto`.
            PropertyId.ScrollbarGutter => new CssKeyword("auto"),

            // Forms / UI
            PropertyId.AccentColor or PropertyId.CaretColor => new CssKeyword("auto"),
            PropertyId.ColorScheme => new CssKeyword("normal"),
            PropertyId.Appearance => new CssKeyword("none"),
            PropertyId.PointerEvents => new CssKeyword("auto"),
            PropertyId.UserSelect => new CssKeyword("auto"),
            PropertyId.Cursor => new CssKeyword("auto"),
            // CSS Basic UI 4 §3 (outline), §6 (resize), §7 (text-overflow).
            PropertyId.OutlineWidth => new CssKeyword("medium"),
            PropertyId.OutlineStyle => new CssKeyword("none"),
            PropertyId.OutlineColor => new CssKeyword("auto"),
            PropertyId.OutlineOffset => CssLength.Zero,
            PropertyId.Resize => new CssKeyword("none"),
            PropertyId.TextOverflow => new CssKeyword("clip"),
            // CSS Forms 1 §3: a form control keeps the size its attributes give it.
            PropertyId.FieldSizing => new CssKeyword("fixed"),

            // Logical longhands — default to physical equivalents.
            PropertyId.MarginInlineStart or PropertyId.MarginInlineEnd or PropertyId.MarginBlockStart or PropertyId.MarginBlockEnd => CssLength.Zero,
            PropertyId.PaddingInlineStart or PropertyId.PaddingInlineEnd or PropertyId.PaddingBlockStart or PropertyId.PaddingBlockEnd => CssLength.Zero,
            PropertyId.BorderInlineStartWidth or PropertyId.BorderInlineEndWidth or PropertyId.BorderBlockStartWidth or PropertyId.BorderBlockEndWidth => new CssLength(3, CssLengthUnit.Px),
            PropertyId.BorderInlineStartStyle or PropertyId.BorderInlineEndStyle or PropertyId.BorderBlockStartStyle or PropertyId.BorderBlockEndStyle => new CssKeyword("none"),
            PropertyId.BorderInlineStartColor or PropertyId.BorderInlineEndColor or PropertyId.BorderBlockStartColor or PropertyId.BorderBlockEndColor => new CssKeyword("currentColor"),
            PropertyId.BorderStartStartRadius or PropertyId.BorderStartEndRadius or PropertyId.BorderEndStartRadius or PropertyId.BorderEndEndRadius => CssLength.Zero,
            PropertyId.InsetInlineStart or PropertyId.InsetInlineEnd or PropertyId.InsetBlockStart or PropertyId.InsetBlockEnd => new CssKeyword("auto"),
            PropertyId.InlineSize or PropertyId.BlockSize => new CssKeyword("auto"),
            PropertyId.MinInlineSize or PropertyId.MinBlockSize => CssLength.Zero,
            PropertyId.MaxInlineSize or PropertyId.MaxBlockSize => new CssKeyword("none"),

            // Transitions
            PropertyId.TransitionProperty => new CssKeyword("all"),
            PropertyId.TransitionDuration or PropertyId.TransitionDelay => new CssDimension(0, "s"),
            PropertyId.TransitionTimingFunction => new CssKeyword("ease"),
            PropertyId.TransitionBehavior => new CssKeyword("normal"),

            // Animations
            PropertyId.AnimationName => new CssKeyword("none"),
            PropertyId.AnimationDuration or PropertyId.AnimationDelay => new CssDimension(0, "s"),
            PropertyId.AnimationTimingFunction => new CssKeyword("ease"),
            PropertyId.AnimationIterationCount => new CssNumber(1),
            PropertyId.AnimationDirection => new CssKeyword("normal"),
            PropertyId.AnimationFillMode => new CssKeyword("none"),
            PropertyId.AnimationPlayState => new CssKeyword("running"),
            PropertyId.AnimationComposition => new CssKeyword("replace"),
            // CSS Animations 2 §3 — scroll/view timeline + range.
            PropertyId.AnimationTimeline => new CssKeyword("auto"),
            PropertyId.AnimationRangeStart or PropertyId.AnimationRangeEnd => new CssKeyword("normal"),
            // CSS Scroll-Driven Animations 1 §2-§4.
            PropertyId.ScrollTimelineName or PropertyId.ViewTimelineName or PropertyId.TimelineScope => new CssKeyword("none"),
            PropertyId.ScrollTimelineAxis or PropertyId.ViewTimelineAxis => new CssKeyword("block"),
            PropertyId.ViewTimelineInset => new CssKeyword("auto"),
            // CSS Anchor Positioning 1 §2-§5.
            PropertyId.AnchorName or PropertyId.PositionArea or PropertyId.AnchorScope => new CssKeyword("none"),
            PropertyId.PositionAnchor => new CssKeyword("auto"),

            // Generated content + lists
            // CSS Content 3 §2.1 — `content` initial is `normal` (computes to
            // `none` on ::before/::after, to the element's contents otherwise).
            PropertyId.Content => new CssKeyword("normal"),
            PropertyId.ListStyleType => new CssKeyword("disc"),
            PropertyId.ListStylePosition => new CssKeyword("outside"),
            PropertyId.ListStyleImage => new CssKeyword("none"),
            PropertyId.Quotes => new CssKeyword("auto"),

            // CSS Overflow 4 §5 — line-clamp initial `none`; the legacy
            // -webkit-box-orient companion defaults to `inline-axis`.
            PropertyId.LineClamp => new CssKeyword("none"),
            PropertyId.BoxOrient => new CssKeyword("inline-axis"),

            // SVG 2 geometry, painting and gradient stop initial values.
            PropertyId.X or PropertyId.Y or PropertyId.Cx or PropertyId.Cy or PropertyId.R => CssLength.Zero,
            PropertyId.Rx or PropertyId.Ry => new CssKeyword("auto"),
            PropertyId.Fill or PropertyId.StopColor or PropertyId.FloodColor => CssColor.Black,
            PropertyId.Stroke => new CssKeyword("none"),
            PropertyId.StrokeWidth => new CssLength(1, CssLengthUnit.Px),
            PropertyId.FillOpacity or PropertyId.StrokeOpacity or PropertyId.StopOpacity or PropertyId.FloodOpacity => new CssNumber(1),
            PropertyId.FillRule or PropertyId.ClipRule => new CssKeyword("nonzero"),
            PropertyId.StrokeDasharray => new CssKeyword("none"),
            PropertyId.StrokeDashoffset => CssLength.Zero,
            PropertyId.StrokeLinecap => new CssKeyword("butt"),
            PropertyId.StrokeLinejoin => new CssKeyword("miter"),
            PropertyId.StrokeMiterlimit => new CssNumber(4),
            PropertyId.PaintOrder => new CssKeyword("normal"),
            PropertyId.VectorEffect => new CssKeyword("none"),
            PropertyId.MarkerStart or PropertyId.MarkerMid or PropertyId.MarkerEnd => new CssKeyword("none"),

            PropertyId.CaptionSide => new CssKeyword("top"),
            PropertyId.TableLayout => new CssKeyword("auto"),
            PropertyId.BorderSpacing => CssLength.Zero,
            PropertyId.BorderCollapse => new CssKeyword("separate"),

            // CSS Backgrounds 3 §6.2–§6.5.
            PropertyId.BorderImageSource => new CssKeyword("none"),
            PropertyId.BorderImageSlice => new CssPercentage(100),
            PropertyId.BorderImageWidth => new CssNumber(1),
            PropertyId.BorderImageOutset => new CssNumber(0),
            PropertyId.BorderImageRepeat => new CssKeyword("stretch"),

            PropertyId.CounterReset or PropertyId.CounterIncrement or PropertyId.CounterSet => new CssKeyword("none"),

            _ => new CssKeyword("initial"),
        };

    private static IEnumerable<PropertyDeclaration> Expand(
        string name,
        List<CssValue> values,
        bool important)
    {
        if (values.Count == 0)
        {
            yield break;
        }

        // [Spec] CSS Cascade 5 §7.3: a CSS-wide keyword on a shorthand applies to each of its longhands.
        if (values is [var keyword] && IsCssWideKeyword(keyword) && ShorthandLonghands.TryGetValue(name, out var longhands))
        {
            foreach (var longhand in longhands)
            {
                yield return new PropertyDeclaration(longhand, keyword, important);
            }

            yield break;
        }

        foreach (var item in ExpandSwitch(name, values, important))
        {
            yield return item;
        }
    }

    // The longhands a declaration of `name` sets, for a value that is parsed
    // only after substitution.
    private static bool TryGetDeclaredLonghands(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PropertyId[]? longhands)
    {
        if (ShorthandLonghands.TryGetValue(name, out longhands))
        {
            return true;
        }

        if (TryGetPropertyId(name, out var id))
        {
            longhands = SingleLonghands[(int)id];
            return true;
        }

        longhands = null;
        return false;
    }

    // One cached array per property, so a pending longhand declaration
    // allocates no list of its own.
    private static readonly PropertyId[][] SingleLonghands = [.. All.Select(static id => new[] { id })];

    private static IEnumerable<PropertyDeclaration> ExpandSwitch(
        string name,
        List<CssValue> values,
        bool important)
    {
        switch (name)
        {
            // CSS Cascade 5 §3.2: all accepts only CSS-wide keywords.
            case "all":
                if (values is [var keyword] && IsCssWideKeyword(keyword))
                {
                    foreach (var longhand in AllLonghands)
                    {
                        yield return new PropertyDeclaration(longhand, keyword, important);
                    }
                }

                break;
            // CSS Fragmentation 3 §3.1: the page-break properties are legacy
            // shorthands of the break properties, and always stands for page.
            case "page-break-before" or "page-break-after" or "page-break-inside":
                yield return new PropertyDeclaration(
                    ShorthandLonghands[name][0],
                    values is [CssKeyword { Name: "always" }] ? new CssKeyword("page") : values[0],
                    important);
                break;
            case "margin":
                foreach (var item in Box(PropertyId.MarginTop, PropertyId.MarginRight, PropertyId.MarginBottom, PropertyId.MarginLeft, values, important))
                {
                    yield return item;
                }

                break;
            case "padding":
                // CSS Box Model 3 §4: padding must be non-negative — a negative
                // component makes the whole shorthand invalid (dropped).
                if (values.Any(IsNegativeLengthValue))
                {
                    break;
                }

                foreach (var item in Box(PropertyId.PaddingTop, PropertyId.PaddingRight, PropertyId.PaddingBottom, PropertyId.PaddingLeft, values, important))
                {
                    yield return item;
                }

                break;
            case "border-width":
                foreach (var item in Box(PropertyId.BorderTopWidth, PropertyId.BorderRightWidth, PropertyId.BorderBottomWidth, PropertyId.BorderLeftWidth, values, important))
                {
                    yield return item;
                }

                break;
            case "border-style":
                foreach (var item in Box(PropertyId.BorderTopStyle, PropertyId.BorderRightStyle, PropertyId.BorderBottomStyle, PropertyId.BorderLeftStyle, values, important))
                {
                    yield return item;
                }

                break;
            case "border-color":
                foreach (var item in Box(PropertyId.BorderTopColor, PropertyId.BorderRightColor, PropertyId.BorderBottomColor, PropertyId.BorderLeftColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-radius":
                foreach (var item in ExpandCorners(values, important))
                {
                    yield return item;
                }

                break;
            case "overflow":
                yield return new PropertyDeclaration(PropertyId.OverflowX, values[0], important);
                yield return new PropertyDeclaration(PropertyId.OverflowY, values.Count > 1 ? values[1] : values[0], important);
                break;
            // CSS Fonts 4 §4.8 — `font` shorthand:
            // [ <style> || <variant> || <weight> || <stretch> ]? <size> [ / <line-height> ]? <family>
            // (system font keywords set all longhands from UA metrics).
            case "font":
                foreach (var item in ExpandFont(values, important))
                {
                    yield return item;
                }

                break;
            case "background":
                foreach (var item in ExpandBackground(values, important))
                {
                    yield return item;
                }

                break;
            case "background-position":
                foreach (var item in ExpandBackgroundPosition(values, important))
                {
                    yield return item;
                }

                break;
            case "mask":
            case "-webkit-mask":
                foreach (var item in ExpandMask(values, important))
                {
                    yield return item;
                }

                break;
            case "border-image":
                if (CssBorderImage.TryParseShorthand(values, out var borderImage))
                {
                    yield return new PropertyDeclaration(PropertyId.BorderImageSource, borderImage.Source, important);
                    yield return new PropertyDeclaration(PropertyId.BorderImageSlice, borderImage.Slice, important);
                    yield return new PropertyDeclaration(PropertyId.BorderImageWidth, borderImage.Width, important);
                    yield return new PropertyDeclaration(PropertyId.BorderImageOutset, borderImage.Outset, important);
                    yield return new PropertyDeclaration(PropertyId.BorderImageRepeat, borderImage.Repeat, important);
                }

                break;
            case "border-image-source" or "border-image-slice" or "border-image-width" or "border-image-outset" or "border-image-repeat":
                {
                    var longhand = Names[name];
                    if (values.Count == 1 && IsCssWideKeyword(values[0]))
                    {
                        yield return new PropertyDeclaration(longhand, values[0], important);
                    }
                    else if (CssBorderImage.IsValid(longhand, values))
                    {
                        yield return new PropertyDeclaration(longhand, values.Count == 1 ? values[0] : new CssValueList(values), important);
                    }

                    break;
                }

            case "counter-reset" or "counter-increment" or "counter-set":
                {
                    var longhand = Names[name];
                    var value = values.Count == 1 ? values[0] : new CssValueList(values);
                    if (IsCssWideKeyword(value) || CssCounters.TryParse(value, 0, out _))
                    {
                        yield return new PropertyDeclaration(longhand, value, important);
                    }

                    break;
                }

            case "border":
                // CSS Backgrounds 3 §4.4: border also resets border-image.
                foreach (var longhand in BorderImageLonghands)
                {
                    yield return new PropertyDeclaration(longhand, InitialValue(longhand), important);
                }

                foreach (var value in values)
                {
                    if (IsBorderStyle(value))
                    {
                        foreach (var item in Box(PropertyId.BorderTopStyle, PropertyId.BorderRightStyle, PropertyId.BorderBottomStyle, PropertyId.BorderLeftStyle, [value], important))
                        {
                            yield return item;
                        }
                    }
                    else if (IsColorLike(value))
                    {
                        foreach (var item in Box(PropertyId.BorderTopColor, PropertyId.BorderRightColor, PropertyId.BorderBottomColor, PropertyId.BorderLeftColor, [value], important))
                        {
                            yield return item;
                        }
                    }
                    else
                    {
                        foreach (var item in Box(PropertyId.BorderTopWidth, PropertyId.BorderRightWidth, PropertyId.BorderBottomWidth, PropertyId.BorderLeftWidth, [value], important))
                        {
                            yield return item;
                        }
                    }
                }
                break;
            // CSS Scroll-Driven Animations 1 §3.1 — `scroll-timeline: <name> <axis>?`.
            case "scroll-timeline":
                yield return new PropertyDeclaration(PropertyId.ScrollTimelineName, values[0], important);
                yield return new PropertyDeclaration(PropertyId.ScrollTimelineAxis, values.Count > 1 ? values[1] : new CssKeyword("block"), important);
                break;
            // CSS Scroll-Driven Animations 1 §4.1 — `view-timeline: <name> <axis>?`.
            case "view-timeline":
                yield return new PropertyDeclaration(PropertyId.ViewTimelineName, values[0], important);
                yield return new PropertyDeclaration(PropertyId.ViewTimelineAxis, values.Count > 1 ? values[1] : new CssKeyword("block"), important);
                break;
            // CSS Sizing 4 §5.2. Each axis has its own optional auto keyword.
            case "contain-intrinsic-size":
                {
                    var index = 0;
                    var width = ReadAxis();
                    var height = index < values.Count ? ReadAxis() : width;
                    yield return new PropertyDeclaration(PropertyId.ContainIntrinsicWidth, width, important);
                    yield return new PropertyDeclaration(PropertyId.ContainIntrinsicHeight, height, important);
                    break;

                    CssValue ReadAxis()
                    {
                        var value = values[index++];
                        return value is CssKeyword { Name: "auto" } && index < values.Count
                            ? new CssValueList([value, values[index++]]) : value;
                    }
                }
            // CSS Multicol 1 §7.1 — `columns: <'column-width'> || <'column-count'>`.
            // Each component is `auto` or a length (width) / integer (count).
            case "columns":
                {
                    CssValue? colWidth = null, colCount = null;
                    foreach (var value in values)
                    {
                        if (value is CssNumber)
                        {
                            colCount = value;
                        }
                        else if (value is CssLength)
                        {
                            colWidth = value;
                        }
                        else if (value is CssKeyword { Name: "auto" }) { /* applies to whichever is unset */ }
                        else
                        {
                            colWidth ??= value;
                        }
                    }
                    yield return new PropertyDeclaration(PropertyId.ColumnWidth, colWidth ?? new CssKeyword("auto"), important);
                    yield return new PropertyDeclaration(PropertyId.ColumnCount, colCount ?? new CssKeyword("auto"), important);
                }
                break;
            // CSS Multicol 1 §6 — `column-rule: <'column-rule-width'> || <'column-rule-style'> || <'column-rule-color'>`.
            case "column-rule":
                {
                    CssValue? rColor = null, rStyle = null, rWidth = null;
                    foreach (var value in values)
                    {
                        if (IsBorderStyle(value))
                        {
                            rStyle = value;
                        }
                        else if (IsColorLike(value))
                        {
                            rColor = value;
                        }
                        else
                        {
                            rWidth = value;
                        }
                    }
                    yield return new PropertyDeclaration(PropertyId.ColumnRuleColor, rColor ?? new CssKeyword("currentColor"), important);
                    yield return new PropertyDeclaration(PropertyId.ColumnRuleStyle, rStyle ?? new CssKeyword("none"), important);
                    yield return new PropertyDeclaration(PropertyId.ColumnRuleWidth, rWidth ?? new CssKeyword("medium"), important);
                }
                break;
            // CSS Basic UI 4 §3.4 — `outline: <'outline-color'> || <'outline-style'> || <'outline-width'>`.
            // Omitted longhands reset to their initial value.
            case "outline":
                {
                    CssValue? oColor = null, oStyle = null, oWidth = null;
                    var automatic = false;
                    foreach (var value in values)
                    {
                        if (value is CssKeyword { Name: "auto" })
                        {
                            automatic = true;
                        }
                        else if (IsBorderStyle(value))
                        {
                            oStyle = value;
                        }
                        else if (IsColorLike(value))
                        {
                            oColor = value;
                        }
                        else
                        {
                            oWidth = value;
                        }
                    }
                    yield return new PropertyDeclaration(PropertyId.OutlineColor, oColor ?? new CssKeyword("auto"), important);
                    yield return new PropertyDeclaration(PropertyId.OutlineStyle, oStyle ?? new CssKeyword(automatic ? "auto" : "none"), important);
                    yield return new PropertyDeclaration(PropertyId.OutlineWidth, oWidth ?? new CssKeyword("medium"), important);
                }
                break;

            // ---- Flexbox shorthands ----
            case "flex":
                foreach (var item in ExpandFlex(values, important))
                {
                    yield return item;
                }

                break;
            case "flex-wrap" when values.Count == 2:
                yield return new PropertyDeclaration(PropertyId.FlexWrap, BalancedWrap(values), important);
                break;
            case "flex-flow":
                foreach (var item in ExpandFlexFlow(values, important))
                {
                    yield return item;
                }

                break;

            case "font-synthesis":
                {
                    // The grammar has already checked mutually exclusive keywords.
                    var weight = "none";
                    var style = "none";
                    var smallCaps = "none";
                    var position = "none";
                    foreach (var value in values)
                    {
                        switch (value)
                        {
                            case CssKeyword { Name: "weight" }: weight = "auto"; break;
                            case CssKeyword { Name: "style" }: style = "auto"; break;
                            case CssKeyword { Name: "oblique-only" }: style = "oblique-only"; break;
                            case CssKeyword { Name: "small-caps" }: smallCaps = "auto"; break;
                            case CssKeyword { Name: "position" }: position = "auto"; break;
                        }
                    }

                    yield return new PropertyDeclaration(PropertyId.FontSynthesisWeight, new CssKeyword(weight), important);
                    yield return new PropertyDeclaration(PropertyId.FontSynthesisStyle, new CssKeyword(style), important);
                    yield return new PropertyDeclaration(PropertyId.FontSynthesisSmallCaps, new CssKeyword(smallCaps), important);
                    yield return new PropertyDeclaration(PropertyId.FontSynthesisPosition, new CssKeyword(position), important);
                    break;
                }
            case "font-size-adjust" when values is [CssKeyword { Name: "ex-height" }, var adjustment]:
                yield return new PropertyDeclaration(PropertyId.FontSizeAdjust, adjustment, important);
                break;
            case "font-language-override" when values is [CssString language]:
                yield return new PropertyDeclaration(PropertyId.FontLanguageOverride, OpenTypeSettings.Language(language), important);
                break;

            // ---- Gap shorthands ----
            case "gap":
                yield return new PropertyDeclaration(PropertyId.RowGap, values[0], important);
                yield return new PropertyDeclaration(PropertyId.ColumnGap, values.Count > 1 ? values[1] : values[0], important);
                break;
            case "grid-gap":
                yield return new PropertyDeclaration(PropertyId.RowGap, values[0], important);
                yield return new PropertyDeclaration(PropertyId.ColumnGap, values.Count > 1 ? values[1] : values[0], important);
                break;
            case "grid-row-gap":
                yield return new PropertyDeclaration(PropertyId.RowGap, values[0], important);
                break;
            case "grid-column-gap":
                yield return new PropertyDeclaration(PropertyId.ColumnGap, values[0], important);
                break;

            // container: <'container-name'> [ / <'container-type'> ]? (CSS Conditional 5 §5.3)
            case "container":
                {
                    var (names, type) = SplitOnSlash(values);
                    yield return new PropertyDeclaration(PropertyId.ContainerName,
                        names.Count == 1 ? names[0] : new CssValueList(names), important);
                    yield return new PropertyDeclaration(PropertyId.ContainerType,
                        type switch { [var t] => t, { Count: > 1 } => new CssValueList(type), _ => new CssKeyword("normal") }, important);
                    break;
                }

            case "grid-template-areas":
            case "grid-template":
            case "grid-lanes":
            case "grid":
                {
                    var transpose = name == "grid-lanes" && values.Exists(static v => v is CssKeyword { Name: "row" });
                    if (!CssGridAreas.TryParse(values, transpose, out var areas))
                    {
                        break;
                    }
                    if (name == "grid-template-areas")
                    {
                        yield return new PropertyDeclaration(PropertyId.GridTemplateAreas, areas ?? values[0], important);
                        break;
                    }

                    var shorthand = name switch
                    {
                        "grid-template" => ExpandGridTemplate(values, areas, important),
                        "grid-lanes" => ExpandGridLanes(values, areas, important),
                        _ => ExpandGrid(values, areas, important),
                    };
                    foreach (var item in shorthand)
                    {
                        yield return item;
                    }

                    break;
                }
            case "grid-column":
                foreach (var item in ExpandSlashPair(PropertyId.GridColumnStart, PropertyId.GridColumnEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "grid-row":
                foreach (var item in ExpandSlashPair(PropertyId.GridRowStart, PropertyId.GridRowEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "grid-area":
                foreach (var item in ExpandGridArea(values, important))
                {
                    yield return item;
                }

                break;

            // SVG 2 §13.7.3: marker sets the three marker longhands.
            case "marker":
                yield return new PropertyDeclaration(PropertyId.MarkerStart, values[0], important);
                yield return new PropertyDeclaration(PropertyId.MarkerMid, values[0], important);
                yield return new PropertyDeclaration(PropertyId.MarkerEnd, values[0], important);
                break;

            case "align-content" or "align-self" or "align-items"
                or "justify-content" or "justify-self" or "justify-items":
                yield return new PropertyDeclaration(Names[name], AlignmentValue(values, 0, values.Count), important);
                break;
            case "place-content" or "place-items" or "place-self":
                {
                    // CSS Align §5.2, §6.4 and §7.4. A position can include
                    // an overflow modifier or a baseline preference.
                    var split = values.Count > 1 && (values[0] is CssKeyword { Name: "safe" or "unsafe" or "first" or "last" }
                        || values[0] is CssKeyword { Name: "baseline" } && values[1] is CssKeyword { Name: "first" or "last" }) ? 2 : 1;
                    var align = AlignmentValue(values, 0, split);
                    var justify = split < values.Count ? AlignmentValue(values, split, values.Count)
                        : name == "place-content" && values[0] is CssKeyword { Name: "first" or "last" or "baseline" }
                            ? new CssKeyword("start") : align;
                    var ids = ShorthandLonghands[name];
                    yield return new PropertyDeclaration(ids[0], align, important);
                    yield return new PropertyDeclaration(ids[1], justify, important);
                }
                break;

            // ---- Logical: margin/padding 2-value shorthands ----
            case "margin-inline":
                foreach (var item in TwoValue(PropertyId.MarginInlineStart, PropertyId.MarginInlineEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "margin-block":
                foreach (var item in TwoValue(PropertyId.MarginBlockStart, PropertyId.MarginBlockEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "padding-inline":
                foreach (var item in TwoValue(PropertyId.PaddingInlineStart, PropertyId.PaddingInlineEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "padding-block":
                foreach (var item in TwoValue(PropertyId.PaddingBlockStart, PropertyId.PaddingBlockEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "inset":
                foreach (var item in Box(PropertyId.Top, PropertyId.Right, PropertyId.Bottom, PropertyId.Left, values, important))
                {
                    yield return item;
                }

                break;
            case "inset-inline":
                foreach (var item in TwoValue(PropertyId.InsetInlineStart, PropertyId.InsetInlineEnd, values, important))
                {
                    yield return item;
                }

                break;
            case "inset-block":
                foreach (var item in TwoValue(PropertyId.InsetBlockStart, PropertyId.InsetBlockEnd, values, important))
                {
                    yield return item;
                }

                break;

            // ---- Logical: border shorthands ----
            case "border-inline-width":
                foreach (var item in TwoValue(PropertyId.BorderInlineStartWidth, PropertyId.BorderInlineEndWidth, values, important))
                {
                    yield return item;
                }

                break;
            case "border-inline-style":
                foreach (var item in TwoValue(PropertyId.BorderInlineStartStyle, PropertyId.BorderInlineEndStyle, values, important))
                {
                    yield return item;
                }

                break;
            case "border-inline-color":
                foreach (var item in TwoValue(PropertyId.BorderInlineStartColor, PropertyId.BorderInlineEndColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-block-width":
                foreach (var item in TwoValue(PropertyId.BorderBlockStartWidth, PropertyId.BorderBlockEndWidth, values, important))
                {
                    yield return item;
                }

                break;
            case "border-block-style":
                foreach (var item in TwoValue(PropertyId.BorderBlockStartStyle, PropertyId.BorderBlockEndStyle, values, important))
                {
                    yield return item;
                }

                break;
            case "border-block-color":
                foreach (var item in TwoValue(PropertyId.BorderBlockStartColor, PropertyId.BorderBlockEndColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-inline-start":
                foreach (var item in ExpandBorderSide(PropertyId.BorderInlineStartWidth, PropertyId.BorderInlineStartStyle, PropertyId.BorderInlineStartColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-inline-end":
                foreach (var item in ExpandBorderSide(PropertyId.BorderInlineEndWidth, PropertyId.BorderInlineEndStyle, PropertyId.BorderInlineEndColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-block-start":
                foreach (var item in ExpandBorderSide(PropertyId.BorderBlockStartWidth, PropertyId.BorderBlockStartStyle, PropertyId.BorderBlockStartColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-block-end":
                foreach (var item in ExpandBorderSide(PropertyId.BorderBlockEndWidth, PropertyId.BorderBlockEndStyle, PropertyId.BorderBlockEndColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-inline":
                foreach (var item in ExpandBorderSide(PropertyId.BorderInlineStartWidth, PropertyId.BorderInlineStartStyle, PropertyId.BorderInlineStartColor, values, important))
                {
                    yield return item;
                }

                foreach (var item in ExpandBorderSide(PropertyId.BorderInlineEndWidth, PropertyId.BorderInlineEndStyle, PropertyId.BorderInlineEndColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-block":
                foreach (var item in ExpandBorderSide(PropertyId.BorderBlockStartWidth, PropertyId.BorderBlockStartStyle, PropertyId.BorderBlockStartColor, values, important))
                {
                    yield return item;
                }

                foreach (var item in ExpandBorderSide(PropertyId.BorderBlockEndWidth, PropertyId.BorderBlockEndStyle, PropertyId.BorderBlockEndColor, values, important))
                {
                    yield return item;
                }

                break;

            // ---- Physical border-side shorthands (border-top, border-right, border-bottom, border-left) ----
            case "border-top":
                foreach (var item in ExpandBorderSide(PropertyId.BorderTopWidth, PropertyId.BorderTopStyle, PropertyId.BorderTopColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-right":
                foreach (var item in ExpandBorderSide(PropertyId.BorderRightWidth, PropertyId.BorderRightStyle, PropertyId.BorderRightColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-bottom":
                foreach (var item in ExpandBorderSide(PropertyId.BorderBottomWidth, PropertyId.BorderBottomStyle, PropertyId.BorderBottomColor, values, important))
                {
                    yield return item;
                }

                break;
            case "border-left":
                foreach (var item in ExpandBorderSide(PropertyId.BorderLeftWidth, PropertyId.BorderLeftStyle, PropertyId.BorderLeftColor, values, important))
                {
                    yield return item;
                }

                break;

            // ---- Scroll-margin / scroll-padding 4-value shorthands ----
            case "scroll-margin":
                foreach (var item in Box(PropertyId.ScrollMarginTop, PropertyId.ScrollMarginRight, PropertyId.ScrollMarginBottom, PropertyId.ScrollMarginLeft, values, important))
                {
                    yield return item;
                }

                break;
            case "scroll-padding":
                foreach (var item in Box(PropertyId.ScrollPaddingTop, PropertyId.ScrollPaddingRight, PropertyId.ScrollPaddingBottom, PropertyId.ScrollPaddingLeft, values, important))
                {
                    yield return item;
                }

                break;
            case "overscroll-behavior":
                yield return new PropertyDeclaration(PropertyId.OverscrollBehaviorX, values[0], important);
                yield return new PropertyDeclaration(PropertyId.OverscrollBehaviorY, values.Count > 1 ? values[1] : values[0], important);
                break;

            // ---- Text decoration shorthand ----
            case "text-wrap":
                var wrapMode = new CssKeyword("wrap");
                var wrapStyle = new CssKeyword("auto");
                foreach (var wrapKeyword in values.OfType<CssKeyword>())
                {
                    if (wrapKeyword.Name is "wrap" or "nowrap")
                    {
                        wrapMode = wrapKeyword;
                    }
                    else
                    {
                        wrapStyle = wrapKeyword;
                    }
                }

                yield return new PropertyDeclaration(PropertyId.TextWrapMode, wrapMode, important);
                yield return new PropertyDeclaration(PropertyId.TextWrapStyle, wrapStyle, important);
                break;
            case "text-decoration-line" or "text-underline-position" or "text-decoration-skip-self" or "text-decoration-skip-spaces"
                or "text-emphasis-style" or "text-emphasis-position" or "text-emphasis-skip" when TryGetPropertyId(name, out var decoration):
                yield return new PropertyDeclaration(decoration, CssTextDecoration.Keywords(decoration, values), important);
                break;
            case "text-decoration-inset":
                yield return new PropertyDeclaration(PropertyId.TextDecorationInset, CssTextDecoration.Inset(values), important);
                break;
            case "text-decoration-skip":
                var skipNone = values[0] is CssKeyword { Name: "none" };
                foreach (var slot in ShorthandLonghands["text-decoration-skip"])
                {
                    yield return new PropertyDeclaration(slot, skipNone
                        ? new CssKeyword(slot == PropertyId.TextDecorationSkipSelf ? "no-skip" : "none")
                        : InitialValue(slot), important);
                }
                break;
            case "text-emphasis":
                var (emphasisStyle, emphasisColor) = CssTextDecoration.Emphasis(values);
                yield return new PropertyDeclaration(PropertyId.TextEmphasisStyle, emphasisStyle, important);
                yield return new PropertyDeclaration(PropertyId.TextEmphasisColor, emphasisColor, important);
                break;
            case "text-decoration":
                foreach (var item in ExpandTextDecoration(values, important))
                {
                    yield return item;
                }

                break;

            // ---- Text shadow (CSS Text Decoration 3 §5) ----
            case "text-shadow":
                yield return new PropertyDeclaration(PropertyId.TextShadow,
                    values is [var wide] && IsCssWideKeyword(wide) ? wide : ParseTextShadow(values), important);
                break;

            case "text-align" when values is [CssKeyword alignment]:
                var all = alignment.Name == "justify-all" ? new CssKeyword("justify") : alignment;
                var last = alignment.Name is "justify-all" or "match-parent" ? all : InitialValue(PropertyId.TextAlignLast);
                yield return new PropertyDeclaration(PropertyId.TextAlignAll, all, important);
                yield return new PropertyDeclaration(PropertyId.TextAlignLast, last, important);
                break;

            case "text-justify" when values is [CssKeyword { Name: "distribute" }]:
                yield return new PropertyDeclaration(PropertyId.TextJustify, new CssKeyword("inter-character"), important);
                break;

            // CSS Text 3 §8.1 permits any order but computes the length first.
            case "text-indent" when values.Count > 1:
                values.Sort(static (a, b) => IndentOrder(a).CompareTo(IndentOrder(b)));
                yield return new PropertyDeclaration(PropertyId.TextIndent, new CssValueList(values), important);
                break;

            case "white-space-trim" when values.Count > 1:
                values.Sort(static (a, b) => TrimOrder(a).CompareTo(TrimOrder(b)));
                yield return new PropertyDeclaration(PropertyId.WhiteSpaceTrim, new CssValueList(values), important);
                break;

            case "white-space":
                foreach (var item in ExpandWhiteSpace(values, important))
                {
                    yield return item;
                }

                break;

            // ---- List shorthand ----
            case "list-style":
                foreach (var item in ExpandListStyle(values, important))
                {
                    yield return item;
                }

                break;

            // ---- Transition / Animation shorthands ----
            case "transition":
                foreach (var item in ExpandTransition(values, important))
                {
                    yield return item;
                }

                break;
            case "animation":
                foreach (var item in ExpandAnimation(values, important))
                {
                    yield return item;
                }

                break;

            // CSS Display 3 §2.1: the two-value `display` syntax
            // (<display-outside> <display-inside>) is normalized to its
            // single-keyword legacy equivalent.
            case "display" when values.Count == 2
                && values[0] is CssKeyword o && values[1] is CssKeyword inr:
                {
                    var (a, b) = (o.Name, inr.Name);
                    // Accept either order of outer/inner.
                    var outer = a is "block" or "inline" or "run-in" ? a : b;
                    var inner = outer == a ? b : a;
                    var normalized = (outer, inner) switch
                    {
                        ("block", "flow") => "block",
                        ("block", "flow-root") => "flow-root",
                        ("inline", "flow") => "inline",
                        ("inline", "flow-root") => "inline-block",
                        ("block", "flex") => "flex",
                        ("inline", "flex") => "inline-flex",
                        ("block", "grid") => "grid",
                        ("inline", "grid") => "inline-grid",
                        ("block", "grid-lanes") => "grid-lanes",
                        ("inline", "grid-lanes") => "inline-grid-lanes",
                        ("block", "table") => "table",
                        ("inline", "table") => "inline-table",
                        _ => null,
                    };
                    if (normalized is not null)
                    {
                        yield return new PropertyDeclaration(PropertyId.Display, new CssKeyword(normalized), important);
                    }
                    else
                    {
                        yield return new PropertyDeclaration(PropertyId.Display, new CssValueList(values), important);
                    }
                }
                break;
            // Compositing 1 §3.4.1 and §3.4.2: one keyword each.
            // CSS Break 3 §5.4: slice | clone.
            case "box-decoration-break":
                if (values.Count == 1 && IsValidLonghandValue(PropertyId.BoxDecorationBreak, values[0]))
                {
                    yield return new PropertyDeclaration(PropertyId.BoxDecorationBreak, values[0], important);
                }

                break;
            case "mix-blend-mode" or "isolation":
                {
                    var compositingId = name == "isolation" ? PropertyId.Isolation : PropertyId.MixBlendMode;
                    if (values.Count == 1 && IsValidLonghandValue(compositingId, values[0]))
                    {
                        yield return new PropertyDeclaration(compositingId, values[0], important);
                    }
                }
                break;

            // Compositing 1 §3.4.3: `background-blend-mode` is <blend-mode>#,
            // one entry per background layer. The comma artifacts are dropped
            // so the value is one clean entry per layer.
            case "background-blend-mode":
                {
                    var modes = new List<CssValue>();
                    var valid = values.Count % 2 == 1;
                    for (var i = 0; valid && i < values.Count; i++)
                    {
                        var separator = values[i] is CssKeyword { Name: "" or "," };
                        valid = separator == (i % 2 == 1)
                            && (separator || IsValidLonghandValue(PropertyId.BackgroundBlendMode, values[i])
                                && (values.Count == 1 || !IsCssWideKeyword(values[i])));
                        if (valid && !separator)
                        {
                            modes.Add(values[i]);
                        }
                    }

                    if (valid)
                    {
                        yield return new PropertyDeclaration(PropertyId.BackgroundBlendMode,
                            modes.Count == 1 ? modes[0] : new CssValueList(modes), important);
                    }
                }
                break;

            case "shape-outside":
                if (CssBasicShapeParser.TryParseShapeOutside(values) is { } shapeOutside)
                {
                    yield return new PropertyDeclaration(PropertyId.ShapeOutside, shapeOutside, important);
                }
                else if (values.Count == 1 && (values[0] is CssKeyword { Name: "none" }
                    or CssUrl or CssFunctionValue || IsCssWideKeyword(values[0])))
                {
                    yield return new PropertyDeclaration(PropertyId.ShapeOutside, values[0], important);
                }
                break;

            case "d":
                if (values is [CssString data])
                {
                    yield return new PropertyDeclaration(PropertyId.D, CssPathData.ParseSvg(data.Value), important);
                }
                else if (values is [CssFunctionValue { Name: "path" } function] && CssPathData.TryParseSvgFunction(function.Arguments) is { } path)
                {
                    yield return new PropertyDeclaration(PropertyId.D, path, important);
                }
                else if (values is [CssKeyword pathKeyword])
                {
                    yield return new PropertyDeclaration(PropertyId.D, pathKeyword, important);
                }
                break;

            // CSS Masking 1 §7 — clip-path: none | <basic-shape> || <geometry-box> | url()
            case "clip-path":
                {
                    var clipPath = CssBasicShapeParser.TryParseClipPath(values);
                    if (clipPath is not null)
                    {
                        yield return new PropertyDeclaration(PropertyId.ClipPath, clipPath, important);
                    }
                    else if (values.Count == 1)
                    {
                        yield return new PropertyDeclaration(PropertyId.ClipPath, values[0], important);
                    }
                }
                break;

            default:
                if (TryGetPropertyId(name, out var id))
                {
                    var value = values.Count == 1 ? values[0] : new CssValueList(values);
                    // Drop declarations whose value is invalid for the property
                    // (CSS Syntax 3 §8.2). Validation is permissive by default —
                    // see IsValidLonghandValue — so only properties with an
                    // explicit rule reject anything.
                    if (values.Count == 1 && !IsValidLonghandValue(id, value))
                    {
                        break;
                    }

                    if (!TransformParser.IsValidDeclaration(id, value))
                    {
                        break;
                    }

                    yield return new PropertyDeclaration(id, value, important);
                }
                break;
        }
    }

    private static CssValue AlignmentValue(List<CssValue> values, int start, int end)
    {
        // CSS Align §4.1 defines flex-start and flex-end as legacy aliases.
        // Limit this mapping to positions so custom identifiers keep their names.
        var position = values[end - 1] switch
        {
            CssKeyword { Name: "flex-start" } => new CssKeyword("flow-start"),
            CssKeyword { Name: "flex-end" } => new CssKeyword("flow-end"),
            var other => other,
        };
        if (start == end - 1)
        {
            return position;
        }

        return values[start] is CssKeyword { Name: "baseline" }
            ? new CssValueList([position, values[start]])
            : new CssValueList([values[start], position]);
    }

    // Per-property value validation. Permissive by default (returns true): only
    // properties with an explicit rule reject values, so adding a rule never
    // changes behavior for any other property. CSS-wide keywords always pass.
    internal static bool IsValidLonghandValue(PropertyId id, CssValue value)
    {
        if (IsCssWideKeyword(value))
        {
            return true;
        }

        return id switch
        {
            // Compositing 1 §3.4.1 and §3.4.3: <blend-mode>, and plus-lighter
            // for mix-blend-mode.
            PropertyId.MixBlendMode => value is CssKeyword { Name: "plus-lighter" } || IsBlendModeKeyword(value),
            PropertyId.BackgroundBlendMode => IsBlendModeKeyword(value),
            // Compositing 1 §3.4.2: auto | isolate.
            PropertyId.Isolation => value is CssKeyword { Name: "auto" or "isolate" },
            PropertyId.BoxDecorationBreak => value is CssKeyword { Name: "slice" or "clone" },
            // CSS Fonts 4 §7.9: auto | none.
            PropertyId.FontOpticalSizing => value is CssKeyword { Name: "auto" or "none" },
            // CSS Fonts 4 §2.8: auto | none.
            PropertyId.FontSynthesisWeight or PropertyId.FontSynthesisSmallCaps
                or PropertyId.FontSynthesisPosition => value is CssKeyword { Name: "auto" or "none" },
            PropertyId.FontSynthesisStyle => value is CssKeyword { Name: "auto" or "none" or "oblique-only" },
            // CSS Box Model 3 §4 and SVG 2 §7: padding and radii must be non-negative.
            PropertyId.R or PropertyId.Rx or PropertyId.Ry
                or PropertyId.PaddingTop or PropertyId.PaddingRight or PropertyId.PaddingBottom or PropertyId.PaddingLeft
                or PropertyId.PaddingInlineStart or PropertyId.PaddingInlineEnd
                or PropertyId.PaddingBlockStart or PropertyId.PaddingBlockEnd or PropertyId.ShapeMargin
                => !IsNegativeLengthValue(value),
            _ => true,
        };
    }

    private static bool IsCssWideKeyword(CssValue value)
        => value is CssKeyword { Name: "inherit" or "initial" or "unset" or "revert" or "revert-layer" or "revert-rule" };

    private static bool IsBlendModeKeyword(CssValue value) => value is CssKeyword
    {
        Name: "normal" or "multiply" or "screen" or "overlay" or "darken" or "lighten" or "color-dodge"
            or "color-burn" or "hard-light" or "soft-light" or "difference" or "exclusion" or "hue"
            or "saturation" or "color" or "luminosity",
    };

    // True when the value is a statically-negative length / number / percentage.
    // calc() and keywords are not statically negative, so they pass.
    private static bool IsNegativeLengthValue(CssValue value) => value switch
    {
        CssLength l => l.Value < 0,
        CssNumber n => n.Value < 0,
        CssPercentage p => p.Value < 0,
        CssDimension d => d.Value < 0,
        _ => false,
    };

    private static IEnumerable<PropertyDeclaration> Box(
        PropertyId top,
        PropertyId right,
        PropertyId bottom,
        PropertyId left,
        List<CssValue> values,
        bool important)
    {
        var actual = FourValues(values);

        yield return new PropertyDeclaration(top, actual[0], important);
        yield return new PropertyDeclaration(right, actual[1], important);
        yield return new PropertyDeclaration(bottom, actual[2], important);
        yield return new PropertyDeclaration(left, actual[3], important);
    }

    private static CssValue[] FourValues(List<CssValue> values) => values.Count switch
    {
        1 => [values[0], values[0], values[0], values[0]],
        2 => [values[0], values[1], values[0], values[1]],
        3 => [values[0], values[1], values[2], values[1]],
        _ => [values[0], values[1], values[2], values[3]],
    };

    private static IEnumerable<PropertyDeclaration> ExpandCorners(List<CssValue> values, bool important)
    {
        var slash = values.FindIndex(static value => value is CssKeyword { Name: "/" });
        var horizontal = slash < 0 ? values : values[..slash];
        var vertical = slash < 0 ? horizontal : values[(slash + 1)..];
        if (horizontal.Count is < 1 or > 4 || vertical.Count is < 1 or > 4)
        {
            yield break;
        }

        var x = FourValues(horizontal);
        var y = slash < 0 ? x : FourValues(vertical);
        var corners = ShorthandLonghands["border-radius"];
        for (var i = 0; i < corners.Length; i++)
        {
            var radius = x[i] == y[i] ? x[i] : new CssValueList([x[i], y[i]]);
            yield return new PropertyDeclaration(corners[i], radius, important);
        }
    }

    private static IEnumerable<PropertyDeclaration> TwoValue(
        PropertyId start,
        PropertyId end,
        List<CssValue> values,
        bool important)
    {
        yield return new PropertyDeclaration(start, values[0], important);
        yield return new PropertyDeclaration(end, values.Count > 1 ? values[1] : values[0], important);
    }

    private static IEnumerable<PropertyDeclaration> ExpandFont(List<CssValue> values, bool important)
    {
        CssValue? style = null, weight = null, stretch = null, caps = null, lineHeight = null;
        CssValue size, family;
        if (values is [CssKeyword system] && IsSystemFontKeyword(system.Name))
        {
            // Use the default UI metrics until the host supplies system fonts.
            size = new CssKeyword("medium");
            family = new CssKeyword("sans-serif");
        }
        else
        {
            // The required font-size separates the optional style controls
            // from the optional line-height and required family list.
            var sizeIndex = values.FindIndex(IsFontSizeValue);
            if (sizeIndex < 0)
            {
                yield break;
            }

            for (var i = 0; i < sizeIndex; i++)
            {
                switch (values[i])
                {
                    case CssKeyword { Name: "italic" or "oblique" or "left" or "right" } slant:
                        style = i + 1 < sizeIndex && values[i + 1] is CssAngle or CssCalc { Expression.Type: NumericType.Angle }
                            ? new CssValueList([slant, values[++i]]) : slant;
                        break;
                    case CssKeyword { Name: "small-caps" } variant: caps = variant; break;
                    case CssKeyword { Name: "bold" or "bolder" or "lighter" } bold: weight = bold; break;
                    case CssNumber or CssCalc { Expression.Type: NumericType.Number }: weight = values[i]; break;
                    case CssKeyword k when IsFontStretchKeyword(k.Name): stretch = k; break;
                }
            }

            size = values[sizeIndex] is CssNumber { Value: 0 } ? CssLength.Zero : values[sizeIndex];
            var index = sizeIndex + 1;
            if (index + 1 < values.Count && values[index] is CssKeyword { Name: "/" })
            {
                lineHeight = values[index + 1];
                index += 2;
            }

            if (index >= values.Count)
            {
                yield break;
            }

            family = index == values.Count - 1 ? values[index] : new CssValueList(values.GetRange(index, values.Count - index));
        }

        // CSS Fonts 4 §3.10 also resets the feature controls that the
        // shorthand cannot express, including every other font variant.
        foreach (var id in ShorthandLonghands["font"])
        {
            var value = id switch
            {
                PropertyId.FontStyle => style,
                PropertyId.FontWeight => weight ?? new CssKeyword("normal"),
                PropertyId.FontStretch => stretch,
                PropertyId.FontVariantCaps => caps,
                PropertyId.FontSize => size,
                PropertyId.LineHeight => lineHeight,
                PropertyId.FontFamily => family,
                _ => null,
            };
            yield return new PropertyDeclaration(id, value ?? InitialValue(id), important);
        }
    }

    private static bool IsFontSizeValue(CssValue v)
        => v is CssLength or CssDimension or CssPercentage or CssNumber { Value: 0 }
            or CssCalc { Expression.Type: NumericType.Length or NumericType.Percentage or NumericType.LengthPercentage }
            || (v is CssKeyword k && (k.Name is "xx-small" or "x-small" or "small" or "medium"
                or "large" or "x-large" or "xx-large" or "xxx-large" or "smaller" or "larger" or "math"));

    private static bool IsFontStretchKeyword(string name)
        => name is "ultra-condensed" or "extra-condensed" or "condensed" or "semi-condensed"
            or "semi-expanded" or "expanded" or "extra-expanded" or "ultra-expanded";

    internal static bool IsSystemFontKeyword(string name)
        => name is "caption" or "icon" or "menu" or "message-box" or "small-caption" or "status-bar";

    private static IEnumerable<PropertyDeclaration> ExpandBackground(List<CssValue> values, bool important)
    {
        // CSS Backgrounds 3 §3.4 — the `background` shorthand sets the
        // background-* longhands. The value is a comma-separated list of layers
        // ( [ <bg-layer> , ]* <final-bg-layer> ). `background-color` may only
        // appear in the final layer; every layer that omits a given longhand
        // resets it to its initial value.
        var layers = SplitTopLevelCommas(values);
        if (layers.Count == 0)
        {
            yield break;
        }

        var parsedLayers = new List<BackgroundLayerComponents>(layers.Count);
        CssValue color = CssColor.Transparent;
        for (var i = 0; i < layers.Count; i++)
        {
            var isFinal = i == layers.Count - 1;
            if (ParseBackgroundLayer(layers[i], isFinal) is not var (parsed, layerColor))
            {
                yield break;
            }

            if (isFinal && layerColor is not null)
            {
                color = layerColor;
            }

            parsedLayers.Add(parsed);
        }

        // CSS Backgrounds 3 §3.4 — background-color is not layered; it takes the
        // final layer's color (initial transparent otherwise).
        yield return new PropertyDeclaration(PropertyId.BackgroundColor, color, important);
        yield return Layered(PropertyId.BackgroundImage, static l => l.Image);
        yield return Layered(PropertyId.BackgroundPositionX, static l => l.PositionX);
        yield return Layered(PropertyId.BackgroundPositionY, static l => l.PositionY);
        yield return Layered(PropertyId.BackgroundSize, static l => l.Size);
        yield return Layered(PropertyId.BackgroundRepeat, static l => l.Repeat);
        yield return Layered(PropertyId.BackgroundAttachment, static l => l.Attachment);
        yield return Layered(PropertyId.BackgroundOrigin, static l => l.Origin);
        yield return Layered(PropertyId.BackgroundClip, static l => l.Clip);

        PropertyDeclaration Layered(PropertyId id, Func<BackgroundLayerComponents, CssValue> component)
            => new(id, CssBackground.JoinLayers([.. parsedLayers.Select(component)]), important);
    }

    // CSS Backgrounds 4 §3.4 — background-position is a shorthand for
    // background-position-x and background-position-y, one position per layer.
    private static IEnumerable<PropertyDeclaration> ExpandBackgroundPosition(List<CssValue> values, bool important)
    {
        var xs = new List<CssValue>();
        var ys = new List<CssValue>();
        foreach (var layer in SplitTopLevelCommas(values))
        {
            if (!CssBackground.TrySplitPosition(layer, out var x, out var y))
            {
                yield break;
            }

            xs.Add(Components(x));
            ys.Add(Components(y));
        }

        if (xs.Count == 0)
        {
            yield break;
        }

        yield return new PropertyDeclaration(PropertyId.BackgroundPositionX, CssBackground.JoinLayers(xs), important);
        yield return new PropertyDeclaration(PropertyId.BackgroundPositionY, CssBackground.JoinLayers(ys), important);
    }

    private static CssValue Components(IReadOnlyList<CssValue> values)
        => values.Count == 1 ? values[0] : new CssValueList(values);

    private readonly record struct BackgroundLayerComponents(
        CssValue Image,
        CssValue PositionX,
        CssValue PositionY,
        CssValue Size,
        CssValue Repeat,
        CssValue Attachment,
        CssValue Origin,
        CssValue Clip);

    /// <summary>
    /// Parse a single <c>&lt;bg-layer&gt;</c> per CSS Backgrounds 3 §3.4. Any
    /// omitted component resets to its initial value. The optional
    /// <c>&lt;position&gt; [ / &lt;size&gt; ]?</c> is slash-separated. When two
    /// box keywords (border-box / padding-box / content-box) are present, the
    /// first sets <c>background-origin</c> and the second <c>background-clip</c>;
    /// a single box keyword sets both. <paramref name="allowColor"/> is true only
    /// for the final layer, where a <c>background-color</c> is permitted.
    /// </summary>
    private static (BackgroundLayerComponents Layer, CssValue? Color)? ParseBackgroundLayer(
        List<CssValue> values,
        bool allowColor)
    {
        CssValue? image = null;
        CssValue? repeat = null;
        CssValue? attachment = null;
        CssValue? color = null;
        var boxes = new List<CssValue>();
        var positionValues = new List<CssValue>();
        var sizeValues = new List<CssValue>();

        // The optional `<position> [ / <size> ]?` puts the size right after the
        // slash. Only the size component(s) immediately after the slash belong
        // to background-size; any following keywords (attachment, box) are
        // parsed normally once the size run ends.
        var afterSlash = false;
        foreach (var v in values)
        {
            if (v is CssKeyword { Name: "/" })
            {
                afterSlash = true;
                continue;
            }

            if (afterSlash)
            {
                if (IsBackgroundSizeComponent(v))
                {
                    sizeValues.Add(v);
                    continue;
                }
                afterSlash = false; // size run ended; fall through to normal routing.
            }

            if (image is null && IsBackgroundImage(v))
            {
                image = v;
            }
            else if (repeat is null && v is CssKeyword rk && IsBackgroundRepeatKeyword(rk.Name))
            {
                repeat = v;
            }
            else if (attachment is null && v is CssKeyword ak && IsBackgroundAttachmentKeyword(ak.Name))
            {
                attachment = v;
            }
            else if (v is CssKeyword bk && IsBackgroundBoxKeyword(bk.Name))
            {
                boxes.Add(v);
            }
            else if (v is CssLength or CssPercentage or CssNumber or CssCalc
                || (v is CssKeyword pk && IsBackgroundPositionKeyword(pk.Name)))
            {
                positionValues.Add(v);
            }
            else if (allowColor && color is null && IsColorLike(v))
            {
                color = v;
            }
        }

        var size = sizeValues.Count switch
        {
            0 => new CssKeyword("auto"),
            1 => sizeValues[0],
            _ => new CssValueList(sizeValues),
        };

        IReadOnlyList<CssValue> positionX = [new CssPercentage(0)];
        IReadOnlyList<CssValue> positionY = [new CssPercentage(0)];
        if (positionValues.Count > 0 && !CssBackground.TrySplitPosition(positionValues, out positionX, out positionY))
        {
            return null;
        }

        // First box → origin, second → clip; one box sets both (§3.4).
        var origin = boxes.Count > 0 ? boxes[0] : new CssKeyword("padding-box");
        var clip = boxes.Count > 1 ? boxes[1] : (boxes.Count == 1 ? boxes[0] : new CssKeyword("border-box"));

        var layer = new BackgroundLayerComponents(
            image ?? new CssKeyword("none"),
            Components(positionX),
            Components(positionY),
            size,
            repeat ?? new CssKeyword("repeat"),
            attachment ?? new CssKeyword("scroll"),
            origin,
            clip);
        return (layer, color);
    }

    /// <summary>
    /// CSS Masking 1 §7.5 — the <c>mask</c> shorthand sets the eight mask-* longhands.
    /// Single-layer support: classifies each component and resets omitted longhands to
    /// their initial value. The optional <c>&lt;position&gt; [ / &lt;size&gt; ]?</c> is
    /// slash-separated; two geometry-box keywords set mask-origin then mask-clip.
    /// </summary>
    private static IEnumerable<PropertyDeclaration> ExpandMask(List<CssValue> values, bool important)
    {
        CssValue? image = null, mode = null, repeat = null, composite = null;
        var boxes = new List<CssValue>();
        var positionValues = new List<CssValue>();
        var sizeValues = new List<CssValue>();
        var afterSlash = false;

        foreach (var v in values)
        {
            if (v is CssKeyword { Name: "/" }) { afterSlash = true; continue; }
            if (afterSlash)
            {
                if (IsBackgroundSizeComponent(v)) { sizeValues.Add(v); continue; }
                afterSlash = false;
            }

            if (image is null && IsBackgroundImage(v))
            {
                image = v;
            }
            else if (mode is null && v is CssKeyword mk && IsMaskModeKeyword(mk.Name))
            {
                mode = v;
            }
            else if (repeat is null && v is CssKeyword rk && IsBackgroundRepeatKeyword(rk.Name))
            {
                repeat = v;
            }
            else if (composite is null && v is CssKeyword ck && IsMaskCompositeKeyword(ck.Name))
            {
                composite = v;
            }
            else if (v is CssKeyword bk && IsMaskGeometryBoxKeyword(bk.Name))
            {
                boxes.Add(v);
            }
            else if (v is CssLength or CssPercentage or CssNumber
                || (v is CssKeyword pk && IsBackgroundPositionKeyword(pk.Name)))
            {
                positionValues.Add(v);
            }
        }

        var size = sizeValues.Count switch { 0 => new CssKeyword("auto"), 1 => sizeValues[0], _ => new CssValueList(sizeValues) };
        CssValue position = positionValues.Count switch { 0 => new CssKeyword("0% 0%"), 1 => positionValues[0], _ => new CssValueList(positionValues) };
        var origin = boxes.Count > 0 ? boxes[0] : new CssKeyword("border-box");
        var clip = boxes.Count > 1 ? boxes[1] : (boxes.Count == 1 ? boxes[0] : new CssKeyword("border-box"));

        yield return new PropertyDeclaration(PropertyId.MaskImage, image ?? new CssKeyword("none"), important);
        yield return new PropertyDeclaration(PropertyId.MaskMode, mode ?? new CssKeyword("match-source"), important);
        yield return new PropertyDeclaration(PropertyId.MaskPosition, position, important);
        yield return new PropertyDeclaration(PropertyId.MaskSize, size, important);
        yield return new PropertyDeclaration(PropertyId.MaskRepeat, repeat ?? new CssKeyword("repeat"), important);
        yield return new PropertyDeclaration(PropertyId.MaskOrigin, origin, important);
        yield return new PropertyDeclaration(PropertyId.MaskClip, clip, important);
        yield return new PropertyDeclaration(PropertyId.MaskComposite, composite ?? new CssKeyword("add"), important);
    }

    private static bool IsMaskModeKeyword(string name)
        => name is "alpha" or "luminance" or "match-source";

    private static bool IsMaskCompositeKeyword(string name)
        => name is "add" or "subtract" or "intersect" or "exclude";

    private static bool IsMaskGeometryBoxKeyword(string name)
        => name is "border-box" or "padding-box" or "content-box"
            or "fill-box" or "stroke-box" or "view-box" or "no-clip";

    private static bool IsBackgroundImage(CssValue v)
        => v is CssUrl
            || v is CssGradient
            || v is CssKeyword { Name: "none" }
            || v is CssFunctionValue { Name: "linear-gradient" or "radial-gradient" or "conic-gradient" or "repeating-linear-gradient" or "repeating-radial-gradient" or "repeating-conic-gradient" or "image-set" or "image" or "cross-fade" or "url" };

    private static bool IsBackgroundRepeatKeyword(string name)
        => name is "repeat" or "no-repeat" or "repeat-x" or "repeat-y" or "space" or "round";

    private static bool IsBackgroundSizeComponent(CssValue v)
        => v is CssLength or CssPercentage or CssNumber or CssCalc
            or CssKeyword { Name: "auto" or "cover" or "contain" }
            or CssFunctionValue { Name: "calc" };

    private static bool IsBackgroundAttachmentKeyword(string name)
        => name is "scroll" or "fixed" or "local";

    private static bool IsBackgroundBoxKeyword(string name)
        => name is "border-box" or "padding-box" or "content-box";

    private static bool IsBackgroundPositionKeyword(string name)
        => name is "left" or "right" or "top" or "bottom" or "center";

    private static IEnumerable<PropertyDeclaration> ExpandFlex(List<CssValue> values, bool important)
    {
        // flex: none | <flex-grow> [<flex-shrink> || <flex-basis>] | auto
        if (values.Count == 1 && values[0] is CssKeyword { Name: "none" })
        {
            yield return new PropertyDeclaration(PropertyId.FlexGrow, new CssNumber(0), important);
            yield return new PropertyDeclaration(PropertyId.FlexShrink, new CssNumber(0), important);
            yield return new PropertyDeclaration(PropertyId.FlexBasis, new CssKeyword("auto"), important);
            yield break;
        }
        if (values.Count == 1 && values[0] is CssKeyword { Name: "auto" })
        {
            yield return new PropertyDeclaration(PropertyId.FlexGrow, new CssNumber(1), important);
            yield return new PropertyDeclaration(PropertyId.FlexShrink, new CssNumber(1), important);
            yield return new PropertyDeclaration(PropertyId.FlexBasis, new CssKeyword("auto"), important);
            yield break;
        }
        if (values.Count == 1 && values[0] is CssKeyword { Name: "initial" })
        {
            yield return new PropertyDeclaration(PropertyId.FlexGrow, new CssNumber(0), important);
            yield return new PropertyDeclaration(PropertyId.FlexShrink, new CssNumber(1), important);
            yield return new PropertyDeclaration(PropertyId.FlexBasis, new CssKeyword("auto"), important);
            yield break;
        }

        CssValue grow = new CssNumber(1);
        CssValue shrink = new CssNumber(1);
        CssValue basis = new CssLength(0, CssLengthUnit.Px);
        var seenGrow = false;
        var seenShrink = false;
        var seenBasis = false;

        foreach (var v in values)
        {
            if (!seenGrow && v is CssNumber gNum)
            {
                grow = gNum;
                seenGrow = true;
            }
            else if (seenGrow && !seenShrink && v is CssNumber sNum)
            {
                shrink = sNum;
                seenShrink = true;
            }
            else if (!seenBasis && IsBasisValue(v))
            {
                basis = v;
                seenBasis = true;
            }
        }

        // single number means flex-grow only; basis becomes 0.
        if (values.Count == 1 && seenGrow && !seenBasis)
        {
            basis = new CssLength(0, CssLengthUnit.Px);
        }

        yield return new PropertyDeclaration(PropertyId.FlexGrow, grow, important);
        yield return new PropertyDeclaration(PropertyId.FlexShrink, shrink, important);
        yield return new PropertyDeclaration(PropertyId.FlexBasis, basis, important);
    }

    private static bool IsBasisValue(CssValue value)
        => value is CssLength or CssPercentage or CssCalcSize or CssKeyword { Name: "auto" or "content" or "min-content" or "max-content" or "fit-content" }
            or CssFunctionValue { Name: "fit-content" or "calc" } or CssCalc { Expression.Type: not NumericType.Number };

    private static CssValue BalancedWrap(List<CssValue> values) => values.Exists(static value => value is CssKeyword { Name: "wrap-reverse" })
        ? new CssValueList([new CssKeyword("wrap-reverse"), new CssKeyword("balance")])
        : new CssKeyword("balance");

    private static IEnumerable<PropertyDeclaration> ExpandFlexFlow(List<CssValue> values, bool important)
    {
        if (values is [var global] && IsCssWideKeyword(global))
        {
            yield return new PropertyDeclaration(PropertyId.FlexDirection, global, important);
            yield return new PropertyDeclaration(PropertyId.FlexWrap, global, important);
            yield break;
        }

        CssValue direction = new CssKeyword("row");
        CssValue wrap = new CssKeyword("nowrap");
        foreach (var v in values)
        {
            if (v is CssKeyword k)
            {
                if (k.Name is "row" or "row-reverse" or "column" or "column-reverse")
                {
                    direction = v;
                }
                else if (k.Name is "nowrap" or "wrap" or "wrap-reverse")
                {
                    wrap = v;
                }
            }
        }

        yield return new PropertyDeclaration(PropertyId.FlexDirection, direction, important);
        yield return new PropertyDeclaration(PropertyId.FlexWrap,
            values.Exists(static value => value is CssKeyword { Name: "balance" }) ? BalancedWrap(values) : wrap, important);
    }

    private static IEnumerable<PropertyDeclaration> ExpandSlashPair(
        PropertyId start,
        PropertyId end,
        List<CssValue> values,
        bool important)
    {
        var (before, after) = SplitOnSlash(values);
        var startValue = before.Count == 1 ? before[0] : new CssValueList(before);
        yield return new PropertyDeclaration(start, startValue, important);
        if (after is null)
        {
            yield return new PropertyDeclaration(end, GridPlacement.Omitted(startValue), important);
        }
        else
        {
            var endValue = after.Count == 1 ? after[0] : new CssValueList(after);
            yield return new PropertyDeclaration(end, endValue, important);
        }
    }

    private static (List<CssValue> Before, List<CssValue>? After) SplitOnSlash(List<CssValue> values)
    {
        var idx = values.FindIndex(v => v is CssKeyword { Name: "/" });
        if (idx < 0)
        {
            return (values, null);
        }

        return (values.Take(idx).ToList(), values.Skip(idx + 1).ToList());
    }

    private static IEnumerable<PropertyDeclaration> ExpandGridArea(List<CssValue> values, bool important)
    {
        // grid-area: <row-start> [/ <column-start> [/ <row-end> [/ <column-end>]]]
        var parts = new List<List<CssValue>>();
        var current = new List<CssValue>();
        foreach (var v in values)
        {
            if (v is CssKeyword { Name: "/" })
            {
                parts.Add(current);
                current = [];
            }
            else
            {
                current.Add(v);
            }
        }
        parts.Add(current);

        CssValue Pick(int i) => parts.Count > i && parts[i].Count > 0
            ? (parts[i].Count == 1 ? parts[i][0] : new CssValueList(parts[i]))
            : new CssKeyword("auto");

        var rowStart = Pick(0);
        var colStart = parts.Count > 1 ? Pick(1) : GridPlacement.Omitted(rowStart);
        var rowEnd = parts.Count > 2 ? Pick(2) : GridPlacement.Omitted(rowStart);
        var colEnd = parts.Count > 3 ? Pick(3) : GridPlacement.Omitted(colStart);

        yield return new PropertyDeclaration(PropertyId.GridRowStart, rowStart, important);
        yield return new PropertyDeclaration(PropertyId.GridColumnStart, colStart, important);
        yield return new PropertyDeclaration(PropertyId.GridRowEnd, rowEnd, important);
        yield return new PropertyDeclaration(PropertyId.GridColumnEnd, colEnd, important);
    }

    private static IEnumerable<PropertyDeclaration> ExpandGridTemplate(List<CssValue> values, CssGridAreas? areas, bool important)
    {
        var (before, after) = SplitOnSlash(values);
        var none = new CssKeyword("none");
        CssValue rows;
        if (areas is null)
        {
            rows = Component(before);
        }
        else
        {
            // Each string starts a new row. If the next term is a line
            // name, another row, or the end of the list, this row is auto.
            var tracks = new List<CssValue>(before.Count);
            for (var i = 0; i < before.Count; i++)
            {
                var value = before[i];
                if (value is CssString)
                {
                    if (i + 1 == before.Count || before[i + 1] is CssString or CssFunctionValue { Name: "LeftSquare" })
                    {
                        tracks.Add(new CssKeyword("auto"));
                    }
                }
                else if (value is CssFunctionValue { Name: "LeftSquare" } group)
                {
                    if (group.Arguments.Count == 0)
                    {
                        continue;
                    }
                    if (tracks.Count != 0 && tracks[^1] is CssFunctionValue { Name: "LeftSquare" } previous)
                    {
                        tracks[^1] = new CssFunctionValue(group.Name, [.. previous.Arguments, .. group.Arguments]);
                    }
                    else
                    {
                        tracks.Add(group);
                    }
                }
                else
                {
                    tracks.Add(value);
                }
            }
            rows = Component(tracks);
        }

        yield return new PropertyDeclaration(PropertyId.GridTemplateAreas, areas is null ? none : areas, important);
        yield return new PropertyDeclaration(PropertyId.GridTemplateRows, rows, important);
        yield return new PropertyDeclaration(PropertyId.GridTemplateColumns, after is null ? none : Component(after), important);

        static CssValue Component(List<CssValue> list) => list.Count == 1 ? list[0] : new CssValueList(list);
    }

    // CSS Grid 2 §7.8: grid sets the explicit grid from a grid-template value,
    // or one axis of it with auto-flow for the other axis. It resets the
    // implicit grid properties that its value leaves out.
    private static IEnumerable<PropertyDeclaration> ExpandGrid(List<CssValue> values, CssGridAreas? areas, bool important)
    {
        var (before, after) = SplitOnSlash(values);
        var rowFlow = before.Exists(IsAutoFlow);
        if (!rowFlow && after?.Exists(IsAutoFlow) != true)
        {
            foreach (var item in ExpandGridTemplate(values, areas, important))
            {
                yield return item;
            }

            yield return new PropertyDeclaration(PropertyId.GridAutoFlow, new CssKeyword("row"), important);
            yield return new PropertyDeclaration(PropertyId.GridAutoRows, new CssKeyword("auto"), important);
            yield return new PropertyDeclaration(PropertyId.GridAutoColumns, new CssKeyword("auto"), important);
            yield break;
        }

        // The grammar gives the auto-flow side a slash and a track list on the other side.
        var flowSide = rowFlow ? before : after!;
        var tracks = Join(rowFlow ? after! : before);
        var dense = flowSide.Exists(static value => value is CssKeyword { Name: "dense" });
        var direction = new CssKeyword(rowFlow ? "row" : "column");
        var sizes = Join(flowSide.FindAll(static value => !IsAutoFlow(value) && value is not CssKeyword { Name: "dense" }));
        var none = new CssKeyword("none");
        var auto = new CssKeyword("auto");

        yield return new PropertyDeclaration(PropertyId.GridTemplateAreas, none, important);
        yield return new PropertyDeclaration(PropertyId.GridTemplateRows, rowFlow ? none : tracks, important);
        yield return new PropertyDeclaration(PropertyId.GridTemplateColumns, rowFlow ? tracks : none, important);
        yield return new PropertyDeclaration(
            PropertyId.GridAutoFlow, dense ? new CssValueList([direction, new CssKeyword("dense")]) : direction, important);
        yield return new PropertyDeclaration(PropertyId.GridAutoRows, rowFlow ? sizes : auto, important);
        yield return new PropertyDeclaration(PropertyId.GridAutoColumns, rowFlow ? auto : sizes, important);

        static bool IsAutoFlow(CssValue value) => value is CssKeyword { Name: "auto-flow" };

        static CssValue Join(List<CssValue> list) => list.Count switch
        {
            0 => new CssKeyword("auto"),
            1 => list[0],
            _ => new CssValueList(list),
        };
    }

    private static IEnumerable<PropertyDeclaration> ExpandBorderSide(
        PropertyId widthId,
        PropertyId styleId,
        PropertyId colorId,
        List<CssValue> values,
        bool important)
    {
        foreach (var value in values)
        {
            if (IsBorderStyle(value))
            {
                yield return new PropertyDeclaration(styleId, value, important);
            }
            else if (IsColorLike(value))
            {
                yield return new PropertyDeclaration(colorId, value, important);
            }
            else
            {
                yield return new PropertyDeclaration(widthId, value, important);
            }
        }
    }

    private static IEnumerable<PropertyDeclaration> ExpandTextDecoration(List<CssValue> values, bool important)
    {
        List<CssValue>? lines = null;
        CssValue? thickness = null, style = null, color = null;
        foreach (var value in values)
        {
            var component = value is CssKeyword keyword ? CssTextDecoration.Component(keyword.Name) : -1;
            switch (component)
            {
                case >= 1 and <= 7:
                    (lines ??= []).Add(value);
                    break;
                case 8:
                    style = value;
                    break;
                case 9:
                    thickness = value;
                    break;
                default:
                    if (value is CssLength or CssPercentage or CssCalc or CssNumber)
                    {
                        thickness = value is CssNumber { Value: 0 } ? CssLength.Zero : value;
                    }
                    else
                    {
                        color = value;
                    }
                    break;
            }
        }

        yield return new PropertyDeclaration(PropertyId.TextDecorationLine,
            lines is null ? InitialValue(PropertyId.TextDecorationLine) : CssTextDecoration.OrderedLines(lines), important);
        yield return new PropertyDeclaration(PropertyId.TextDecorationThickness, thickness ?? InitialValue(PropertyId.TextDecorationThickness), important);
        yield return new PropertyDeclaration(PropertyId.TextDecorationStyle, style ?? InitialValue(PropertyId.TextDecorationStyle), important);
        yield return new PropertyDeclaration(PropertyId.TextDecorationColor, color ?? InitialValue(PropertyId.TextDecorationColor), important);
    }

    /// <summary>
    /// Parse the <c>text-shadow</c> value into a typed <see cref="CssTextShadow"/>
    /// (CSS Text Decoration 3 §5). Grammar per layer:
    /// <c>none | [ &lt;color&gt;? &amp;&amp; &lt;length&gt;{2,3} ]#</c>. Layers are
    /// comma separated; within a layer the optional color may lead or trail the
    /// two/three lengths (offset-x, offset-y, [blur]). Absolute-unit lengths are
    /// resolved to px; relative units keep their face value (best-effort, no
    /// computed-style context is available at parse time). Malformed layers are
    /// dropped.
    /// </summary>
    private static CssTextShadow ParseTextShadow(List<CssValue> values)
    {
        if (values.Count == 1 && values[0] is CssKeyword { Name: "none" })
        {
            return CssTextShadow.None;
        }

        var layers = new List<CssTextShadowLayer>();
        foreach (var layer in SplitTopLevelCommas(values))
        {
            CssColor? color = null;
            var lengths = new List<double>(3);
            var malformed = false;
            foreach (var v in layer)
            {
                switch (v)
                {
                    case CssLength len:
                        lengths.Add(len.Unit.IsAbsolute() ? len.Unit.AbsoluteToPx(len.Value) : len.Value);
                        break;
                    case CssNumber num:
                        // Tolerate unit-less zero (and other bare numbers) as px.
                        lengths.Add(num.Value);
                        break;
                    case CssColor c:
                        color = c;
                        break;
                    case CssKeyword { Name: "currentColor" or "currentcolor" }:
                        color = null; // currentColor is the default; the painter substitutes.
                        break;
                    default:
                        malformed = true;
                        break;
                }
            }

            if (malformed || lengths.Count is < 2 or > 3)
            {
                continue;
            }

            var offsetX = lengths[0];
            var offsetY = lengths[1];
            var blur = lengths.Count == 3 ? Math.Max(0, lengths[2]) : 0d;
            layers.Add(new CssTextShadowLayer(offsetX, offsetY, blur, color));
        }

        return layers.Count == 0 ? CssTextShadow.None : new CssTextShadow(layers);
    }

    private static int IndentOrder(CssValue value) => value switch
    {
        CssKeyword { Name: "hanging" } => 1,
        CssKeyword { Name: "each-line" } => 2,
        _ => 0,
    };

    private static int TrimOrder(CssValue value) => value switch
    {
        CssKeyword { Name: "discard-before" } => 0,
        CssKeyword { Name: "discard-after" } => 1,
        _ => 2,
    };

    // CSS Text 4 §3: single-keyword forms also reset white-space-trim.
    private static IEnumerable<PropertyDeclaration> ExpandWhiteSpace(List<CssValue> values, bool important)
    {
        var collapse = "collapse";
        var wrap = "wrap";
        List<CssValue>? edges = null;
        foreach (var value in values)
        {
            if (value is not CssKeyword keyword)
            {
                yield break;
            }
            switch (keyword.Name)
            {
                case "pre":
                    collapse = "preserve";
                    wrap = "nowrap";
                    break;
                case "pre-wrap":
                    collapse = "preserve";
                    break;
                case "pre-line":
                    collapse = "preserve-breaks";
                    break;
                case "nowrap":
                    wrap = "nowrap";
                    break;
                case "normal" or "wrap" or "none":
                    break;
                case "discard-before" or "discard-after" or "discard-inner":
                    (edges ??= []).Add(keyword);
                    break;
                default:
                    collapse = keyword.Name;
                    break;
            }
        }
        edges?.Sort(static (a, b) => TrimOrder(a).CompareTo(TrimOrder(b)));
        CssValue trim = edges switch
        {
            null => InitialValue(PropertyId.WhiteSpaceTrim),
            [var edge] => edge,
            _ => new CssValueList(edges),
        };
        // Retain the typed keyword for consumers of the original property ID.
        if (edges is null && WhiteSpaceKeyword(collapse, wrap) is { } legacy)
        {
            yield return new PropertyDeclaration(PropertyId.WhiteSpace, legacy, important);
        }
        yield return new PropertyDeclaration(PropertyId.WhiteSpaceCollapse, new CssKeyword(collapse), important);
        yield return new PropertyDeclaration(PropertyId.TextWrapMode, new CssKeyword(wrap), important);
        yield return new PropertyDeclaration(PropertyId.WhiteSpaceTrim, trim, important);
    }

    internal static CssKeyword? WhiteSpaceKeyword(string collapse, string wrap) => (collapse, wrap) switch
    {
        ("collapse", "wrap") => (CssKeyword)InitialValue(PropertyId.WhiteSpace),
        ("collapse", "nowrap") => new CssKeyword("nowrap"),
        ("preserve", "nowrap") => new CssKeyword("pre"),
        ("preserve", "wrap") => new CssKeyword("pre-wrap"),
        ("preserve-breaks", "wrap") => new CssKeyword("pre-line"),
        ("break-spaces", "wrap") => new CssKeyword("break-spaces"),
        _ => null,
    };

    private static IEnumerable<PropertyDeclaration> ExpandListStyle(List<CssValue> values, bool important)
    {
        // CSS Lists 3 §2.5 — list-style: <list-style-type> || <list-style-position> || <list-style-image>
        // `none` is ambiguous (it can satisfy list-style-type OR list-style-image);
        // per spec the first `none` sets list-style-type and a second sets the image,
        // but the common case is a single `none` meaning "no marker", which we map to
        // the type. Author CSS like `list-style: square inside` sets two longhands;
        // an unspecified longhand is reset to its initial value.
        CssValue? type = null;
        CssValue? position = null;
        CssValue? image = null;
        var sawNone = false;

        foreach (var v in values)
        {
            if (v is CssUrl || v is CssFunctionValue { Name: "linear-gradient" or "radial-gradient" or "conic-gradient" or "image-set" or "image" or "cross-fade" or "url" })
            {
                image ??= v;
            }
            else if (v is CssKeyword k)
            {
                if (k.Name is "inside" or "outside")
                {
                    position ??= v;
                }
                else if (k.Name == "none")
                {
                    // First none → type; a second none → image (per §2.5).
                    if (!sawNone) { type ??= new CssKeyword("none"); sawNone = true; }
                    else
                    {
                        image ??= new CssKeyword("none");
                    }
                }
                else if (IsListStyleTypeKeyword(k.Name))
                {
                    type ??= v;
                }
                else
                {
                    type ??= v; // custom @counter-style names etc.
                }
            }
            else if (v is CssString)
            {
                // A <string> in list-style is a custom marker counter symbol;
                // route it to list-style-type so the marker can render it.
                type ??= v;
            }
        }

        yield return new PropertyDeclaration(PropertyId.ListStyleType, type ?? new CssKeyword("disc"), important);
        yield return new PropertyDeclaration(PropertyId.ListStylePosition, position ?? new CssKeyword("outside"), important);
        yield return new PropertyDeclaration(PropertyId.ListStyleImage, image ?? new CssKeyword("none"), important);
    }

    private static bool IsListStyleTypeKeyword(string name)
        => name is "disc" or "circle" or "square" or "decimal" or "decimal-leading-zero"
            or "lower-alpha" or "upper-alpha" or "lower-latin" or "upper-latin"
            or "lower-roman" or "upper-roman" or "lower-greek"
            or "armenian" or "georgian" or "none";

    private static IEnumerable<PropertyDeclaration> ExpandTransition(List<CssValue> values, bool important)
    {
        // One layer per top-level comma. A component a layer omits takes its
        // initial value, so `transition: 1s` resets transition-property to `all`
        // (CSS Transitions 1 §2.5).
        if (values is [var wide] && IsCssWideKeyword(wide))
        {
            yield return new PropertyDeclaration(PropertyId.TransitionProperty, wide, important);
            yield return new PropertyDeclaration(PropertyId.TransitionDuration, wide, important);
            yield return new PropertyDeclaration(PropertyId.TransitionDelay, wide, important);
            yield return new PropertyDeclaration(PropertyId.TransitionTimingFunction, wide, important);
            yield return new PropertyDeclaration(PropertyId.TransitionBehavior, wide, important);
            yield break;
        }

        var properties = new List<CssValue>();
        var durations = new List<CssValue>();
        var delays = new List<CssValue>();
        var timings = new List<CssValue>();
        var behaviors = new List<CssValue>();

        foreach (var layer in SplitTopLevelCommas(values))
        {
            CssValue? property = null, duration = null, delay = null, timing = null, behavior = null;
            foreach (var v in layer)
            {
                if (v is CssTime || v is CssDimension { Unit: "s" or "ms" })
                {
                    if (duration is null)
                    {
                        duration = v;
                    }
                    else
                    {
                        delay ??= v;
                    }
                }
                else if (v is CssKeyword k && IsTimingFunctionKeyword(k.Name))
                {
                    timing ??= v;
                }
                else if (v is CssFunctionValue f && IsTimingFunctionName(f.Name))
                {
                    timing ??= v;
                }
                else if (v is CssKeyword { Name: "normal" or "allow-discrete" } && behavior is null)
                {
                    behavior = v;
                }
                else if (v is CssKeyword)
                {
                    property ??= v;
                }
            }

            if (properties.Count > 0)
            {
                // The longhand lists retain layer boundaries for CSSOM.
                var comma = new CssKeyword("");
                properties.Add(comma);
                durations.Add(comma);
                delays.Add(comma);
                timings.Add(comma);
                behaviors.Add(comma);
            }

            properties.Add(property ?? new CssKeyword("all"));
            durations.Add(duration ?? new CssTime(0, CssTimeUnit.Seconds));
            delays.Add(delay ?? new CssTime(0, CssTimeUnit.Seconds));
            timings.Add(timing ?? new CssKeyword("ease"));
            behaviors.Add(behavior ?? new CssKeyword("normal"));
        }

        if (properties.Count == 0)
        {
            yield break;
        }

        yield return Emit(PropertyId.TransitionProperty, properties, important);
        yield return Emit(PropertyId.TransitionDuration, durations, important);
        yield return Emit(PropertyId.TransitionDelay, delays, important);
        yield return Emit(PropertyId.TransitionTimingFunction, timings, important);
        yield return Emit(PropertyId.TransitionBehavior, behaviors, important);

        static PropertyDeclaration Emit(PropertyId id, List<CssValue> layers, bool important)
            => new(id, layers.Count == 1 ? layers[0] : new CssValueList(layers), important);
    }

    private static IEnumerable<PropertyDeclaration> ExpandAnimation(List<CssValue> values, bool important)
    {
        // Split on top-level commas. The value parser emits empty-name keywords
        // for separator commas (verified by probe). Each segment is one layer
        // per CSS Animations 1 §4.1.
        var layers = SplitTopLevelCommas(values);

        // Collect per-layer values for each Animation* longhand.
        var names = new List<CssValue>();
        var durations = new List<CssValue>();
        var delays = new List<CssValue>();
        var timings = new List<CssValue>();
        var iterations = new List<CssValue>();
        var directions = new List<CssValue>();
        var fills = new List<CssValue>();
        var playStates = new List<CssValue>();

        foreach (var layer in layers)
        {
            CssValue? name = null;
            CssValue? duration = null, delay = null, timing = null, iteration = null;
            CssValue? direction = null, fill = null, playState = null;

            foreach (var v in layer)
            {
                if (v is CssTime || v is CssDimension { Unit: "s" or "ms" })
                {
                    if (duration is null)
                    {
                        duration = v;
                    }
                    else
                    {
                        delay ??= v;
                    }
                }
                else if (v is CssNumber)
                {
                    iteration ??= v;
                }
                else if (v is CssKeyword k)
                {
                    if (k.Name is "infinite")
                    {
                        iteration ??= v;
                    }
                    else if (IsTimingFunctionKeyword(k.Name))
                    {
                        timing ??= v;
                    }
                    else if (k.Name is "normal" or "reverse" or "alternate" or "alternate-reverse")
                    {
                        direction ??= v;
                    }
                    else if (k.Name is "forwards" or "backwards" or "both")
                    {
                        fill ??= v;
                    }
                    else if (k.Name is "none")
                    {
                        // Ambiguous: name "none" or fill-mode "none". Per spec
                        // §4.1 the first encountered keyword that fits an
                        // un-set slot wins; prefer fill-mode if not yet set,
                        // else name.
                        if (fill is null)
                        {
                            fill = v;
                        }
                        else
                        {
                            name ??= v;
                        }
                    }
                    else if (k.Name is "running" or "paused")
                    {
                        playState ??= v;
                    }
                    else
                    {
                        name ??= v;
                    }
                }
                else if (v is CssFunctionValue f && IsTimingFunctionName(f.Name))
                {
                    timing ??= v;
                }
            }

            names.Add(name ?? new CssKeyword("none"));
            durations.Add(duration ?? new CssTime(0, CssTimeUnit.Seconds));
            delays.Add(delay ?? new CssTime(0, CssTimeUnit.Seconds));
            timings.Add(timing ?? new CssKeyword("ease"));
            iterations.Add(iteration ?? new CssNumber(1));
            directions.Add(direction ?? new CssKeyword("normal"));
            fills.Add(fill ?? new CssKeyword("none"));
            playStates.Add(playState ?? new CssKeyword("running"));
        }

        if (names.Count == 0)
        {
            yield break;
        }

        yield return Emit(PropertyId.AnimationName, names, important);
        yield return Emit(PropertyId.AnimationDuration, durations, important);
        yield return Emit(PropertyId.AnimationDelay, delays, important);
        yield return Emit(PropertyId.AnimationTimingFunction, timings, important);
        yield return Emit(PropertyId.AnimationIterationCount, iterations, important);
        yield return Emit(PropertyId.AnimationDirection, directions, important);
        yield return Emit(PropertyId.AnimationFillMode, fills, important);
        yield return Emit(PropertyId.AnimationPlayState, playStates, important);

        static PropertyDeclaration Emit(PropertyId id, List<CssValue> layers, bool important)
            => new(id, layers.Count == 1 ? layers[0] : new CssValueList(layers), important);
    }

    private static List<List<CssValue>> SplitTopLevelCommas(List<CssValue> values)
    {
        var layers = new List<List<CssValue>>();
        var current = new List<CssValue>();
        foreach (var v in values)
        {
            if (v is CssKeyword { Name: "" })
            {
                layers.Add(current);
                current = new List<CssValue>();
            }
            else
            {
                current.Add(v);
            }
        }
        layers.Add(current);
        // Drop fully empty trailing layers (e.g. trailing comma with no
        // values after it) but keep empty intermediates so the layer index
        // matches author intent.
        if (layers.Count > 0 && layers[^1].Count == 0)
        {
            layers.RemoveAt(layers.Count - 1);
        }

        return layers;
    }

    private static bool IsTimingFunctionKeyword(string name)
        => name is "linear" or "ease" or "ease-in" or "ease-out" or "ease-in-out" or "step-start" or "step-end";

    private static bool IsTimingFunctionName(string name)
        => name is "cubic-bezier" or "steps" or "linear";

    /// <summary>
    /// Map from shorthand property name to the set of longhand properties it
    /// resets. A shorthand whose value contains a substitution function sets
    /// each of them to a pending-substitution value (CSS Variables 1 §3.7).
    /// </summary>
    private static readonly PropertyId[] BorderImageLonghands =
    [
        PropertyId.BorderImageSource, PropertyId.BorderImageSlice, PropertyId.BorderImageWidth,
        PropertyId.BorderImageOutset, PropertyId.BorderImageRepeat,
    ];

    // CSS Cascade 5 §3.2: `all` resets every property except direction,
    // unicode-bidi and custom properties.
    private static readonly PropertyId[] AllLonghands =
        [.. Enum.GetValues<PropertyId>().Where(static id => id is not PropertyId.Direction and not PropertyId.UnicodeBidi)];

    private static readonly FrozenDictionary<string, PropertyId[]> ShorthandLonghands = new Dictionary<string, PropertyId[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["all"] = AllLonghands,
        ["margin"] = [PropertyId.MarginTop, PropertyId.MarginRight, PropertyId.MarginBottom, PropertyId.MarginLeft],
        ["padding"] = [PropertyId.PaddingTop, PropertyId.PaddingRight, PropertyId.PaddingBottom, PropertyId.PaddingLeft],
        ["border-width"] = [PropertyId.BorderTopWidth, PropertyId.BorderRightWidth, PropertyId.BorderBottomWidth, PropertyId.BorderLeftWidth],
        ["border-style"] = [PropertyId.BorderTopStyle, PropertyId.BorderRightStyle, PropertyId.BorderBottomStyle, PropertyId.BorderLeftStyle],
        ["border-color"] = [PropertyId.BorderTopColor, PropertyId.BorderRightColor, PropertyId.BorderBottomColor, PropertyId.BorderLeftColor],
        ["border-radius"] = [PropertyId.BorderTopLeftRadius, PropertyId.BorderTopRightRadius, PropertyId.BorderBottomRightRadius, PropertyId.BorderBottomLeftRadius],
        ["overflow"] = [PropertyId.OverflowX, PropertyId.OverflowY],
        ["background"] =
        [
            PropertyId.BackgroundColor, PropertyId.BackgroundImage,
            PropertyId.BackgroundPositionX, PropertyId.BackgroundPositionY,
            PropertyId.BackgroundSize, PropertyId.BackgroundRepeat, PropertyId.BackgroundAttachment,
            PropertyId.BackgroundOrigin, PropertyId.BackgroundClip,
        ],
        ["background-position"] = [PropertyId.BackgroundPositionX, PropertyId.BackgroundPositionY],
        ["border"] =
        [
            PropertyId.BorderTopWidth, PropertyId.BorderRightWidth, PropertyId.BorderBottomWidth, PropertyId.BorderLeftWidth,
            PropertyId.BorderTopStyle, PropertyId.BorderRightStyle, PropertyId.BorderBottomStyle, PropertyId.BorderLeftStyle,
            PropertyId.BorderTopColor, PropertyId.BorderRightColor, PropertyId.BorderBottomColor, PropertyId.BorderLeftColor,
            .. BorderImageLonghands,
        ],
        ["border-image"] = BorderImageLonghands,
        ["flex"] = [PropertyId.FlexGrow, PropertyId.FlexShrink, PropertyId.FlexBasis],
        ["flex-flow"] = [PropertyId.FlexDirection, PropertyId.FlexWrap],
        ["gap"] = [PropertyId.RowGap, PropertyId.ColumnGap],
        ["grid-gap"] = [PropertyId.RowGap, PropertyId.ColumnGap],
        ["grid-row-gap"] = [PropertyId.RowGap],
        ["page-break-before"] = [PropertyId.BreakBefore],
        ["page-break-after"] = [PropertyId.BreakAfter],
        ["page-break-inside"] = [PropertyId.BreakInside],
        ["grid-column-gap"] = [PropertyId.ColumnGap],
        ["container"] = [PropertyId.ContainerName, PropertyId.ContainerType],
        ["grid-template"] = [PropertyId.GridTemplateRows, PropertyId.GridTemplateColumns, PropertyId.GridTemplateAreas],
        ["grid-lanes"] = [PropertyId.GridTemplateRows, PropertyId.GridTemplateColumns, PropertyId.GridTemplateAreas, PropertyId.GridLanesDirection],
        ["grid"] =
        [
            PropertyId.GridTemplateRows, PropertyId.GridTemplateColumns, PropertyId.GridTemplateAreas,
            PropertyId.GridAutoFlow, PropertyId.GridAutoRows, PropertyId.GridAutoColumns,
        ],
        ["grid-column"] = [PropertyId.GridColumnStart, PropertyId.GridColumnEnd],
        ["grid-row"] = [PropertyId.GridRowStart, PropertyId.GridRowEnd],
        ["grid-area"] = [PropertyId.GridRowStart, PropertyId.GridColumnStart, PropertyId.GridRowEnd, PropertyId.GridColumnEnd],
        ["place-items"] = [PropertyId.AlignItems, PropertyId.JustifyItems],
        ["marker"] = [PropertyId.MarkerStart, PropertyId.MarkerMid, PropertyId.MarkerEnd],
        ["place-content"] = [PropertyId.AlignContent, PropertyId.JustifyContent],
        ["place-self"] = [PropertyId.AlignSelf, PropertyId.JustifySelf],
        ["margin-inline"] = [PropertyId.MarginInlineStart, PropertyId.MarginInlineEnd],
        ["margin-block"] = [PropertyId.MarginBlockStart, PropertyId.MarginBlockEnd],
        ["padding-inline"] = [PropertyId.PaddingInlineStart, PropertyId.PaddingInlineEnd],
        ["padding-block"] = [PropertyId.PaddingBlockStart, PropertyId.PaddingBlockEnd],
        ["inset"] = [PropertyId.Top, PropertyId.Right, PropertyId.Bottom, PropertyId.Left],
        ["inset-inline"] = [PropertyId.InsetInlineStart, PropertyId.InsetInlineEnd],
        ["inset-block"] = [PropertyId.InsetBlockStart, PropertyId.InsetBlockEnd],
        ["contain-intrinsic-size"] = [PropertyId.ContainIntrinsicWidth, PropertyId.ContainIntrinsicHeight],
        ["border-inline-width"] = [PropertyId.BorderInlineStartWidth, PropertyId.BorderInlineEndWidth],
        ["border-inline-style"] = [PropertyId.BorderInlineStartStyle, PropertyId.BorderInlineEndStyle],
        ["border-inline-color"] = [PropertyId.BorderInlineStartColor, PropertyId.BorderInlineEndColor],
        ["border-block-width"] = [PropertyId.BorderBlockStartWidth, PropertyId.BorderBlockEndWidth],
        ["border-block-style"] = [PropertyId.BorderBlockStartStyle, PropertyId.BorderBlockEndStyle],
        ["border-block-color"] = [PropertyId.BorderBlockStartColor, PropertyId.BorderBlockEndColor],
        ["border-inline-start"] = [PropertyId.BorderInlineStartWidth, PropertyId.BorderInlineStartStyle, PropertyId.BorderInlineStartColor],
        ["border-inline-end"] = [PropertyId.BorderInlineEndWidth, PropertyId.BorderInlineEndStyle, PropertyId.BorderInlineEndColor],
        ["border-block-start"] = [PropertyId.BorderBlockStartWidth, PropertyId.BorderBlockStartStyle, PropertyId.BorderBlockStartColor],
        ["border-block-end"] = [PropertyId.BorderBlockEndWidth, PropertyId.BorderBlockEndStyle, PropertyId.BorderBlockEndColor],
        ["border-inline"] =
        [
            PropertyId.BorderInlineStartWidth, PropertyId.BorderInlineStartStyle, PropertyId.BorderInlineStartColor,
            PropertyId.BorderInlineEndWidth, PropertyId.BorderInlineEndStyle, PropertyId.BorderInlineEndColor,
        ],
        ["border-block"] =
        [
            PropertyId.BorderBlockStartWidth, PropertyId.BorderBlockStartStyle, PropertyId.BorderBlockStartColor,
            PropertyId.BorderBlockEndWidth, PropertyId.BorderBlockEndStyle, PropertyId.BorderBlockEndColor,
        ],
        ["border-top"] = [PropertyId.BorderTopWidth, PropertyId.BorderTopStyle, PropertyId.BorderTopColor],
        ["border-right"] = [PropertyId.BorderRightWidth, PropertyId.BorderRightStyle, PropertyId.BorderRightColor],
        ["border-bottom"] = [PropertyId.BorderBottomWidth, PropertyId.BorderBottomStyle, PropertyId.BorderBottomColor],
        ["border-left"] = [PropertyId.BorderLeftWidth, PropertyId.BorderLeftStyle, PropertyId.BorderLeftColor],
        ["scroll-margin"] = [PropertyId.ScrollMarginTop, PropertyId.ScrollMarginRight, PropertyId.ScrollMarginBottom, PropertyId.ScrollMarginLeft],
        ["scroll-padding"] = [PropertyId.ScrollPaddingTop, PropertyId.ScrollPaddingRight, PropertyId.ScrollPaddingBottom, PropertyId.ScrollPaddingLeft],
        ["overscroll-behavior"] = [PropertyId.OverscrollBehaviorX, PropertyId.OverscrollBehaviorY],
        ["outline"] = [PropertyId.OutlineColor, PropertyId.OutlineStyle, PropertyId.OutlineWidth],
        ["mask"] = [PropertyId.MaskImage, PropertyId.MaskMode, PropertyId.MaskPosition, PropertyId.MaskSize, PropertyId.MaskRepeat, PropertyId.MaskOrigin, PropertyId.MaskClip, PropertyId.MaskComposite],
        // CSS Masking 1: -webkit-mask is an alias for mask.
        ["-webkit-mask"] = [PropertyId.MaskImage, PropertyId.MaskMode, PropertyId.MaskPosition, PropertyId.MaskSize, PropertyId.MaskRepeat, PropertyId.MaskOrigin, PropertyId.MaskClip, PropertyId.MaskComposite],
        ["font-synthesis"] = [PropertyId.FontSynthesisWeight, PropertyId.FontSynthesisStyle, PropertyId.FontSynthesisSmallCaps, PropertyId.FontSynthesisPosition],
        ["font-variant"] =
        [
            PropertyId.FontVariantLigatures, PropertyId.FontVariantCaps, PropertyId.FontVariantAlternates, PropertyId.FontVariantNumeric,
            PropertyId.FontVariantEastAsian, PropertyId.FontVariantPosition, PropertyId.FontVariantEmoji,
        ],
        ["font"] =
        [
            PropertyId.FontStyle, PropertyId.FontWeight, PropertyId.FontStretch, PropertyId.FontSize, PropertyId.LineHeight,
            PropertyId.FontFamily, PropertyId.FontVariantCaps, PropertyId.FontKerning, PropertyId.FontFeatureSettings,
            PropertyId.FontSizeAdjust, PropertyId.FontVariantLigatures, PropertyId.FontVariantAlternates, PropertyId.FontVariantNumeric,
            PropertyId.FontVariantEastAsian, PropertyId.FontVariantPosition, PropertyId.FontVariantEmoji,
            PropertyId.FontLanguageOverride, PropertyId.FontOpticalSizing, PropertyId.FontVariationSettings,
        ],
        ["scroll-timeline"] = [PropertyId.ScrollTimelineName, PropertyId.ScrollTimelineAxis],
        ["view-timeline"] = [PropertyId.ViewTimelineName, PropertyId.ViewTimelineAxis],
        ["columns"] = [PropertyId.ColumnWidth, PropertyId.ColumnCount],
        ["column-rule"] = [PropertyId.ColumnRuleColor, PropertyId.ColumnRuleStyle, PropertyId.ColumnRuleWidth],
        ["text-wrap"] = [PropertyId.TextWrapMode, PropertyId.TextWrapStyle],
        ["white-space"] = [PropertyId.WhiteSpaceCollapse, PropertyId.TextWrapMode, PropertyId.WhiteSpaceTrim],
        ["text-align"] = [PropertyId.TextAlignAll, PropertyId.TextAlignLast],
        ["text-decoration"] = [PropertyId.TextDecorationLine, PropertyId.TextDecorationThickness, PropertyId.TextDecorationStyle, PropertyId.TextDecorationColor],
        ["text-decoration-skip"] = [PropertyId.TextDecorationSkipSelf, PropertyId.TextDecorationSkipBox, PropertyId.TextDecorationSkipSpaces, PropertyId.TextDecorationSkipInk],
        ["text-emphasis"] = [PropertyId.TextEmphasisStyle, PropertyId.TextEmphasisColor],
        ["list-style"] = [PropertyId.ListStyleType, PropertyId.ListStylePosition, PropertyId.ListStyleImage],
        ["transition"] = [PropertyId.TransitionProperty, PropertyId.TransitionDuration, PropertyId.TransitionTimingFunction, PropertyId.TransitionDelay, PropertyId.TransitionBehavior],
        ["animation"] =
        [
            PropertyId.AnimationName, PropertyId.AnimationDuration, PropertyId.AnimationTimingFunction,
            PropertyId.AnimationDelay, PropertyId.AnimationIterationCount, PropertyId.AnimationDirection,
            PropertyId.AnimationFillMode, PropertyId.AnimationPlayState,
        ],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The longhand names in ordinal order. <c>text-decoration</c>
    /// is a shorthand here although it also has a <see cref="PropertyId"/>.</summary>
    public static IReadOnlyList<string> LonghandNames { get; } =
        [.. All.Select(ToCssName).Where(name => !ShorthandLonghands.ContainsKey(name)).Order(StringComparer.Ordinal)];

    // Names that set the longhands of another shorthand.
    private static readonly FrozenSet<string> LegacyShorthands =
        new[]
        {
            "grid-gap", "grid-row-gap", "grid-column-gap", "-webkit-mask",
            "page-break-before", "page-break-after", "page-break-inside",
        }.ToFrozenSet(StringComparer.Ordinal);

    // Built with the type, so concurrent first readers share one map.
    private static readonly FrozenDictionary<PropertyId, string[]> ShorthandsByLonghand = ShorthandLonghands
        .Where(static pair => !LegacyShorthands.Contains(pair.Key))
        .SelectMany(static pair => pair.Value.Select(id => (Longhand: id, Shorthand: pair.Key, pair.Value.Length)))
        .GroupBy(static item => item.Longhand)
        .ToFrozenDictionary(
            static group => group.Key,
            static group => group.OrderByDescending(static item => item.Length)
                .ThenBy(static item => item.Shorthand, StringComparer.Ordinal)
                .Select(static item => item.Shorthand)
                .ToArray());

    /// <summary>The shorthands that set <paramref name="longhand"/>, in the
    /// preferred order of CSSOM §6.7.2 "serialize a CSS declaration block":
    /// the shorthand with the most longhands first, then by name. A legacy
    /// name for another shorthand is left out.</summary>
    internal static IReadOnlyList<string> ShorthandsOf(PropertyId longhand)
        => ShorthandsByLonghand.TryGetValue(longhand, out var shorthands) ? shorthands : [];

    /// <summary>A single CSS-wide keyword, without surrounding whitespace.</summary>
    internal static string? CssWideKeyword(IReadOnlyList<CssComponentValue> values)
    {
        string? keyword = null;
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token: { Type: CssTokenType.Ident } token } when keyword is null:
                    keyword = token.Value;
                    continue;
                default:
                    return null;
            }
        }

        return keyword is not null && IsCssWideKeyword(keyword) ? keyword.ToLowerInvariant() : null;
    }

    /// <summary>True for a CSS-wide keyword (CSS Cascade 5 §7.3).</summary>
    internal static bool IsCssWideKeyword(ReadOnlySpan<char> text)
        => text.Equals("inherit", StringComparison.OrdinalIgnoreCase) || text.Equals("initial", StringComparison.OrdinalIgnoreCase)
            || text.Equals("unset", StringComparison.OrdinalIgnoreCase) || text.Equals("revert", StringComparison.OrdinalIgnoreCase)
            || text.Equals("revert-layer", StringComparison.OrdinalIgnoreCase) || text.Equals("revert-rule", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every property name that <see cref="Parse"/> accepts: the
    /// longhands, the shorthands and the legacy aliases.</summary>
    public static IReadOnlyList<string> SupportedNames { get; } =
    [
        .. LonghandNames,
        .. ShorthandLonghands.Keys.Order(StringComparer.Ordinal),
        .. LegacyAliases.Keys.Order(StringComparer.Ordinal),
    ];

    private static bool IsColorLike(CssValue value)
        => value is CssColor or CssColorMix or CssUnsubstitutedColor or CssKeyword { Name: "currentColor" or "currentcolor" or "transparent" }
            or CssFunctionValue { Name: "rgb" or "rgba" or "hsl" or "hsla" or "hwb" or "lab" or "lch" or "oklab" or "oklch" or "color" or "light-dark" }
            || (value is CssKeyword { Name: var keyword } && SystemColors.TryGet(keyword, out _));

    private static bool IsBorderStyle(CssValue value)
        => value is CssKeyword { Name: "none" or "hidden" or "dotted" or "dashed" or "solid" or "double" or "groove" or "ridge" or "inset" or "outset" };

    private static string ToCssName(PropertyId id)
    {
        if (id == PropertyId.FontStretch)
        {
            return "font-width";
        }

        var name = id.ToString();
        var chars = new List<char>(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
            {
                chars.Add('-');
            }

            chars.Add(char.ToLowerInvariant(name[i]));
        }

        return new string(chars.ToArray());
    }
}

public sealed record PropertyDeclaration(PropertyId Id, CssValue Value, bool Important);
