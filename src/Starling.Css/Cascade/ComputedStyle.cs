using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Starling.Css.CounterStyle;
using Starling.Css.Cssom;
using Starling.Css.FontLoading;
using Starling.Css.Tokenizer;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.Cascade;

public sealed class ComputedStyle
{
    // Indexed by PropertyId and holding every property. Thousands of styles
    // stay alive for a whole layout pass, so this is an array, not a map.
    private readonly CssValue[] _values;
    private readonly double _resolution;

    public double EffectiveZoom { get; internal init; } = 1;

    // CSS Viewport 1 §4. Keep inheritance and CSSOM in CSS pixels. Percentages
    // already resolve against the scaled containing block during layout.
    public ComputedStyle ForLayout()
    {
        if (EffectiveZoom == 1)
        {
            return this;
        }

        var lengths = new Dictionary<PropertyId, CssValue>();
        foreach (var property in PropertyRegistry.All)
        {
            var value = _frame is null ? _values[(int)property] : FrameGet(property);
            var scaled = ScaleLengths(value);
            if (!ReferenceEquals(value, scaled))
            {
                lengths.Add(property, scaled);
            }
        }
        return WithOverrides(lengths);

        CssValue ScaleLengths(CssValue value) => value switch
        {
            CssLength { Value: not 0 } length when length.Unit.IsAbsolute() => length with { Value = length.Value * EffectiveZoom },
            CssValueList list when ScaleItems(list.Values) is { } items => new CssValueList(items),
            CssFunctionValue function when ScaleItems(function.Arguments) is { } args => function with { Arguments = args },
            _ => value,
        };

        CssValue[]? ScaleItems(IReadOnlyList<CssValue> items)
        {
            CssValue[]? copy = null;
            for (var i = 0; i < items.Count; i++)
            {
                var scaled = ScaleLengths(items[i]);
                if (!ReferenceEquals(scaled, items[i]))
                {
                    (copy ??= items.ToArray())[i] = scaled;
                }
            }
            return copy;
        }
    }

    public bool? FrameSizesWidth => Get(PropertyId.FrameSizing) switch
    {
        CssKeyword { Name: "content-width" } => true,
        CssKeyword { Name: "content-height" } => false,
        CssKeyword { Name: "content-inline-size" } => Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" },
        CssKeyword { Name: "content-block-size" } => Get(PropertyId.WritingMode) is not CssKeyword { Name: "horizontal-tb" },
        _ => null,
    };

    // An animation frame's few values over a style's array, which the frame
    // shares rather than copies: a frame samples every animated element.
    private readonly FrameValue[]? _frame;

    private readonly record struct FrameValue(PropertyId Id, CssValue Value);

    // More frame values than this copy the array, so a read scans few entries.
    private const int MaxFrameValues = 8;

    // Parsed once per style: paint reads the layers of every box each frame.
    private IReadOnlyList<BackgroundLayer>? _backgroundLayers;

    // Parsed once per style for the same reason; a style without a border
    // image keeps the sentinel so the check stays one reference compare.
    private object? _borderImage;

    // Parsed once per style: paint reads them for every box and text run each frame.
    private BackgroundClip? _bottomBackgroundClip;
    private TextDecorationLine? _decorationLines;
    private PositionScheme? _positionScheme;

    internal ComputedStyle(
        IReadOnlyDictionary<PropertyId, CssValue> values,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties)
        : this(ToArray(values), customProperties, resolution: 1)
    {
    }

    /// <summary><paramref name="values"/> is indexed by <see cref="PropertyId"/>
    /// and becomes the style's own storage.</summary>
    internal ComputedStyle(
        CssValue[] values,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        double resolution)
    {
        _resolution = resolution > 0 && double.IsFinite(resolution) ? resolution : 1;
        ComputeLineWidths(values);
        _values = values;
        CustomProperties = customProperties;
    }

    private ComputedStyle(
        (CssValue[] Values, FrameValue[]? Frame) storage,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        double resolution)
    {
        _resolution = resolution;
        _values = storage.Values;
        _frame = storage.Frame;
        CustomProperties = customProperties;
    }

    // This style's values with the overrides on top: a frame over the shared
    // array when they are few and leave the line widths alone, else a copy.
    private (CssValue[] Values, FrameValue[]? Frame) Merge(IReadOnlyDictionary<PropertyId, CssValue> overrides)
    {
        var count = (_frame?.Length ?? 0) + overrides.Count;
        if (count <= MaxFrameValues && !TouchesLineWidths(overrides))
        {
            var frame = new FrameValue[count];
            var n = 0;
            if (_frame is not null)
            {
                foreach (var entry in _frame)
                {
                    if (!overrides.ContainsKey(entry.Id))
                    {
                        frame[n++] = entry;
                    }
                }
            }

            if (overrides is Dictionary<PropertyId, CssValue> dictionary)
            {
                foreach (var (id, value) in dictionary)
                {
                    frame[n++] = new FrameValue(id, CssOpacity.Compute(id, value));
                }
            }
            else
            {
                foreach (var (id, value) in overrides)
                {
                    frame[n++] = new FrameValue(id, CssOpacity.Compute(id, value));
                }
            }

            return (_values, n == frame.Length ? frame : frame[..n]);
        }

        var merged = (CssValue[])_values.Clone();
        if (_frame is not null)
        {
            foreach (var entry in _frame)
            {
                merged[(int)entry.Id] = entry.Value;
            }
        }

        foreach (var (id, value) in overrides)
        {
            merged[(int)id] = CssOpacity.Compute(id, value);
        }

        ComputeLineWidths(merged);
        return (merged, null);
    }

