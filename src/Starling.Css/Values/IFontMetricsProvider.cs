using Starling.Common.Text;

namespace Starling.Css.Values;

/// <summary>
/// Resolved per-font glyph metrics that <see cref="CssResolutionContext"/>
/// needs to compute <c>ex</c>, <c>cap</c>, <c>ch</c>, and <c>ic</c> units,
/// and the height of <c>line-height: normal</c> for <c>lh</c> and <c>rlh</c>.
/// All values are in CSS pixels.
/// </summary>
public sealed record FontMetrics(
    double XHeightPx,
    double CapHeightPx,
    double ZeroAdvancePx,
    double IcAdvancePx,
    double NormalLineHeightPx)
{
    /// <summary>The vertical advance of U+6C34 for font-size-adjust: ic-height.</summary>
    public double IcHeightPx { get; init; } = IcAdvancePx;
}

/// <summary>
/// Provides glyph metrics for the cascaded font specification. It takes only
/// CSS-level values, so this module stays free of font and shaping engine
/// dependencies, which live above Starling.Css in the module graph.
/// </summary>
public interface IFontMetricsProvider
{
    /// <summary>Metrics of the font the text uses. <paramref name="opticalSizePx"/>
    /// is the <c>opsz</c> axis value (CSS Fonts 4 §7.9), or null when no
    /// optical size is set.</summary>
    FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx);
}

/// <summary>Supplies metrics for the current font set that can be measured when a length first needs them.</summary>
public interface IDeferredFontMetricsProvider : IFontMetricsProvider
{
    /// <summary>The metrics must still describe this font selection if the active font set later changes.</summary>
    Lazy<FontMetrics> ResolveDeferred(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx);
}

/// <summary>Measures the first available face from the CSS family list.
/// Providers that accept one family continue to receive the first name.</summary>
public interface IFontStackMetricsProvider : IDeferredFontMetricsProvider
{
    /// <summary>Use the supplied font-family and font-variation-settings values.
    /// Automatic optical sizing applies only in the absence of an explicit axis.</summary>
    Lazy<FontMetrics> ResolveDeferred(CssValue fontFamily, double fontSizePx, FontSelection selection,
        bool opticalSizing, CssValue variationSettings);
}

/// <summary>
/// Default <see cref="IFontMetricsProvider"/>. Derives metrics from the font
/// size using stable empirical ratios:
/// <list type="bullet">
/// <item>x-height ≈ 0.50 × font-size</item>
/// <item>cap-height ≈ 0.70 × font-size</item>
/// <item>'0' advance ≈ 0.50 × font-size (an English proportional approximation)</item>
/// <item>ideographic advance ≈ 1.00 × font-size</item>
/// <item>normal line height ≈ 1.20 × font-size</item>
/// </list>
/// These are close enough for layout to round-trip; a real shaping-aware
/// measurer can replace the provider on the engine for higher fidelity.
/// </summary>
public sealed class HeuristicFontMetricsProvider : IFontMetricsProvider
{
    public FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        => new(
            XHeightPx: fontSizePx * 0.5,
            CapHeightPx: fontSizePx * 0.7,
            ZeroAdvancePx: fontSizePx * 0.5,
            IcAdvancePx: fontSizePx,
            NormalLineHeightPx: fontSizePx * 1.2);
}
