// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using Starling.Common.Text;
using Starling.Css.Values;
using Starling.Layout.Text;

namespace Starling.Paint;

/// <summary>
/// Font metrics from the fonts layout measures text with, so a <c>ch</c>
/// length is the advance of "0", an <c>ex</c> the x-height of the used
/// font, and <c>line-height: normal</c> the height layout gives a line
/// (CSS Values 4 §6.1.1). ImageSharp also supplies cap height and ideographic advances.
/// </summary>
internal sealed class MeasuredFontMetricsProvider(ITextMeasurer measurer) : IFontStackMetricsProvider
{
    private static readonly HeuristicFontMetricsProvider s_heuristic = new();

    private readonly record struct Request(CssValue Families, double SizePx, FontSelection Selection,
        double? OpticalSizePx, CssValue? Variations);

    private readonly ConcurrentDictionary<Request, Lazy<FontMetrics>> _cache = new();

    public FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        => ResolveDeferred(fontFamily, fontSizePx, selection, opticalSizePx).Value;

    public Lazy<FontMetrics> ResolveDeferred(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        => Deferred(new Request(new CssString(fontFamily), fontSizePx, selection, opticalSizePx, null));

    public Lazy<FontMetrics> ResolveDeferred(CssValue fontFamily, double fontSizePx, FontSelection selection,
        bool opticalSizing, CssValue variationSettings)
        => Deferred(new Request(fontFamily, fontSizePx, selection, opticalSizing ? fontSizePx : null, variationSettings));

    private Lazy<FontMetrics> Deferred(Request request)
        => _cache.GetOrAdd(request, static (key, provider) => new Lazy<FontMetrics>(() => provider.Measure(key)), this);

    private FontMetrics Measure(Request key)
    {
        // Built as FontSpec.FromStyle builds it, so the '0' is measured with
        // the face instance the text uses.
        var automatic = false;
        FontVariation[] variations = key.Variations is { } settings
            ? FontSpec.ExtractVariations(settings, key.OpticalSizePx, out automatic)
            : key.OpticalSizePx is { } opsz ? [new FontVariation("opsz", (float)opsz)] : [];
        var spec = new FontSpec(FontSpec.ExtractFamilies(key.Families), key.Selection, variations) { AutomaticOpticalSize = automatic };
        var metrics = s_heuristic.Resolve(spec.Families[0], key.SizePx, key.Selection, key.OpticalSizePx);
        if (measurer is ImageSharpTextMeasurer image)
        {
            var (cap, width, height) = image.FontUnitMetrics(key.SizePx, spec);
            metrics = metrics with { CapHeightPx = cap, IcAdvancePx = width, IcHeightPx = height };
        }
        return metrics with
        {
            ZeroAdvancePx = measurer.MeasureWidth("0", key.SizePx, spec),
            XHeightPx = measurer.XHeight(key.SizePx, spec),
            NormalLineHeightPx = measurer.NormalLineHeight(key.SizePx, spec),
        };
    }
}
