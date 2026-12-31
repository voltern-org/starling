namespace Starling.Css.Properties;

public enum PropertyId
{
    // Box / position
    Display,
    Position,
    Top,
    Right,
    Bottom,
    Left,
    ZIndex,
    Float,
    Clear,
    Width,
    MinWidth,
    MaxWidth,
    Height,
    MinHeight,
    MaxHeight,
    MarginTop,
    MarginRight,
    MarginBottom,
    MarginLeft,
    PaddingTop,
    PaddingRight,
    PaddingBottom,
    PaddingLeft,
    BoxSizing,
    OverflowX,
    OverflowY,
    OverflowClipMargin,
    BorderTopWidth,
    BorderRightWidth,
    BorderBottomWidth,
    BorderLeftWidth,
    BorderTopStyle,
    BorderRightStyle,
    BorderBottomStyle,
    BorderLeftStyle,
    BorderTopColor,
    BorderRightColor,
    BorderBottomColor,
    BorderLeftColor,
    BorderTopLeftRadius,
    BorderTopRightRadius,
    BorderBottomRightRadius,
    BorderBottomLeftRadius,
    Color,
    BackgroundColor,
    BackgroundImage,
    BackgroundPositionX,
    BackgroundPositionY,
    BackgroundSize,
    BackgroundRepeat,
    BackgroundAttachment,
    BackgroundOrigin,
    BackgroundClip,
    Opacity,
    Visibility,
    FontFamily,
    FontSize,
    FontStretch,
    FontStyle,
    FontVariationSettings,
    FontFeatureSettings,
    SizeAdjust,
    FontWeight,
    LineHeight,
    TextAlign,
    TextDecoration,
    TextTransform,
    WhiteSpace,
    Direction,

    // Flexbox
    FlexDirection,
    FlexWrap,
    FlexGrow,
    FlexShrink,
    FlexBasis,
    Order,
    JustifyContent,
    AlignItems,
    AlignSelf,
    AlignContent,
    JustifyItems,
    JustifySelf,

    // Grid
    GridTemplateColumns,
    GridTemplateRows,
    GridTemplateAreas,
    GridAutoColumns,
    GridAutoRows,
    GridAutoFlow,
    GridColumnStart,
    GridColumnEnd,
    GridRowStart,
    GridRowEnd,

    // Gap
    RowGap,
    ColumnGap,

    // Multi-column (CSS Multicol 1)
    ColumnCount,
    ColumnWidth,
    ColumnRuleWidth,
    ColumnRuleStyle,
    ColumnRuleColor,
    ColumnSpan,
    ColumnFill,

    // Sizing
    AspectRatio,
    ObjectFit,
    ObjectPosition,
    ContainIntrinsicWidth,
    ContainIntrinsicHeight,
    ContainIntrinsicInlineSize,
    ContainIntrinsicBlockSize,

    // Visual effects
    Transform,
    TransformOrigin,
    TransformBox,
    Translate,
    Scale,
    Rotate,
    Perspective,
    PerspectiveOrigin,
    TransformStyle,
    BackfaceVisibility,
    Filter,
    BackdropFilter,
    MixBlendMode,
    BackgroundBlendMode,
    ClipPath,
    ShapeOutside,
    ShapeMargin,
    ShapeImageThreshold,
    MaskImage,
    MaskPosition,
    MaskSize,
    MaskRepeat,
    MaskClip,
    MaskOrigin,
    MaskComposite,
    MaskMode,

    // Containment / rendering
    Contain,
    ContentVisibility,
    WillChange,
    Isolation,
    Container,
    ContainerType,
    ContainerName,

    // Scrolling
    ScrollBehavior,
    ScrollSnapType,
    ScrollSnapAlign,
    ScrollSnapStop,
    ScrollMarginTop,
    ScrollMarginRight,
    ScrollMarginBottom,
    ScrollMarginLeft,
    ScrollPaddingTop,
    ScrollPaddingRight,
    ScrollPaddingBottom,
    ScrollPaddingLeft,
    OverscrollBehaviorX,
    OverscrollBehaviorY,
    ScrollbarWidth,
    ScrollbarColor,
    ScrollbarGutter,

    // Forms / UI
    AccentColor,
    CaretColor,
    ColorScheme,
    Appearance,
    PointerEvents,
    UserSelect,
    Cursor,
    OutlineWidth,
    OutlineStyle,
    OutlineColor,
    OutlineOffset,
    Resize,
    TextOverflow,
    FieldSizing,

    // Logical: margin
    MarginInlineStart,
    MarginInlineEnd,
    MarginBlockStart,
    MarginBlockEnd,

    // Logical: padding
    PaddingInlineStart,
    PaddingInlineEnd,
    PaddingBlockStart,
    PaddingBlockEnd,

    // Logical: border width/style/color
    BorderInlineStartWidth,
    BorderInlineEndWidth,
    BorderBlockStartWidth,
    BorderBlockEndWidth,
    BorderInlineStartStyle,
    BorderInlineEndStyle,
    BorderBlockStartStyle,
    BorderBlockEndStyle,
    BorderInlineStartColor,
    BorderInlineEndColor,
    BorderBlockStartColor,
    BorderBlockEndColor,

    // Logical: border radii (corner-relative)
    BorderStartStartRadius,
    BorderStartEndRadius,
    BorderEndStartRadius,
    BorderEndEndRadius,