    private static bool TouchesLineWidths(IReadOnlyDictionary<PropertyId, CssValue> overrides)
    {
        if (overrides.ContainsKey(PropertyId.OutlineOffset))
        {
            return true;
        }
        foreach (var (width, _) in LineWidths)
        {
            if (overrides.ContainsKey(width))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly (PropertyId Width, PropertyId Style)[] LineWidths =
    [
        (PropertyId.BorderTopWidth, PropertyId.BorderTopStyle),
        (PropertyId.BorderRightWidth, PropertyId.BorderRightStyle),
        (PropertyId.BorderBottomWidth, PropertyId.BorderBottomStyle),
        (PropertyId.BorderLeftWidth, PropertyId.BorderLeftStyle),
        (PropertyId.OutlineWidth, PropertyId.OutlineStyle),
        (PropertyId.ColumnRuleWidth, PropertyId.ColumnRuleStyle),
    ];

    private static readonly CssLength ThinWidth = new(1, CssLengthUnit.Px);
    private static readonly CssLength MediumWidth = new(3, CssLengthUnit.Px);
    private static readonly CssLength ThickWidth = new(5, CssLengthUnit.Px);

    private bool LineSuppressed(PropertyId style) => Get(style) is CssKeyword { Name: "none" or "hidden" };

    // Used widths affect layout even when the computed widths are equal.
    internal bool BorderSuppressionChanged(ComputedStyle other)
    {
        foreach (var (width, style) in LineWidths)
        {
            if (PropertyRegistry.ChangeOf(width) == PropertyChange.Layout
                && LineSuppressed(style) != other.LineSuppressed(style)
                && Get(width) is CssLength { Value: not 0 })
            {
                return true;
            }
        }

        return false;
    }

    // CSS Borders §3.4. Style suppresses only the used width. Inheritance
    // and transitions need the computed width even for a hidden line.
    private void ComputeLineWidths(CssValue[] values)
    {
        foreach (var (width, _) in LineWidths)
        {
            if (values[(int)width] is { } value)
            {
                values[(int)width] = LineDimension(value);
            }
        }
        if (values[(int)PropertyId.OutlineOffset] is { } offset)
        {
            values[(int)PropertyId.OutlineOffset] = LineDimension(offset);
        }
    }

    // CSS Values §6. The length is snapped both at computed value time
    // and after animation. Outline offsets retain their sign.
    internal CssValue LineDimension(CssValue value)
    {
        if (value is CssKeyword keyword)
        {
            value = keyword.Name switch
            {
                "thin" => ThinWidth,
                "medium" => MediumWidth,
                "thick" => ThickWidth,
                _ => keyword,
            };
        }

        if (value is not CssLength { Unit: CssLengthUnit.Px, Value: var width } || width == 0
            || double.IsInteger(width * _resolution))
        {
            return value;
        }

        var snapped = Snap(width, _resolution);
        return snapped == width ? value : new CssLength(snapped, CssLengthUnit.Px);

        static double Snap(double width, double scale)
        {
#if STARLING_BLOOD_ENGINE
            Span<double> values = stackalloc double[] { width, scale };
            if (Starling.Codecs.BloodNative.TryAnimationSample(values, 7))
            {
                return values[0];
            }
#endif
            var magnitude = Math.Abs(width) * scale;
            var upper = Math.Ceiling(magnitude);
            var tolerance = Math.Min(magnitude * 8.881784197001252e-16, 1e-8);
            var pixels = upper - magnitude <= tolerance ? upper : Math.Floor(magnitude);
            return Math.CopySign(Math.Max(1, pixels) / scale, width);
        }
    }

    private static CssValue[] ToArray(IReadOnlyDictionary<PropertyId, CssValue> values)
    {
        var array = new CssValue[PropertyRegistry.All.Count];
        foreach (var (id, value) in values)
        {
            array[(int)id] = value;
        }

        return array;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> CustomProperties { get; }

    // CSS Color 4 §14.5: currentcolor computes to itself. Only color itself
    // needs the inherited used value to resolve that keyword.
    internal CssColor? InheritedCurrentColor { get; init; }

    // CSS Display 3 §2.7. Inline flow descendants carry this constraint
    // through to their own children, even across display:contents.
    internal bool InlinifiesChildren { get; init; }

    /// <summary>The px value of <c>1rem</c> for this element's descendants:
    /// the root element's computed font size.</summary>
    internal double RootFontSizePx { get; init; } = 16d;

    /// <summary>The px value <c>rlh</c> resolves to in this element's descendants: the root element's line height.</summary>
    internal FontMetricLength RootLineHeight { get; init; } = CssResolutionContext.Default.RootLineHeight;

    /// <summary>The fonts, viewport and container that resolved this
    /// element's relative lengths. Keyframe values compute against it.</summary>
    internal CssResolutionContext LengthContext { get; init; } = CssResolutionContext.Default;

    /// <summary>The scheme chosen from the supported schemes and the media preference.</summary>
    public bool UsesDarkColorScheme => LengthContext.DarkColorScheme;

    /// <summary>CSS Color Adjustment 1 §2.1. An embedding element with a
    /// normal scheme passes the page preference on to its child.</summary>
    public Dom.FrameColorScheme EmbeddedColorScheme => new(UsesDarkColorScheme,
        Get(PropertyId.ColorScheme) is CssKeyword { Name: "normal" } ? LengthContext.PagePrefersDark : UsesDarkColorScheme);

    /// <summary>The surface behind the root element's background.</summary>
    public CssColor CanvasColor => SystemColors.CanvasColor(UsesDarkColorScheme);

    /// <summary>Scale for glyphs after font-size-adjust. The computed font-size and em units retain their original size.</summary>
    public double FontSizeScale => LengthContext.FontSizeScale;

    /// <summary>The text-autospace-size multiplier applied to the current font's CJK advance.</summary>
    public double TextAutospacePx => Get(PropertyId.TextAutospaceSize) is CssNumber size
        ? Math.Max(0, size.Value) * LengthContext.IcAdvancePx : 0;

    /// <summary>Named OpenType settings for the families in the font stack.</summary>
    public ImmutableArray<FontAlternate> NamedAlternates { get; internal init; } = [];

    internal TreeNameScopes? NameScopes { get; init; }

    /// <summary>The shadow tree of a named anchor or its reference.
    /// A null result denotes the document tree.</summary>
    public Starling.Dom.ShadowRoot? AnchorTree(PropertyId property) => NameScopes?.Anchors?.For(property);

    /// <summary>The context that resolved <c>font-size</c>: the parent's
    /// font and line height, with percentages of the parent's font size.</summary>
    internal CssResolutionContext FontSizeContext { get; init; } = CssResolutionContext.Default;

    /// <summary>The specified values a frame's font resolves again; null when nothing depends on the font.</summary>
    internal FontDependents? FontDependents { get; init; }

    /// <summary>The declarations a frame's animated custom properties resolve again; null when nothing reads a custom property.</summary>
    internal VarDependents? VarDependents { get; init; }

    /// <summary>The properties this style took from its parent; null when none.</summary>
    internal InheritedProperties? Inherited { get; init; }

    /// <summary>The longhands that animations which are current or in effect
    /// target; null when none. See <see cref="WillChange"/>.</summary>
    internal PropertyId[]? AnimatedWillChange { get; init; }

    internal PropertyId[]? ImportantPosition { get; init; }

    /// <summary>The position fallback origin loses to important declarations and active animations.</summary>
    public bool CanApplyPositionFallback(PropertyId property)
        => Array.IndexOf(ImportantPosition ?? [], property) < 0 && Array.IndexOf(AnimatedWillChange ?? [], property) < 0;

    /// <summary>
    /// True when the element acts as if <c>will-change</c> named one of
    /// <paramref name="properties"/>: its computed value names one, or an
    /// animation or transition that is current or in effect targets one (Web
    /// Animations 1 §5.7). Animations match by longhand name. The computed
    /// <c>will-change</c> value stays as the cascade set it. The set should
    /// compare names without case.
    /// </summary>
    public bool WillChange(IReadOnlySet<string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        switch (Get(PropertyId.WillChange))
        {
            case CssKeyword keyword when properties.Contains(keyword.Name):
                return true;
            case CssValueList list:
                foreach (var value in list.Values)
                {
                    if (value is CssKeyword named && properties.Contains(named.Name))
                    {
                        return true;
                    }
                }

                break;
        }

        if (AnimatedWillChange is { } animated)
        {
            foreach (var id in animated)
            {
                if (properties.Contains(PropertyRegistry.Name(id)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>This style for an element whose animations target
    /// <paramref name="properties"/> while current or in effect, or none when null.</summary>
    internal ComputedStyle WithAnimatedWillChange(PropertyId[]? properties, TreeNameScopes? scopes)
    {
        if (properties is null && AnimatedWillChange is null && NameScopes == scopes)
        {
            return this;
        }

        return new ComputedStyle((_values, _frame), CustomProperties, _resolution)
        {
            EffectiveZoom = EffectiveZoom,
            NamedAlternates = NamedAlternates,
            NameScopes = scopes,
            InlinifiesChildren = InlinifiesChildren,
            InheritedCurrentColor = InheritedCurrentColor,
            RootFontSizePx = RootFontSizePx,
            RootLineHeight = RootLineHeight,
            LengthContext = LengthContext,
            FontSizeContext = FontSizeContext,
            FontDependents = FontDependents,
            VarDependents = VarDependents,
            Inherited = Inherited,
            Registrations = Registrations,
            AnimatedWillChange = properties,
            ImportantPosition = ImportantPosition,
        };
    }

    /// <summary>The registered custom properties the cascade computed this style with.</summary>
    internal IReadOnlyDictionary<string, PropertiesValues.CustomPropertyRegistration> Registrations { get; init; } = NoRegistrations;

    internal static readonly IReadOnlyDictionary<string, PropertiesValues.CustomPropertyRegistration> NoRegistrations =
        new Dictionary<string, PropertiesValues.CustomPropertyRegistration>(StringComparer.Ordinal);

    public CssValue Get(PropertyId property)
    {
        if (property == PropertyId.TextAlign)
        {
            var align = Get(PropertyId.TextAlignAll);
            return align is CssKeyword { Name: "justify" } && Get(PropertyId.TextAlignLast) is CssKeyword { Name: "justify" }
                ? new CssKeyword("justify-all") : align;
        }
        if (property == PropertyId.WhiteSpace
            && Get(PropertyId.WhiteSpaceCollapse) is CssKeyword collapse
            && Get(PropertyId.TextWrapMode) is CssKeyword wrap)
        {
            var trim = Get(PropertyId.WhiteSpaceTrim);
            if (trim is CssKeyword { Name: "none" } && PropertyRegistry.WhiteSpaceKeyword(collapse.Name, wrap.Name) is { } legacy)
            {
                return legacy;
            }
            var values = new List<CssValue>(3);
            if (collapse.Name != "collapse")
            {
                values.Add(collapse);
            }
            if (wrap.Name != "wrap")
            {
                values.Add(wrap);
            }
            if (trim is CssValueList edges)
            {
                values.AddRange(edges.Values);
            }
            else if (trim is not CssKeyword { Name: "none" })
            {
                values.Add(trim);
            }
            return values.Count == 1 ? values[0] : new CssValueList(values);
        }
        if (property == PropertyId.TextWrap)
        {
            var mode = Get(PropertyId.TextWrapMode);
            var style = Get(PropertyId.TextWrapStyle);
            return style is CssKeyword { Name: "auto" } ? mode
                : mode is CssKeyword { Name: "wrap" } ? style
                : new CssValueList([mode, style]);
        }

        return _frame is null ? _values[(int)property] : FrameGet(property);
    }

    /// <summary>True when <paramref name="other"/> computes <paramref name="property"/> to an equal value.
    /// A value kind that has no deep comparison can report a false difference.</summary>
    public bool SameValue(PropertyId property, ComputedStyle other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return (property != PropertyId.Color || InheritedCurrentColor == other.InheritedCurrentColor)
            && (property != PropertyId.PositionTryFallbacks || ImportantPosition.AsSpan().SequenceEqual(other.ImportantPosition.AsSpan()))
            && ReferenceEquals(NameScopes?.For(property), other.NameScopes?.For(property))
            && CssValueEquality.DeepEquals(Get(property), other.Get(property));
    }

    private CssValue FrameGet(PropertyId property)
    {
        foreach (var entry in _frame!)
        {
            if (entry.Id == property)
            {
                return entry.Value;
            }
        }

        return _values[(int)property];
    }

    /// <summary>
    /// Value-equality over the resolved property map — true when every property
    /// resolves to an equal <see cref="CssValue"/> (records compare structurally).
    /// Incremental layout uses this to decide whether a re-cascaded element is
    /// unchanged and its laid-out subtree can be reused. Custom properties feed
    /// <c>var()</c> which is already resolved into the property map at compute
    /// time, so they need not be compared separately for layout/paint equality.
    /// </summary>
    public bool ValuesEqual(ComputedStyle? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || InheritedCurrentColor != other.InheritedCurrentColor || NameScopes != other.NameScopes
            || !ImportantPosition.AsSpan().SequenceEqual(other.ImportantPosition.AsSpan())
            || !NamedAlternates.AsSpan().SequenceEqual(other.NamedAlternates.AsSpan()))
        {
            return false;
        }

        for (var i = 0; i < _values.Length; i++)
        {
            if (!CssValueEquality.DeepEquals(Get((PropertyId)i), other.Get((PropertyId)i)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether <paramref name="other"/> holds everything this style
    /// gives its element and its descendants: every property value, the custom
    /// properties, and the font and length contexts descendants resolve against.</summary>
    internal bool SameComputation(ComputedStyle other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return InlinifiesChildren == other.InlinifiesChildren
            && RootFontSizePx.Equals(other.RootFontSizePx)
            && RootLineHeight.Equals(other.RootLineHeight)
            && Equals(LengthContext, other.LengthContext)
            && Equals(FontSizeContext, other.FontSizeContext)
            && SameFontDependents(FontDependents, other.FontDependents)
            && VarDependents.Same(VarDependents, other.VarDependents)
            && ReferenceEquals(Registrations, other.Registrations)
            && SameCustomProperties(CustomProperties, other.CustomProperties)
            && ValuesEqual(other);
    }

    private static bool SameFontDependents(FontDependents? a, FontDependents? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null
            || !CssValueEquality.DeepEquals(a.FontSize, b.FontSize)
            || !CssValueEquality.DeepEquals(a.LineHeight, b.LineHeight)
            || !a.Inherited.SequenceEqual(b.Inherited)
            || a.Lengths.Count != b.Lengths.Count
            || !a.InheritedCustom.SequenceEqual(b.InheritedCustom)
            || a.CustomLengths.Count != b.CustomLengths.Count)
        {
            return false;
        }

        for (var i = 0; i < a.CustomLengths.Count; i++)
        {
            if (a.CustomLengths[i].Key != b.CustomLengths[i].Key || !SameComponents(a.CustomLengths[i].Value, b.CustomLengths[i].Value))
            {
                return false;
            }
        }

        for (var i = 0; i < a.Lengths.Count; i++)
        {
            if (a.Lengths[i].Key != b.Lengths[i].Key || !CssValueEquality.DeepEquals(a.Lengths[i].Value, b.Lengths[i].Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameCustomProperties(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> a,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var (name, value) in a)
        {
            if (!b.TryGetValue(name, out var other) || !SameComponents(value, other))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool SameComponents(IReadOnlyList<CssComponentValue> a, IReadOnlyList<CssComponentValue> b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            var same = (a[i], b[i]) switch
            {
                (CssTokenValue x, CssTokenValue y) => x.Token.Equals(y.Token),
                (CssSimpleBlock x, CssSimpleBlock y) => x.StartToken == y.StartToken && SameComponents(x.Values, y.Values),
                (CssFunction x, CssFunction y) => string.Equals(x.Name, y.Name, StringComparison.Ordinal) && SameComponents(x.Values, y.Values),
                _ => false,
            };
            if (!same)
            {
                return false;
            }
        }

        return true;
    }

    public bool TryGet(PropertyId property, out CssValue value)
    {
        if ((uint)property < (uint)_values.Length)
        {
            value = Get(property);
            return true;
        }
        value = default!;
        return false;
    }

    /// <summary>
    /// Returns a new <see cref="ComputedStyle"/> with the given property values
    /// overlaid on top of this one, such as in-flight animation samples
    /// (CSS Animations 1 §3.2) or HTML dimension attributes. Custom
    /// properties are unchanged.
    /// </summary>
    public ComputedStyle WithOverrides(IReadOnlyDictionary<PropertyId, CssValue> overrides)
    {
        if (overrides.Count == 0)
        {
            return this;
        }

        return new ComputedStyle(Merge(overrides), CustomProperties, _resolution)
        {
            EffectiveZoom = EffectiveZoom,
            NamedAlternates = NamedAlternates,
            NameScopes = NameScopes,
            InlinifiesChildren = InlinifiesChildren,
            InheritedCurrentColor = InheritedCurrentColor,
            RootFontSizePx = RootFontSizePx,
            RootLineHeight = RootLineHeight,
            LengthContext = LengthContext,
            FontSizeContext = FontSizeContext,
            FontDependents = FontDependents?.Without(overrides),
            VarDependents = VarDependents,
            Inherited = Inherited?.Without(overrides),
            Registrations = Registrations,
            AnimatedWillChange = AnimatedWillChange,
            ImportantPosition = ImportantPosition,
        };
    }

    /// <summary>
    /// <see cref="WithOverrides"/> for an animation frame that also gives the
    /// element <paramref name="customProperties"/>. The font- and
    /// custom-property-dependent values stay, so the next frame resolves them
    /// again.
    /// </summary>
    internal ComputedStyle WithFrame(
        IReadOnlyDictionary<PropertyId, CssValue> overrides,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        ComputedStyle? inheritedFrom = null)
        => WithFrameFont(overrides, LengthContext, FontSizeContext, customProperties, inheritedFrom);

    /// <summary>
    /// <see cref="WithOverrides"/> for a frame whose font differs from the
    /// cascade's: <paramref name="lengthContext"/> resolved the overrides and
    /// <paramref name="fontSizeContext"/> the font size. The font-dependent
    /// values stay, so the next frame resolves them again.
    /// </summary>
    internal ComputedStyle WithFrameFont(
        IReadOnlyDictionary<PropertyId, CssValue> overrides,
        CssResolutionContext lengthContext,
        CssResolutionContext fontSizeContext,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        ComputedStyle? inheritedFrom = null)
    {
        return new ComputedStyle(Merge(overrides), customProperties, _resolution)
        {
            EffectiveZoom = EffectiveZoom,
            NamedAlternates = NamedAlternates,
            NameScopes = inheritedFrom is null ? NameScopes : TreeNameScopes.Follow(NameScopes, inheritedFrom.NameScopes, overrides),
            InlinifiesChildren = InlinifiesChildren,
            InheritedCurrentColor = InheritedCurrentColor,
            RootFontSizePx = RootFontSizePx,
            RootLineHeight = RootLineHeight,
            LengthContext = lengthContext,
            FontSizeContext = fontSizeContext,
            FontDependents = FontDependents,
            VarDependents = VarDependents,
            Inherited = Inherited,
            Registrations = Registrations,
            AnimatedWillChange = AnimatedWillChange,
            ImportantPosition = ImportantPosition,
        };
    }

    /// <summary>
    /// Builds the computed style for an anonymous box generated inside the
    /// element this style belongs to. Per CSS 2.1 §9.2.1.1 (and CSS Flexbox 1
    /// §4): an anonymous box inherits the <em>inherited</em> properties from its
    /// parent and takes the <em>initial</em> value for every non-inherited
    /// property. Copying the parent style wholesale instead would leak the
    /// parent's <c>width</c>/<c>flex-*</c>/<c>background</c>/box-model onto the
    /// wrapper — e.g. an anonymous flex item picking up a container's
    /// <c>width:100%</c> as its flex-basis and ballooning, shoving its siblings
    /// aside. Text-affecting properties (font, color, white-space, …) survive so
    /// the wrapped inline run still renders with the parent's typography.
    /// </summary>
    public ComputedStyle ForAnonymousChild()
    {
        var values = new CssValue[_values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var id = (PropertyId)i;
            values[i] = PropertyRegistry.Inherits(id)
                ? Get(id)
                : PropertyRegistry.InitialValue(id);
        }

        return new ComputedStyle(values, CustomProperties, _resolution)
        {
            EffectiveZoom = EffectiveZoom,
            NamedAlternates = NamedAlternates,
            NameScopes = NameScopes,
            InlinifiesChildren = InlinifiesChildren,
            InheritedCurrentColor = InheritedCurrentColor,
            RootFontSizePx = RootFontSizePx,
            RootLineHeight = RootLineHeight,
            LengthContext = LengthContext,
            FontSizeContext = FontSizeContext,
        };
    }

    /// <summary>Layout-time used-value resolution. Resolves any remaining
    /// percentages or symbolic units (e.g. percentages, container units when
    /// a container basis is supplied) using <paramref name="ctx"/>.</summary>
    public CssValue UsedValue(PropertyId property, CssResolutionContext ctx)
        => CssCalcResolver.Resolve(Get(property), ctx);

    /// <summary>Resolve a property's value to a px length given a containing-block
    /// basis in pixels. Returns 0 if the value is not length-typed.</summary>
    public double UsedLengthPx(PropertyId property, double containingBlockPx, CssResolutionContext baseCtx)
    {
        var ctx = baseCtx with { PercentageBasisPx = containingBlockPx };
        return UsedValue(property, ctx) switch
        {
            CssLength { Unit: CssLengthUnit.Px } len => len.Value,
            CssNumber n => n.Value,
            _ => 0,
        };
    }

    public CssLength GetLength(PropertyId property)
        => Get(property) as CssLength ?? CssLength.Zero;

    public CssColor GetColor(PropertyId property)
        => UsedColor(property) as CssColor ?? CssColor.Black;

    private CssValue UsedColor(PropertyId property)
    {
        var value = Get(property);
        if (value is CssColorExpression colorExpression)
        {
            var current = property == PropertyId.Color ? InheritedCurrentColor ?? CssColor.Black : GetColor(PropertyId.Color);
            return colorExpression.Compute(currentColor: current);
        }
        if (value is CssKeyword { Name: var name })
        {
            if (name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase))
            {
                return property == PropertyId.Color ? InheritedCurrentColor ?? CssColor.Black : UsedColor(PropertyId.Color);
            }
            if (SystemColors.TryGet(name, out var color))
            {
                return color;
            }
        }
        return value;
    }

    public string GetPropertyValue(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        // Custom properties (--foo) are stored in a parallel dictionary;
        // serialize their component-value list back to text per CSSOM §6.7.4.
        if (name.StartsWith("--", StringComparison.Ordinal))
        {
            return CustomProperties.TryGetValue(name, out var tokens) ? SerializeCustomProperty(tokens) : string.Empty;
        }
        if (!PropertyRegistry.TryGetPropertyId(name, out var property))
        {
            return string.Empty;
        }

        property = StyleEngine.PhysicalProperty(this, property);
        var value = Get(property);
        return SerializePropertyValue(property, PropertyRegistry.IsColorProperty(property) ? WithSystemColors(value) : value);
    }

    private string SerializePropertyValue(PropertyId property, CssValue value)
    {
        if (property is PropertyId.Filter or PropertyId.BackdropFilter && value is not CssKeyword)
        {
            return FilterText(value);
        }
        if (property == PropertyId.FontPalette)
        {
            return CssFontPalette.Serialize(value);
        }
        if (property == PropertyId.ViewTransitionName && value is CssKeyword transitionName)
        {
            return CssValueSerializer.TransitionName(transitionName);
        }
        if (property == PropertyId.ContainerName)
        {
            return CssValueSerializer.ContainerName(value);
        }
        if (property is PropertyId.AnchorName or PropertyId.PositionAnchor or PropertyId.AnchorScope)
        {
            return CssValueSerializer.AnchorName(value);
        }
        if (property == PropertyId.PositionArea)
        {
            return CssAnchorArea.Serialize(value, computed: true);
        }
        if (property == PropertyId.PositionTryFallbacks)
        {
            return CssPositionOption.Serialize(value, computed: true);
        }
        if (property == PropertyId.Container && PropertyRegistry.TryGetLonghands("container", out var container))
        {
            return ShorthandSerializer.Serialize("container", container, id => SerializePropertyValue(id, Get(id)));
        }
        if (property == PropertyId.ColorScheme)
        {
            return ColorFunctionSerializer.Scheme(value is CssValueList list ? list.Values : [value]);
        }
        if (property == PropertyId.AspectRatio)
        {
            return ToCssText(PropertyRegistry.ExpandRatio(value));
        }
        if (value is CssLength { Value: not 0 })
        {
            foreach (var (width, style) in LineWidths)
            {
                if (property == width && LineSuppressed(style))
                {
                    return "0px";
                }
            }
        }

        if (property == PropertyId.LineClamp && value is CssLineClamp lineClamp)
        {
            return lineClamp.Serialize(includeLegacy: false);
        }
        if (property == PropertyId.TextSpacing)
        {
            return ShorthandSerializer.TextSpacing(ToCssText(Get(PropertyId.TextSpacingTrim)), ToCssText(Get(PropertyId.TextAutospace)));
        }
        if (property == PropertyId.TextEmphasis)
        {
            var mark = CssomDeclarationBlock.ValueText(Get(PropertyId.TextEmphasisStyle));
            return $"{mark} {ToCssText(UsedColor(PropertyId.TextEmphasisColor))}";
        }
        if (property == PropertyId.TextDecorationSkip && PropertyRegistry.TryGetLonghands("text-decoration-skip", out var skip))
        {
            return ShorthandSerializer.Serialize("text-decoration-skip", skip, id => ToCssText(Get(id)));
        }
        if (property == PropertyId.TextDecorationInset && value is CssValueList { Values: [var start, var end] })
        {
            var first = ToCssText(start);
            var last = ToCssText(end);
            return first == last ? first : $"{first} {last}";
        }
        if (property == PropertyId.TextDecoration && PropertyRegistry.TryGetLonghands("text-decoration", out var longhands))
        {
            // Keep the initial currentcolor keyword until the shorthand
            // has omitted its default components.
            return ShorthandSerializer.Serialize("text-decoration", longhands, id => ToCssText(WithSystemColors(Get(id))));
        }

        // Animation endpoints can retain unconverted axis numbers.
        if (property == PropertyId.Scale && value is not ScaleValue && TransformParser.AsScale(value) is { } scale)
        {
            return scale.ToString();
        }

        if (property is PropertyId.ScrollSnapAlign or PropertyId.ScrollSnapType
            && value is CssValueList { Values: [CssKeyword axis, CssKeyword second] }
            && second.Name == (property == PropertyId.ScrollSnapType ? "proximity" : axis.Name))
        {
            return axis.Name;
        }

        if (property == PropertyId.LetterSpacing && value is CssLength { Value: 0 } or CssNumber { Value: 0 })
        {
            return "normal";
        }

        if (property == PropertyId.WordSpacing && value is CssKeyword { Name: "normal" } or CssNumber { Value: 0 })
        {
            return "0px";
        }

        if (GridPlacement.IsLine(property))
        {
            return GridPlacement.Line(value);
        }

        if (property == PropertyId.GridAutoFlow)
        {
            return GridPlacement.AutoFlow(value);
        }

        if (property == PropertyId.GridLanesDirection
            && value is CssValueList { Values: [CssKeyword direction, CssKeyword { Name: "track-reverse" }, CssKeyword { Name: "fill-reverse" }] })
        {
            return $"{direction.Name} fill-reverse track-reverse";
        }

        if (property is PropertyId.ListStyleType or PropertyId.CounterIncrement or PropertyId.CounterReset or PropertyId.CounterSet)
        {
            return CounterValues.Serialize(value);
        }
        if (property is PropertyId.Content or PropertyId.GridTemplateAreas or PropertyId.Quotes)
        {
            return ContentText(value);
        }

        if (property is PropertyId.AnimationTimingFunction or PropertyId.TransitionTimingFunction)
        {
            return Animations.TimingFunction.ComputedText(value);
        }

        if (AnimationText.Handles(property))
        {
            return AnimationText.Serialize(property, value, resolveAuto: property == PropertyId.AnimationDuration
                && Get(PropertyId.AnimationTimeline) is CssKeyword { Name: "auto" });
        }

        if (property is PropertyId.FontFamily && value is CssValueList or CssString or CssKeyword)
        {
            return FontFamilyValueParser.Serialize(value);
        }

        if (property is PropertyId.HyphenateCharacter or PropertyId.FontFeatureSettings or PropertyId.FontVariationSettings or PropertyId.FontLanguageOverride
            or PropertyId.FontVariantAlternates or PropertyId.TextEmphasisStyle)
        {
            return CssomDeclarationBlock.ValueText(value);
        }

        // Compositing 1 §3.4.3: one comma-separated entry per layer.
        return property is PropertyId.BackgroundBlendMode && value is CssValueList modes
            ? string.Join(", ", modes.Values.Select(ToCssText))
            : ToCssText(value);
    }

    // CSSOM 6.7.2: a string in a content list serializes with its quotes.
    private static string ContentText(CssValue value) => value switch
    {
        CssString text => Selectors.SelectorSerializer.SerializeString(text.Value),
        CssValueList list => string.Join(' ', list.Values.Select(ContentText)),
        CssFunctionValue { Name: "counter" or "counters" } => CounterValues.Serialize(value),
        _ => ToCssText(value),
    };

    /// <summary>
    /// CSS Variables 1 §4.1: a custom property value serializes as the author
    /// wrote it, and an empty one as a single space. A value built by
    /// substitution serializes its tokens, with a comment between two tokens
    /// that would otherwise tokenize as one.
    /// </summary>
    public static string SerializeCustomProperty(IReadOnlyList<CssComponentValue> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (tokens is SourcedComponentValues sourced)
        {
            return sourced.Text.Length == 0 ? " " : sourced.Text;
        }

        var text = SerializeComponents(tokens, comments: true);
        return text.Length == 0 ? " " : text;
    }

    /// <summary>
    /// The resolved value of <paramref name="name"/> (CSSOM §9), which
    /// <c>getComputedStyle</c> returns. <paramref name="parentBox"/> is the
    /// style of the element whose box contains this one, past any
    /// <c>display: contents</c> ancestors, or null at the root.
    /// <paramref name="generatesBox"/> is false when the element or an
    /// ancestor has <c>display: none</c>, or the element has
    /// <c>display: contents</c>. An <c>auto</c> minimum size stays
    /// <c>auto</c> for a box that is a flex or grid item or has a preferred
    /// aspect ratio, and resolves to <c>0px</c> otherwise (css-sizing-3 §5.2).
    /// <paramref name="transformBox"/> is the reference box of the element's
    /// box, or null when it has no box; <c>transform</c> then resolves to its
    /// computed function list.
    /// </summary>
    public string GetResolvedPropertyValue(string name, ComputedStyle? parentBox, TransformContext? transformBox, bool generatesBox)
    {
        if (!PropertyRegistry.TryGetPropertyId(name, out var property))
        {
            return GetPropertyValue(name);
        }

        property = StyleEngine.PhysicalProperty(this, property);
        // CSS Display 3 §2.7. Blockification affects the resolved value
        // even for descendants of display:none and absent pseudo boxes.
        if (property == PropertyId.Display && Get(property) is CssKeyword display
            && (IsFlexOrGridItem(parentBox) || PositionScheme is PositionScheme.Absolute or PositionScheme.Fixed
                || Get(PropertyId.Float) is CssKeyword { Name: "left" or "right" or "inline-start" or "inline-end" }))
        {
            return display.Name switch
            {
                "inline" or "inline-block" or "run-in" or "run-in flow-root" => "block",
                "inline list-item" or "run-in list-item" => "list-item",
                "inline flow-root list-item" or "run-in flow-root list-item" => "flow-root list-item",
                "inline-flex" or "run-in flex" => "flex",
                "inline-grid" or "run-in grid" => "grid",
                "inline-grid-lanes" or "run-in grid-lanes" => "grid-lanes",
                "inline-table" or "run-in table" => "table",
                "table-row" or "table-row-group" or "table-header-group" or "table-footer-group"
                    or "table-cell" or "table-column-group" or "table-column" or "table-caption" => "block",
                "ruby" or "run-in ruby" => "block ruby",
                "ruby-base" or "ruby-text" or "ruby-base-container" or "ruby-text-container" => "block",
                _ => display.Name,
            };
        }

        if (TryGetResolvedBackgroundValue(property) is { } background)
        {
            return background;
        }

        if ((property is PropertyId.TransformOrigin or PropertyId.PerspectiveOrigin) && transformBox is { } originBox)
        {
            if (TransformOrigin.ResolveText(property == PropertyId.PerspectiveOrigin, Get(property), originBox.Width, originBox.Height) is { } origin)
            {
                return origin;
            }
        }

        if (property == PropertyId.Transform)
        {
            return ResolvedTransform(transformBox);
        }

        // [Spec] CSSOM 6.7.2: a color resolves to its used value. currentcolor,
        // in a color or a shadow, and the auto of caret-color and outline-color
        // use the color property. A system color resolves to its color.
        var value = Get(property);
        var color = UsedColor(PropertyId.Color);
        if (property is PropertyId.CaretColor or PropertyId.OutlineColor && value is CssKeyword { Name: var keyword }
            && keyword.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return ToCssText(color);
        }

        if (property is PropertyId.BoxShadow)
        {
            return ResolvedBoxShadow(WithCurrentColor(WithSystemColors(value), color), color);
        }

        if (PropertyRegistry.IsColorProperty(property))
        {
            value = WithSystemColors(value);
        }

        if (WithCurrentColor(value, color) is var used && !ReferenceEquals(used, Get(property)))
        {
            return ToCssText(used);
        }

        if (property is not (PropertyId.MinWidth or PropertyId.MinHeight or PropertyId.MinInlineSize or PropertyId.MinBlockSize))
        {
            return SerializePropertyValue(property, value);
        }

        return value switch
        {
            CssKeyword { Name: "auto" } => generatesBox && (IsFlexOrGridItem(parentBox) || Get(PropertyId.AspectRatio) is not CssKeyword { Name: "auto" })
                ? "auto"
                : "0px",
            CssNumber { Value: 0 } => "0px",
            _ => ToCssText(value),
        };
    }

    // CSS Backgrounds 3 §3: each layered longhand computes to a list with one
    // item per specified layer, keywords and edge offsets resolved.
    private string? TryGetResolvedBackgroundValue(PropertyId property) => property switch
    {
        PropertyId.BackgroundImage => CssBackground.SerializeImages(WithCurrentColor(Get(property), GetColor(PropertyId.Color))),
        PropertyId.BackgroundPositionX => CssBackground.SerializePositionAxes(CssBackground.ParsePositionsX(Get(property))),
        PropertyId.BackgroundPositionY => CssBackground.SerializePositionAxes(CssBackground.ParsePositionsY(Get(property))),
        PropertyId.BackgroundSize => CssBackground.SerializeSizes(CssBackground.ParseSizes(Get(property))),
        PropertyId.BackgroundRepeat => CssBackground.SerializeRepeats(CssBackground.ParseRepeats(Get(property))),
        PropertyId.BackgroundAttachment => CssBackground.SerializeAttachments(CssBackground.ParseAttachments(Get(property))),
        PropertyId.BackgroundOrigin => CssBackground.SerializeOrigins(CssBackground.ParseOrigins(Get(property))),
        PropertyId.BackgroundClip => CssBackground.SerializeClips(CssBackground.ParseClips(Get(property))),
        PropertyId.BorderImageSource or PropertyId.BorderImageSlice or PropertyId.BorderImageWidth
            or PropertyId.BorderImageOutset or PropertyId.BorderImageRepeat => CssBorderImage.Serialize(property, Get(property)),
        _ => null,
    };

    /// <summary>The painted background layers, top layer first; empty when
    /// every <c>background-image</c> is <c>none</c>.</summary>
    public IReadOnlyList<BackgroundLayer> BackgroundLayers
        => _backgroundLayers ??= CssBackground.ResolveLayers(
            WithCurrentColor(Get(PropertyId.BackgroundImage), GetColor(PropertyId.Color)),
            Get(PropertyId.BackgroundPositionX),
            Get(PropertyId.BackgroundPositionY),
            Get(PropertyId.BackgroundSize),
            Get(PropertyId.BackgroundRepeat),
            Get(PropertyId.BackgroundAttachment),
            Get(PropertyId.BackgroundOrigin),
            Get(PropertyId.BackgroundClip));

    /// <summary>The <c>background-clip</c> of the bottom layer, which also clips the background
    /// color (CSS Backgrounds 3 §3.10): the clip list repeated to the number of
    /// <c>background-image</c> entries, <c>none</c> entries included.</summary>
    public BackgroundClip BottomBackgroundClip => _bottomBackgroundClip ??= CssBackground.BottomClip(
        Get(PropertyId.BackgroundImage), Get(PropertyId.BackgroundClip));

    /// <summary>The inherited interpolation preference for scaled images.</summary>
    public ImageRendering ImageRendering => Get(PropertyId.ImageRendering) switch
    {
        CssKeyword { Name: "smooth" } => ImageRendering.Smooth,
        CssKeyword { Name: "high-quality" } => ImageRendering.HighQuality,
        CssKeyword { Name: "pixelated" } => ImageRendering.Pixelated,
        CssKeyword { Name: "crisp-edges" } => ImageRendering.CrispEdges,
        _ => ImageRendering.Auto,
    };

    /// <summary>The positioning scheme of <c>position</c>; a value it does not name is <c>static</c>.</summary>
    public PositionScheme PositionScheme => _positionScheme ??= Get(PropertyId.Position) is CssKeyword { Name: var name }
        ? name.Equals("relative", StringComparison.OrdinalIgnoreCase) ? PositionScheme.Relative
            : name.Equals("absolute", StringComparison.OrdinalIgnoreCase) ? PositionScheme.Absolute
            : name.Equals("fixed", StringComparison.OrdinalIgnoreCase) ? PositionScheme.Fixed
            : name.Equals("sticky", StringComparison.OrdinalIgnoreCase) ? PositionScheme.Sticky
            : PositionScheme.Static
        : PositionScheme.Static;

    /// <summary>The lines of <c>text-decoration-line</c>, or of the legacy <c>text-decoration</c>
    /// value when the longhand names none.</summary>
    public TextDecorationLine DecorationLines => _decorationLines ??= CssTextDecoration.Lines(Get(PropertyId.TextDecorationLine))
        is var lines && lines != TextDecorationLine.None
        ? lines
        : CssTextDecoration.Lines(Get(PropertyId.TextDecoration));

    /// <summary>The border image (CSS Backgrounds 3 §6), or null when
    /// <c>border-image-source</c> is <c>none</c>.</summary>
    public BorderImage? BorderImage
    {
        get
        {
            _borderImage ??= (object?)CssBorderImage.Resolve(
                Get(PropertyId.BorderImageSource),
                Get(PropertyId.BorderImageSlice),
                Get(PropertyId.BorderImageWidth),
                Get(PropertyId.BorderImageOutset),
                Get(PropertyId.BorderImageRepeat)) ?? NoBorderImage;
            return _borderImage as BorderImage;
        }
    }

    private static readonly object NoBorderImage = new();

    // CSSOM resolved value and CSS Transforms 2: an element with a box resolves
    // transform to the matrix of its function list; without one it keeps the
    // list, unless the list needs no box to become a matrix.
    private string ResolvedTransform(TransformContext? transformBox)
    {
        if (TransformParser.AsList(Get(PropertyId.Transform)) is not { } list)
        {
            return "none";
        }

        if (transformBox is { } box)
        {
            return list.ToMatrix(box).ToCssString();
        }

        return list.NeedsContext ? list.ToString() : list.ToMatrix(TransformContext.Empty).ToCssString();
    }

    private bool IsFlexOrGridItem(ComputedStyle? parentBox)
        => Get(PropertyId.Display) is not CssKeyword { Name: "none" or "contents" }
           && Get(PropertyId.Position) is not CssKeyword { Name: "absolute" or "fixed" }
           && parentBox?.Get(PropertyId.Display) is CssKeyword { Name: "flex" or "inline-flex" or "grid" or "inline-grid" or "grid-lanes" or "inline-grid-lanes" };

    // -----------------------------------------------------------------
    // Custom-property serialization (CSS Syntax §8.1)
    // -----------------------------------------------------------------

    private static string SerializeComponents(IReadOnlyList<CssComponentValue> values, bool comments)
    {
        var writer = new ComponentWriter(new StringBuilder(), comments);
        writer.Append(values);
        return writer.Text.ToString().Trim();
    }

    // The two sides of a function or block participate in the CSS Syntax
    // serialization table just like ordinary tokens.
    private struct ComponentWriter(StringBuilder text, bool comments)
    {
        public StringBuilder Text { get; } = text;
        private CssToken? _previous;

        public void Append(IReadOnlyList<CssComponentValue> values)
        {
            for (int i = 0; i < values.Count; i++)
            {
                switch (values[i])
                {
                    case CssTokenValue token:
                        Write(token.Token);
                        break;
                    case CssFunction function:
                        Write(new CssToken(CssTokenType.Function, function.Name));
                        Append(function.Values);
                        Write(new CssToken(CssTokenType.RightParen));
                        break;
                    case CssSimpleBlock block:
                        var end = block.StartToken switch
                        {
                            CssTokenType.LeftParen => CssTokenType.RightParen,
                            CssTokenType.LeftSquare => CssTokenType.RightSquare,
                            _ => CssTokenType.RightBrace,
                        };
                        Write(new CssToken(block.StartToken));
                        Append(block.Values);
                        Write(new CssToken(end));
                        break;
                }
            }
        }

        private void Write(in CssToken token)
        {
            if (comments)
            {
                if (token.Type == CssTokenType.Whitespace)
                {
                    if (_previous.HasValue)
                    {
                        Text.Append(token.Value.Length > 0 ? token.Value : " ");
                        _previous = null;
                    }

                    return;
                }

                if (_previous is { } last && SubstitutionText.NeedsComment(last, token))
                {
                    Text.Append("/**/");
                }

                _previous = token;
            }

            // CSS Syntax represents an unquoted url() as one URL token.
            // Keep that form in reconstructed custom properties whenever
            // the decoded token remains valid without quoting.
            if (comments && token.Type == CssTokenType.Url && UnquotedUrl(token.Value))
            {
                Text.Append("url(").Append(token.Value).Append(')');
                return;
            }
            CssValueSerializer.AppendToken(Text, token, custom: true);
        }

        private static bool UnquotedUrl(string text)
        {
            foreach (var c in text)
            {
                if (c is <= ' ' or '\u007f' or '\\' or '\'' or '"' or '(' or ')')
                {
                    return false;
                }
            }
            return true;
        }
    }

    private static string SerializeCompound(CssValue value)
    {
        var builder = new StringBuilder();
        AppendValue(builder, value);
        return builder.ToString();
    }

    private static void AppendValue(StringBuilder builder, CssValue value)
    {
        switch (value)
        {
            case CssValueList list:
                var start = builder.Length;
                for (var i = 0; i < list.Values.Count; i++)
                {
                    var item = list.Values[i];
                    // A top-level comma is stored as an empty keyword.
                    if (item is CssKeyword { Name: "" })
                    {
                        builder.Append(',');
                        continue;
                    }
                    if (builder.Length > start)
                    {
                        builder.Append(' ');
                    }
                    AppendValue(builder, item);
                }
                break;
            case CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) } group:
                CssValueSerializer.AppendSquareBlock(builder, group.Arguments, AppendValue);
                break;
            case CssFunctionValue { Name: "type", Arguments: [CssString mime] }:
                builder.Append("type(").Append(Selectors.SelectorSerializer.SerializeString(mime.Value)).Append(')');
                break;
            case CssFunctionValue function:
                builder.Append(function.Name).Append('(');
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(", ");
                    }
                    AppendValue(builder, function.Arguments[i]);
                }
                builder.Append(')');
                break;
            case CssVarReference variable:
                builder.Append("var(").Append(variable.Name);
                if (variable.Fallback is { } fallback)
                {
                    AppendValue(builder.Append(", "), fallback);
                }
                builder.Append(')');
                break;
            case CssNumber number:
                builder.Append(CultureInfo.InvariantCulture, $"{number.Value}");
                break;
            case CssLength length:
                builder.Append(CultureInfo.InvariantCulture, $"{length.Value}{length.Unit.ToCssText()}");
                break;
            case CssPercentage percentage:
                builder.Append(CultureInfo.InvariantCulture, $"{percentage.Value}%");
                break;
            case CssDimension dimension:
                builder.Append(CultureInfo.InvariantCulture, $"{dimension.Value}{dimension.Unit}");
                break;
            case CssResolution resolution:
                CssValueSerializer.AppendNumber(builder, Math.Round(resolution.InDppx, 6));
                builder.Append("dppx");
                break;
            case CssUrl url:
                Selectors.SelectorSerializer.AppendString(builder.Append("url("), url.Value);
                builder.Append(')');
                break;
            default:
                builder.Append(ToCssText(value));
                break;
        }
    }

    // CSS Backgrounds 3 6.1: each layer serializes as its color, its four
    // lengths and then inset. A value that is not a shadow list keeps its text.
    private static string ResolvedBoxShadow(CssValue value, CssValue color)
    {
        var shadow = CssBoxShadowParser.Parse(value);
        if (shadow.IsNone)
        {
            return ToCssText(value);
        }

        var text = new StringBuilder();
        foreach (var layer in shadow.Layers)
        {
            if (text.Length > 0)
            {
                text.Append(", ");
            }

            text.Append(ToCssText((CssValue?)layer.Color ?? color))
                .Append(' ').Append(layer.OffsetX)
                .Append(' ').Append(layer.OffsetY)
                .Append(' ').Append(layer.Blur)
                .Append(' ').Append(layer.Spread);
            if (layer.Inset)
            {
                text.Append(" inset");
            }
        }

        return text.ToString();
    }

    // value with every system color keyword in it replaced by its color; value itself when it holds none.
    private static CssValue WithSystemColors(CssValue value)
    {
        switch (value)
        {
            case CssKeyword { Name: var name } when SystemColors.TryGet(name, out var system):
                return system;
            case CssValueList list:
                CssValue[]? items = null;
                for (var i = 0; i < list.Values.Count; i++)
                {
                    if (WithSystemColors(list.Values[i]) is var item && !ReferenceEquals(item, list.Values[i]))
                    {
                        items ??= [.. list.Values];
                        items[i] = item;
                    }
                }

                return items is null ? value : new CssValueList(items);
            default:
                return value;
        }
    }

    // value with every currentcolor in it replaced by color; value itself when it holds none.
    private static CssValue WithCurrentColor(CssValue value, CssValue color)
    {
        switch (value)
        {
            case CssKeyword { Name: var name } when name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase):
                return color;
            case CssColorExpression colorExpression when color is CssColor current:
                return colorExpression.Compute(currentColor: current);
            case CssFunctionValue { Name: "image" or "cross-fade" or "image-set" or "-webkit-image-set"
                or "linear-gradient" or "radial-gradient" or "conic-gradient"
                or "repeating-linear-gradient" or "repeating-radial-gradient" or "repeating-conic-gradient" } image:
                CssValue[]? arguments = null;
                for (var i = 0; i < image.Arguments.Count; i++)
                {
                    var original = image.Arguments[i];
                    var resolved = WithCurrentColor(original, color);
                    if (!ReferenceEquals(original, resolved))
                    {
                        arguments ??= [.. image.Arguments];
                        arguments[i] = resolved;
                    }
                }
                return arguments is null ? value : new CssFunctionValue(image.Name, arguments);
            case CssValueList list:
                CssValue[]? items = null;
                for (var i = 0; i < list.Values.Count; i++)
                {
                    if (WithCurrentColor(list.Values[i], color) is var item && !ReferenceEquals(item, list.Values[i]))
                    {
                        items ??= [.. list.Values];
                        items[i] = item;
                    }
                }

                return items is null ? value : new CssValueList(items);
            case CssTextShadow shadow when color is CssColor used:
                return shadow.WithCurrentColor(used);
            default:
                return value;
        }
    }

    // Preserve the three-length serialization when spread is zero.
    private string FilterText(CssValue filter)
    {
        var text = new StringBuilder();
        var functions = filter is CssValueList list ? list.Values : [filter];
        foreach (var fn in functions)
        {
            if (text.Length > 0)
            {
                text.Append(' ');
            }
            if (fn is CssFunctionValue { Name: "drop-shadow", Arguments: [var value] }
                && CssBoxShadowParser.Parse(value).Layers is [var shadow])
            {
                text.Append("drop-shadow(").Append(shadow.Color ?? GetColor(PropertyId.Color))
                    .Append(' ').Append(shadow.OffsetX).Append(' ').Append(shadow.OffsetY)
                    .Append(' ').Append(shadow.Blur).Append(')');
            }
            else
            {
                AppendValue(text, fn);
            }
        }
        return text.ToString();
    }

    private static string TextShadowToCssText(CssTextShadow shadow)
    {
        if (shadow.Layers.Count == 0)
        {
            return "none";
        }
        var text = new StringBuilder();
        foreach (var layer in shadow.Layers)
        {
            if (text.Length > 0)
            {
                text.Append(", ");
            }
            text.Append(layer.Color?.ToString() ?? "currentcolor")
                .Append(CultureInfo.InvariantCulture, $" {layer.OffsetX}px {layer.OffsetY}px {layer.Blur}px");
            if (layer.Spread != 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" {layer.Spread}px");
            }
            if (layer.Inset)
            {
                text.Append(" inset");
            }
        }
        return text.ToString();
    }

    public static string ToCssText(CssValue value)
        => value switch
        {
            CssTextShadow shadow => TextShadowToCssText(shadow),
            CssLineClamp lineClamp => lineClamp.Serialize(includeLegacy: false),
            CssKeyword keyword => keyword.Name,
            CssNumber number => number.Value.ToString(CultureInfo.InvariantCulture),
            CssPercentage percentage => percentage.ToString(),
            CssLength length => length.ToString(),
            // CSS Values §10.13 sorts percentages before dimensions.
            CssCalc sum when sum.TryLengthPercentage(out var parts) => parts.Px == 0
                ? CssNumber.WithUnit(parts.Percent, "%")
                : string.Create(CultureInfo.InvariantCulture,
                    $"calc({parts.Percent}% {(parts.Px < 0 ? "-" : "+")} {Math.Abs(parts.Px)}px)"),
            CssDimension dimension => CssNumber.WithUnit(dimension.Value, dimension.Unit),
            CssColor color => color.ToString(),
            CssCalculatedColor calculated => ColorFunctionSerializer.Serialize(calculated.Color),
            CssRelativeColor relative => ColorFunctionSerializer.Serialize(relative, computed: true),
            CssColorMix mix => ColorFunctionSerializer.Serialize(mix, computed: true),
            CssColorLayers or CssContrastColor => ColorFunctionSerializer.SerializeComposition((CssColorExpression)value, computed: true),
            CssString text => text.Value,
            CssUrl url => $"url({Selectors.SelectorSerializer.SerializeString(url.Value)})",
            CssValueList or CssFunctionValue => SerializeCompound(value),
            CssVarReference variable => variable.Fallback is null ? $"var({variable.Name})" : SerializeCompound(variable),
            CssPendingSubstitution pending => SerializeComponents(pending.Values, comments: false),
            CssCustomPropertyValue custom => custom.Text,
            PropertiesValues.RegisteredPropertyValue registered => registered.Text,
            _ => value.ToString() ?? string.Empty,
        };
}
