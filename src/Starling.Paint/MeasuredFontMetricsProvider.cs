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
/// (CSS Values 4 §6.1.1). The other metrics keep the <see cref="HeuristicFontMetricsProvider"/> ratios.
/// </summary>
internal sealed class MeasuredFontMetricsProvider(ITextMeasurer measurer) : IDeferredFontMetricsProvider
{
    private static readonly HeuristicFontMetricsProvider s_heuristic = new();

    private readonly ConcurrentDictionary<(string Family, double SizePx, FontSelection Selection, double? OpticalSizePx), Lazy<FontMetrics>> _cache = new();

    public FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        => ResolveDeferred(fontFamily, fontSizePx, selection, opticalSizePx).Value;

    public Lazy<FontMetrics> ResolveDeferred(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        => _cache.GetOrAdd((fontFamily, fontSizePx, selection, opticalSizePx),
            static (key, provider) => new Lazy<FontMetrics>(() => provider.Measure(key)), this);

    private FontMetrics Measure((string Family, double SizePx, FontSelection Selection, double? OpticalSizePx) key)
    {
        // Built as FontSpec.FromStyle builds it, so the '0' is measured with
        // the face instance the text uses.
        FontVariation[] variations = key.OpticalSizePx is { } opsz ? [new FontVariation("opsz", (float)opsz)] : [];
        var spec = new FontSpec([key.Family], key.Selection, variations);
        return s_heuristic.Resolve(key.Family, key.SizePx, key.Selection, key.OpticalSizePx) with
        {
            ZeroAdvancePx = measurer.MeasureWidth("0", key.SizePx, spec),
            XHeightPx = measurer.XHeight(key.SizePx, spec),
            NormalLineHeightPx = measurer.NormalLineHeight(key.SizePx, spec),
        };
    }
}
