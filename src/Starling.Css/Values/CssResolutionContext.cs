namespace Starling.Css.Values;

// A single snapshot is shared by descendants. Keep deferred measurements
// lazy until a property actually uses one of the root's glyph metrics.
internal sealed record RootFontMetrics(FontMetricLength XHeight, FontMetricLength ZeroAdvance,
    FontMetricLength CapHeight, FontMetricLength IcAdvance)
{
    internal RootFontMetrics(CssResolutionContext context)
        : this(context.XHeight, context.ZeroAdvance, context.CapHeight, context.IcAdvance) { }
}

/// <summary>
/// Inputs needed to resolve relative units (em/rem/lh/rlh/vh/vw/sv*/lv*/dv*/cq*)
/// and percentages to absolute pixel lengths per CSS Values 4 §6 and §10.
/// Supplied by the style engine at used-value time.
/// </summary>
public sealed record CssResolutionContext(
    double FontSizePx,
    double RootFontSizePx,
    double LineHeightPx,
    double RootLineHeightPx,
    double XHeightPx,
    double CapHeightPx,
    double ZeroAdvancePx,
    double IcAdvancePx,
    double ViewportWidthPx,
    double ViewportHeightPx,
    double SmallViewportWidthPx,
    double SmallViewportHeightPx,
    double LargeViewportWidthPx,
    double LargeViewportHeightPx,
    double DynamicViewportWidthPx,
    double DynamicViewportHeightPx,
    double ContainerWidthPx,
    double ContainerHeightPx,
    double PercentageBasisPx,
    WritingMode WritingMode = WritingMode.HorizontalTb)
{
    internal double? SizePx { get; init; }

    // A color channel or standalone <percentage> has no layout basis.
    // A <length-percentage> still needs one, even for two percent bounds.
    internal bool NumericPercentages { get; init; }
    internal CssResolutionContext WithNumericPercentages()
        => NumericPercentages && !HasPercentageBasis ? this
            : this with { NumericPercentages = true, PercentageBasisPx = double.NaN };
    internal bool DarkColorScheme { get; init; }
    internal bool PagePrefersDark { get; init; }
    internal double FontSizeScale { get; init; } = 1;
    internal FontMetrics? UnadjustedMetrics { get; init; }
    internal double MetricSizePx { get; init; }
    internal double FontSizeForAdjustment => MetricSizePx > 0 ? MetricSizePx : FontSizePx;

    internal FontMetrics FontMetricsForAdjustment => UnadjustedMetrics ?? XHeight.DeferredMetrics
        ?? new FontMetrics(XHeightPx, CapHeightPx, ZeroAdvancePx, IcAdvancePx, LineHeightPx);

    internal FontMetricLength LineHeight { get; init; } = new(LineHeightPx);
    public double LineHeightPx { get => LineHeight.Value; init => LineHeight = new(value); }

    internal RootFontMetrics? RootMetrics { get; init; }

    internal FontMetricLength RootLineHeight { get; init; } = new(RootLineHeightPx);
    public double RootLineHeightPx { get => RootLineHeight.Value; init => RootLineHeight = new(value); }

    internal FontMetricLength XHeight { get; init; } = new(XHeightPx);
    public double XHeightPx { get => XHeight.Value; init => XHeight = new(value); }

    internal FontMetricLength CapHeight { get; init; } = new(CapHeightPx);
    public double CapHeightPx { get => CapHeight.Value; init => CapHeight = new(value); }

    internal FontMetricLength ZeroAdvance { get; init; } = new(ZeroAdvancePx);
    public double ZeroAdvancePx { get => ZeroAdvance.Value; init => ZeroAdvance = new(value); }

    internal FontMetricLength IcAdvance { get; init; } = new(IcAdvancePx);
    public double IcAdvancePx { get => IcAdvance.Value; init => IcAdvance = new(value); }

    /// <summary>Default desktop-ish context for tests and headless rendering.
    /// <see cref="PercentageBasisPx"/> defaults to <see cref="double.NaN"/>, which
    /// tells the resolver to keep percentages symbolic (they get resolved at
    /// used-value time when a containing-block basis is known).</summary>
    public static CssResolutionContext Default { get; } = new(
        FontSizePx: 16,
        RootFontSizePx: 16,
        LineHeightPx: 19.2,
        RootLineHeightPx: 19.2,
        XHeightPx: 8,
        CapHeightPx: 11,
        ZeroAdvancePx: 8,
        IcAdvancePx: 16,
        ViewportWidthPx: 1024,
        ViewportHeightPx: 768,
        SmallViewportWidthPx: 1024,
        SmallViewportHeightPx: 768,
        LargeViewportWidthPx: 1024,
        LargeViewportHeightPx: 768,
        DynamicViewportWidthPx: 1024,
        DynamicViewportHeightPx: 768,
        ContainerWidthPx: 1024,
        ContainerHeightPx: 768,
        PercentageBasisPx: double.NaN);

    public bool HasPercentageBasis => !double.IsNaN(PercentageBasisPx);

    // CSS Values 4 §6.1.2. Descendant writing modes can change the axes
    // for container units, but vi and vb stay tied to the root.
    internal bool? RootIsHorizontal { get; init; }
    internal bool HorizontalViewport => RootIsHorizontal ?? WritingMode.IsHorizontal();

    public double ViewportInlinePx => HorizontalViewport ? ViewportWidthPx : ViewportHeightPx;

    public double ViewportBlockPx => HorizontalViewport ? ViewportHeightPx : ViewportWidthPx;

    public double ContainerInlinePx => WritingMode.IsHorizontal() ? ContainerWidthPx : ContainerHeightPx;

    public double ContainerBlockPx => WritingMode.IsHorizontal() ? ContainerHeightPx : ContainerWidthPx;
}

