// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Properties;

/// <summary>What a change to one property's computed value makes the
/// renderer do for the element's boxes.</summary>
public enum PropertyChange
{
    Unknown = 0,

    /// <summary>Nothing renders differently: the property steers input,
    /// scrolling or animation timing, which read the style when they run.</summary>
    None,

    /// <summary>The boxes keep their geometry and paint differently.</summary>
    Paint,

    /// <summary>The boxes keep their structure and need layout again.</summary>
    Layout,

    /// <summary>The element can produce other boxes, generated content or
    /// counters, so its box subtree is built again.</summary>
    BoxTree,
}

public static partial class PropertyRegistry
{
    /// <summary>What a change to <paramref name="id"/>'s computed value makes
    /// the renderer do. Every property has an arm, so a new property does not
    /// build until it is classified.</summary>
#pragma warning disable CS8524 // A value outside the enum is not a property.
    public static PropertyChange ChangeOf(PropertyId id) => id switch
    {
        PropertyId.Display or PropertyId.Position or PropertyId.Float or PropertyId.OverflowX or PropertyId.OverflowY
        or PropertyId.OverflowBlock or PropertyId.OverflowInline
        or PropertyId.TextTransform or PropertyId.WhiteSpace or PropertyId.ColumnCount or PropertyId.ColumnWidth
        or PropertyId.ColumnSpan or PropertyId.Contain or PropertyId.ContentVisibility or PropertyId.ContainerType
        or PropertyId.Appearance or PropertyId.WhiteSpaceCollapse or PropertyId.WhiteSpaceTrim or PropertyId.Content or PropertyId.ListStyleType
        or PropertyId.ListStylePosition or PropertyId.ListStyleImage or PropertyId.Quotes or PropertyId.CounterReset
        or PropertyId.CounterIncrement or PropertyId.CounterSet or PropertyId.Overlay
        or PropertyId.FrameSizing or PropertyId.Zoom
            => PropertyChange.BoxTree,
        PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left or PropertyId.Clear
        or PropertyId.Width or PropertyId.MinWidth or PropertyId.MaxWidth or PropertyId.Height or PropertyId.MinHeight
        or PropertyId.MaxHeight or PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom
        or PropertyId.MarginLeft or PropertyId.MarginTrim or PropertyId.PaddingTop or PropertyId.PaddingRight or PropertyId.PaddingBottom
        or PropertyId.PaddingLeft or PropertyId.BoxSizing or PropertyId.OverflowClipMargin or PropertyId.FieldSizing
        or PropertyId.BorderTopWidth or PropertyId.BorderRightWidth or PropertyId.BorderBottomWidth
        or PropertyId.BorderLeftWidth or PropertyId.FontFamily or PropertyId.FontSize or PropertyId.FontStretch
        or PropertyId.FontStyle or PropertyId.FontVariationSettings or PropertyId.FontFeatureSettings or PropertyId.FontKerning
        or PropertyId.SizeAdjust or PropertyId.FontWeight or PropertyId.LineHeight or PropertyId.TextAlign
        or PropertyId.Direction or PropertyId.FlexDirection or PropertyId.FlexWrap or PropertyId.FlexLineCount or PropertyId.FlexGrow
        or PropertyId.FlexShrink or PropertyId.FlexBasis or PropertyId.Order or PropertyId.JustifyContent
        or PropertyId.AlignItems or PropertyId.AlignSelf or PropertyId.AlignContent or PropertyId.JustifyItems
        or PropertyId.JustifySelf or PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows
        or PropertyId.GridTemplateAreas or PropertyId.GridAutoColumns or PropertyId.GridAutoRows
        or PropertyId.GridAutoFlow or PropertyId.GridColumnStart or PropertyId.GridColumnEnd
        or PropertyId.FitTolerance or PropertyId.GridLanesDirection or PropertyId.GridLanesPack
        or PropertyId.GridRowStart or PropertyId.GridRowEnd or PropertyId.RowGap or PropertyId.ColumnGap
        or PropertyId.Orphans or PropertyId.Widows
        or PropertyId.ColumnFill or PropertyId.BreakBefore or PropertyId.BreakAfter or PropertyId.BreakInside or PropertyId.AspectRatio or PropertyId.ContainIntrinsicWidth
        or PropertyId.ContainIntrinsicHeight or PropertyId.ContainIntrinsicInlineSize
        or PropertyId.ContainIntrinsicBlockSize or PropertyId.ShapeOutside or PropertyId.ShapeMargin
        or PropertyId.ShapeImageThreshold or PropertyId.Container or PropertyId.ContainerName
        or PropertyId.ScrollbarWidth or PropertyId.ScrollbarGutter or PropertyId.TextOverflow
        or PropertyId.MarginInlineStart or PropertyId.MarginInlineEnd or PropertyId.MarginBlockStart
        or PropertyId.MarginBlockEnd or PropertyId.PaddingInlineStart or PropertyId.PaddingInlineEnd
        or PropertyId.PaddingBlockStart or PropertyId.PaddingBlockEnd or PropertyId.BorderInlineStartWidth
        or PropertyId.BorderInlineEndWidth or PropertyId.BorderBlockStartWidth or PropertyId.BorderBlockEndWidth
        or PropertyId.InsetInlineStart or PropertyId.InsetInlineEnd or PropertyId.InsetBlockStart
        or PropertyId.InsetBlockEnd or PropertyId.InlineSize or PropertyId.BlockSize or PropertyId.MinInlineSize
        or PropertyId.MinBlockSize or PropertyId.MaxInlineSize or PropertyId.MaxBlockSize or PropertyId.WritingMode
        or PropertyId.TextOrientation or PropertyId.UnicodeBidi or PropertyId.TextAlignLast
        or PropertyId.TextCombineUpright
        or PropertyId.TextAlignAll or PropertyId.TextJustify or PropertyId.TextGroupAlign
        or PropertyId.TextAutospace or PropertyId.TextAutospaceSize or PropertyId.TextSpacingTrim
        or PropertyId.TextSpacing or PropertyId.HangingPunctuation
        or PropertyId.HyphenateCharacter or PropertyId.HyphenateLimitChars or PropertyId.HyphenateLimitLines
        or PropertyId.VerticalAlign or PropertyId.BaselineSource or PropertyId.TextIndent or PropertyId.WordSpacing
        or PropertyId.LetterSpacing or PropertyId.TextWrap or PropertyId.TextWrapMode or PropertyId.TextWrapStyle or PropertyId.WordBreak or PropertyId.OverflowWrap
        or PropertyId.Hyphens or PropertyId.TabSize or PropertyId.LineBreak or PropertyId.AnchorName
        or PropertyId.PositionAnchor or PropertyId.PositionArea or PropertyId.AnchorScope or PropertyId.LineClamp
        or PropertyId.PositionTryFallbacks or PropertyId.PositionTryOrder or PropertyId.PositionVisibility
        or PropertyId.BoxOrient or PropertyId.FontOpticalSizing or PropertyId.TableLayout or PropertyId.BorderSpacing or PropertyId.CaptionSide or PropertyId.BorderCollapse
        or PropertyId.BoxDecorationBreak or PropertyId.FontSynthesisWeight or PropertyId.FontSynthesisStyle
        or PropertyId.FontSynthesisSmallCaps or PropertyId.FontSynthesisPosition or PropertyId.FontSizeAdjust
        or PropertyId.TextSizeAdjust
        or PropertyId.FontVariantLigatures or PropertyId.FontVariantCaps or PropertyId.FontVariantAlternates
        or PropertyId.FontVariantNumeric or PropertyId.FontVariantEastAsian or PropertyId.FontVariantPosition
        or PropertyId.FontVariantEmoji or PropertyId.FontLanguageOverride
        or PropertyId.TextEmphasis or PropertyId.TextEmphasisStyle or PropertyId.TextEmphasisPosition or PropertyId.TextEmphasisSkip
        or PropertyId.RubyAlign or PropertyId.RubyMerge or PropertyId.RubyPosition or PropertyId.RubyOverhang
        or PropertyId.TextBoxTrim or PropertyId.TextBoxEdge
            => PropertyChange.Layout,
        PropertyId.ZIndex or PropertyId.BorderTopStyle or PropertyId.BorderRightStyle or PropertyId.BorderBottomStyle
        or PropertyId.BorderLeftStyle or PropertyId.BorderTopColor or PropertyId.BorderRightColor
        or PropertyId.BorderBottomColor or PropertyId.BorderLeftColor or PropertyId.BorderTopLeftRadius
        or PropertyId.BorderTopRightRadius or PropertyId.BorderBottomRightRadius or PropertyId.BorderBottomLeftRadius
        or PropertyId.Color or PropertyId.BackgroundColor or PropertyId.BackgroundImage
        or PropertyId.BackgroundPositionX or PropertyId.BackgroundPositionY or PropertyId.BackgroundSize
        or PropertyId.BackgroundRepeat or PropertyId.BackgroundAttachment or PropertyId.BackgroundOrigin
        or PropertyId.BackgroundClip or PropertyId.Opacity or PropertyId.Visibility or PropertyId.TextDecoration
        or PropertyId.ViewTransitionName or PropertyId.FontPalette
        or PropertyId.ColumnRuleWidth or PropertyId.ColumnRuleStyle or PropertyId.ColumnRuleColor
        or PropertyId.ObjectFit or PropertyId.ObjectPosition or PropertyId.Transform or PropertyId.TransformOrigin
        or PropertyId.TransformBox or PropertyId.Translate or PropertyId.Scale or PropertyId.Rotate
        or PropertyId.Perspective or PropertyId.PerspectiveOrigin or PropertyId.TransformStyle
        or PropertyId.BackfaceVisibility or PropertyId.Filter or PropertyId.BackdropFilter or PropertyId.MixBlendMode
        or PropertyId.BackgroundBlendMode or PropertyId.Clip or PropertyId.ClipPath or PropertyId.MaskImage or PropertyId.MaskPosition
        or PropertyId.MaskSize or PropertyId.MaskRepeat or PropertyId.MaskClip or PropertyId.MaskOrigin
        or PropertyId.MaskComposite or PropertyId.MaskMode or PropertyId.WillChange or PropertyId.Isolation
        or PropertyId.ScrollbarColor or PropertyId.AccentColor or PropertyId.CaretColor or PropertyId.ColorScheme
        or PropertyId.PrintColorAdjust or PropertyId.ForcedColorAdjust or PropertyId.ImageRendering
        or PropertyId.OutlineWidth or PropertyId.OutlineStyle or PropertyId.OutlineColor or PropertyId.OutlineOffset
        or PropertyId.Resize or PropertyId.BorderInlineStartStyle or PropertyId.BorderInlineEndStyle
        or PropertyId.BorderBlockStartStyle or PropertyId.BorderBlockEndStyle or PropertyId.BorderInlineStartColor
        or PropertyId.BorderInlineEndColor or PropertyId.BorderBlockStartColor or PropertyId.BorderBlockEndColor
        or PropertyId.BorderStartStartRadius or PropertyId.BorderStartEndRadius or PropertyId.BorderEndStartRadius
        or PropertyId.BorderEndEndRadius or PropertyId.TextDecorationLine or PropertyId.TextDecorationStyle
        or PropertyId.TextDecorationColor or PropertyId.TextDecorationThickness or PropertyId.TextUnderlineOffset
        or PropertyId.TextDecorationInset or PropertyId.TextDecorationSkip or PropertyId.TextDecorationSkipSelf
        or PropertyId.TextDecorationSkipBox or PropertyId.TextDecorationSkipSpaces or PropertyId.TextDecorationSkipInk
        or PropertyId.TextEmphasisColor
        or PropertyId.TextUnderlinePosition or PropertyId.TextShadow or PropertyId.BoxShadow or PropertyId.Fill
        or PropertyId.X or PropertyId.Y or PropertyId.Cx or PropertyId.Cy or PropertyId.R or PropertyId.Rx or PropertyId.Ry or PropertyId.D
        or PropertyId.Stroke or PropertyId.StrokeWidth or PropertyId.StopColor or PropertyId.FillOpacity
        or PropertyId.FillRule or PropertyId.StrokeOpacity or PropertyId.StrokeDasharray
        or PropertyId.StrokeDashoffset or PropertyId.StrokeLinecap or PropertyId.StrokeLinejoin
        or PropertyId.StrokeMiterlimit or PropertyId.StopOpacity or PropertyId.PaintOrder or PropertyId.VectorEffect or PropertyId.MarkerStart
        or PropertyId.MarkerMid or PropertyId.MarkerEnd or PropertyId.ClipRule or PropertyId.FloodColor
        or PropertyId.FloodOpacity or PropertyId.BorderImageSource or PropertyId.BorderImageSlice
        or PropertyId.BorderImageWidth or PropertyId.BorderImageOutset or PropertyId.BorderImageRepeat
            => PropertyChange.Paint,
        PropertyId.ScrollSnapType or PropertyId.ScrollSnapAlign
        or PropertyId.ScrollSnapStop or PropertyId.ScrollMarginTop or PropertyId.ScrollMarginRight
        or PropertyId.ScrollMarginBottom or PropertyId.ScrollMarginLeft or PropertyId.ScrollPaddingTop
        or PropertyId.ScrollPaddingRight or PropertyId.ScrollPaddingBottom or PropertyId.ScrollPaddingLeft
        or PropertyId.ScrollMarginBlockStart or PropertyId.ScrollMarginBlockEnd
        or PropertyId.ScrollMarginInlineStart or PropertyId.ScrollMarginInlineEnd
        or PropertyId.ScrollPaddingBlockStart or PropertyId.ScrollPaddingBlockEnd
        or PropertyId.ScrollPaddingInlineStart or PropertyId.ScrollPaddingInlineEnd
            => PropertyChange.Layout,
        PropertyId.ScrollBehavior
        or PropertyId.OverscrollBehaviorX or PropertyId.OverscrollBehaviorY or PropertyId.OverscrollBehaviorInline
        or PropertyId.OverscrollBehaviorBlock or PropertyId.PointerEvents
        or PropertyId.UserSelect or PropertyId.Cursor or PropertyId.TransitionProperty
        or PropertyId.TransitionDuration or PropertyId.TransitionTimingFunction or PropertyId.TransitionDelay
        or PropertyId.TransitionBehavior or PropertyId.AnimationName or PropertyId.AnimationDuration
        or PropertyId.AnimationTimingFunction or PropertyId.AnimationDelay or PropertyId.AnimationIterationCount
        or PropertyId.AnimationDirection or PropertyId.AnimationFillMode or PropertyId.AnimationPlayState
        or PropertyId.AnimationComposition or PropertyId.AnimationTimeline or PropertyId.AnimationRangeStart
        or PropertyId.AnimationRangeEnd or PropertyId.ScrollTimelineName or PropertyId.ScrollTimelineAxis
        or PropertyId.ViewTimelineName or PropertyId.ViewTimelineAxis or PropertyId.ViewTimelineInset
        or PropertyId.TimelineScope or PropertyId.InterpolateSize
        or PropertyId.ScrollMarkerGroup
            => PropertyChange.None,
    };
#pragma warning restore CS8524
}