    // Logical: inset
    InsetInlineStart,
    InsetInlineEnd,
    InsetBlockStart,
    InsetBlockEnd,

    // Logical: sizing
    InlineSize,
    BlockSize,
    MinInlineSize,
    MinBlockSize,
    MaxInlineSize,
    MaxBlockSize,

    // Writing mode
    WritingMode,
    TextOrientation,
    UnicodeBidi,

    // Text decoration
    TextDecorationLine,
    TextDecorationStyle,
    TextDecorationColor,
    TextDecorationThickness,
    TextUnderlineOffset,
    TextUnderlinePosition,
    TextShadow,
    TextAlignLast,

    // Inline layout (CSS Inline 3)
    VerticalAlign,
    BaselineSource,

    // Text layout
    TextIndent,
    WordSpacing,
    LetterSpacing,
    WhiteSpaceCollapse,
    TextWrap,
    WordBreak,
    OverflowWrap,
    Hyphens,
    TabSize,
    LineBreak,

    // Transitions
    TransitionProperty,
    TransitionDuration,
    TransitionTimingFunction,
    TransitionDelay,
    TransitionBehavior,

    // Animations
    AnimationName,
    AnimationDuration,
    AnimationTimingFunction,
    AnimationDelay,
    AnimationIterationCount,
    AnimationDirection,
    AnimationFillMode,
    AnimationPlayState,
    AnimationComposition,
    AnimationTimeline,
    AnimationRangeStart,
    AnimationRangeEnd,

    // Scroll-driven animations (CSS Scroll-Driven Animations 1)
    ScrollTimelineName,
    ScrollTimelineAxis,
    ViewTimelineName,
    ViewTimelineAxis,
    ViewTimelineInset,
    TimelineScope,

    // Anchor positioning (CSS Anchor Positioning 1)
    AnchorName,
    PositionAnchor,
    PositionArea,
    AnchorScope,

    // Visual effects (appended): box shadow
    BoxShadow,
    // Generated content + lists (CSS Content 3, CSS Lists 3)
    Content,
    ListStyleType,
    ListStylePosition,
    ListStyleImage,
    Quotes,

    // CSS Overflow 4: -webkit-line-clamp and the legacy -webkit-box-orient
    // companion that keys the clamp pattern.
    LineClamp,
    BoxOrient,

    // SVG 2 painting and gradient stop properties, computed for inline SVG,
    // whose rasterizer takes them from the document cascade.
    Fill,
    Stroke,
    StrokeWidth,
    StopColor,
    FillOpacity,
    FillRule,
    StrokeOpacity,
    StrokeDasharray,
    StrokeDashoffset,
    StrokeLinecap,
    StrokeLinejoin,
    StrokeMiterlimit,
    StopOpacity,
    PaintOrder,
    VectorEffect,
    MarkerStart,
    MarkerMid,
    MarkerEnd,
    ClipRule,
    FloodColor,
    FloodOpacity,

    // CSS Fonts 4 §7.9: font-optical-sizing.
    FontOpticalSizing,

    // CSS Fonts 4 §2.8: font-synthesis-weight and font-synthesis-style.
    FontSynthesisWeight,
    FontSynthesisStyle,

    // CSS 2.1 §17.5.2 and §17.6.1: table-layout and border-spacing.
    TableLayout,
    BorderSpacing,

    // CSS Backgrounds 3 §6: border images.
    BorderImageSource,
    BorderImageSlice,
    BorderImageWidth,
    BorderImageOutset,
    BorderImageRepeat,

    // CSS Lists 3 §4.1: counters.
    CounterReset,
    CounterIncrement,
    CounterSet,

    // CSS Break 3 §5.4: box-decoration-break.
    BoxDecorationBreak,

    // CSS 2 §17.6: collapsing and separated table borders.
    BorderCollapse,

    // CSS Overscroll Behavior 1: flow-relative axes.
    OverscrollBehaviorInline,
    OverscrollBehaviorBlock,

    // CSS Fragmentation 3: break opportunities between and inside boxes.
    BreakBefore,
    BreakAfter,
    BreakInside,
    Orphans,
    Widows,
    CaptionSide,

    TextWrapMode,
    TextWrapStyle,
    FontKerning,
    InterpolateSize,
    FlexLineCount,

    // SVG 2 §7 geometry properties.
    X,
    Y,
    Cx,
    Cy,
    R,
    Rx,
    Ry,

    // SVG 2 §9.3.2 path data.
    D,

    WhiteSpaceTrim,
    FitTolerance,
    GridLanesDirection,
    GridLanesPack,

    // CSS Fonts 4 §3, §6 and §7.
    FontSizeAdjust,
    FontVariantLigatures,
    FontVariantCaps,
    FontVariantAlternates,
    FontVariantNumeric,
    FontVariantEastAsian,
    FontVariantPosition,
    FontVariantEmoji,
    FontSynthesisSmallCaps,
    FontSynthesisPosition,
    FontLanguageOverride,

    // CSS Text 3 §6.
    TextAlignAll,
    TextJustify,
    HyphenateCharacter,
    HyphenateLimitChars,
    HyphenateLimitLines,
    TextDecorationInset,
    TextDecorationSkip,
    TextDecorationSkipSelf,
    TextDecorationSkipBox,
    TextDecorationSkipSpaces,
    TextDecorationSkipInk,
    TextEmphasisStyle,
    TextEmphasisColor,
    TextEmphasis,
    TextEmphasisPosition,
    TextEmphasisSkip,
}