// Carries a fixed length or a specific metric from the font set that computed the style.
// Relative units read the value; inheriting a line height only copies it.
internal readonly struct FontMetricLength : IEquatable<FontMetricLength>
{
    private readonly double _pixels;
    private readonly Lazy<FontMetrics>? _metrics;
    private readonly CssLengthUnit _unit;

    public FontMetricLength(double pixels) => _pixels = pixels;

    public FontMetricLength(FontMetrics? measured, Lazy<FontMetrics>? deferred, CssLengthUnit unit)
    {
        _metrics = deferred;
        _unit = unit;
        _pixels = measured is null ? 0 : Read(measured, unit);
    }

    public double Value => _metrics is null ? _pixels : Read(_metrics.Value, _unit);
    internal FontMetrics? DeferredMetrics => _metrics?.Value;

    private static double Read(FontMetrics metrics, CssLengthUnit unit) => unit switch
    {
        CssLengthUnit.Ex => metrics.XHeightPx,
        CssLengthUnit.Cap => metrics.CapHeightPx,
        CssLengthUnit.Ch => metrics.ZeroAdvancePx,
        CssLengthUnit.Ic => metrics.IcAdvancePx,
        CssLengthUnit.Lh => metrics.NormalLineHeightPx,
        _ => throw new InvalidOperationException(),
    };

    public bool Equals(FontMetricLength other)
        => (_metrics is not null && ReferenceEquals(_metrics, other._metrics) && _unit == other._unit)
            || Value.Equals(other.Value);

    public override bool Equals(object? obj) => obj is FontMetricLength other && Equals(other);
    public override int GetHashCode() => Value.GetHashCode();
}

public enum WritingMode
{
    HorizontalTb,
    VerticalRl,
    VerticalLr,
    SidewaysRl,
    SidewaysLr,
}

public static class WritingModeExtensions
{
    public static bool IsHorizontal(this WritingMode wm)
        => wm is WritingMode.HorizontalTb;
}
