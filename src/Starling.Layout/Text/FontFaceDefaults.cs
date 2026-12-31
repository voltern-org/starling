// SPDX-License-Identifier: Apache-2.0
using Starling.Css.FontFace;
using Starling.Css.Values;

namespace Starling.Layout.Text;

// CSS Fonts 4 §7.2. A descriptor supplies defaults for its own face after
// font matching. Property settings have higher precedence.
internal sealed class FontFaceDefaults(FontFaceSettings settings)
{
    private readonly CssValue? _features = settings.Features;
    private readonly CssValueList? _variations = settings.Variations as CssValueList;
    private readonly FontLanguage? _language = settings.LanguageOverride is { } tag ? FontLanguage.FromTag(tag) : null;

    internal FontFaceMetrics? Metrics { get; } = settings.Metrics;

    internal FontSpec Apply(FontSpec spec)
    {
        var language = spec.LanguageOverride ?? _language;
        if (_features is null)
        {
            return language == spec.LanguageOverride ? spec : spec with { LanguageOverride = language };
        }

        var features = FontFeatures.ApplyDefaults(_features, spec.Features, out var disableKerning);
        return spec with { Features = features, DisableKerning = disableKerning, LanguageOverride = language };
    }

    internal void ApplyVariations(Dictionary<string, float> axes)
    {
        if (_variations is not null)
        {
            FontSpec.ApplyExplicitSettings(_variations.Values, axes);
        }
    }
}
