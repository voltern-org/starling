using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.Fonts;
using SixLabors.Fonts.Tables.AdvancedTypographic;
using Starling.Css.FontFace;
using Starling.Layout.Text;

namespace Starling.Paint;

/// <summary>
/// Text options and font fallback shared by the ImageSharp backend, the text
/// measurer and the canvas rasterizer. <see cref="FontSelector"/> chooses
/// the font; this class supplies the per-code-point fallback that goes with
/// it, so measurement and paint draw missing glyphs from the same faces.
/// </summary>
internal static class ImageSharpFontLookup
{
    // The selector caches each font by request and size. Retain its shaping
    // options for the same lifetime, including when paint reshapes a slice.
    private sealed record Shaping(IFontFallbackResolver Fallback, Tag[]? Features, Tag[]? SpacedFeatures, CultureInfo? Language,
        bool ExplicitForms, bool DisableKerning, FontFaceMetrics? Metrics, FontSelector.FontRuns? Runs, float RequestedSize);
    private static readonly ConditionalWeakTable<Font, Shaping> s_shaping = new();

    // The engine also runs with invariant globalization. Only language
    // identifiers are needed to select an OpenType language system.
    private sealed class ShapingCulture(FontLanguage language) : CultureInfo(string.Empty)
    {
        public override string Name => language.Name;
        public override string ThreeLetterISOLanguageName => language.IsoCode;
        public override string TwoLetterISOLanguageName =>
            language.Name.StartsWith("zh-", StringComparison.Ordinal) ? "zh" : language.Name;
    }

    private static readonly ConditionalWeakTable<Font, StrongBox<float>> s_syntheticBold = new();

    /// <summary>
    /// Options for a run drawn with its alphabetic baseline at the origin.
    /// The default origin is the top of a line box one em tall, which puts
    /// the baseline above the one layout computes from the font's ascent.
    /// Code points <paramref name="font"/> lacks come from the later faces of
    /// its family list, then from an installed font chosen per code point by
    /// <see cref="SystemFallback"/>.
    /// </summary>
    public static TextOptions BaselineTextOptions(Font font, bool disableKerning = false, bool suppressOptionalLigatures = false,
        string? text = null)
    {
        s_shaping.TryGetValue(font, out var shaping);
        var options = new TextOptions(font)
        {
            TextBaseline = TextBaseline.Alphabetic,
            FontFallbackResolver = shaping?.Fallback ?? SystemFallback,
            Culture = shaping?.Language,
            Tracking = SyntheticBoldTracking(font),
        };
        if ((suppressOptionalLigatures ? shaping?.SpacedFeatures : shaping?.Features) is { } features)
        {
            options.FeatureTags = features;
        }
        // The shaper disables automatic liga, clig and calt for tracked
        // text. A nonzero subpixel value selects that path without changing
        // any representable glyph advance. Explicit tags still apply.
        if ((suppressOptionalLigatures || shaping is { ExplicitForms: true }) && options.Tracking == 0)
        {
            options.Tracking = float.Epsilon;
        }
        if (disableKerning || shaping is { DisableKerning: true })
        {
            options.KerningMode = KerningMode.None;
        }
        if (text is { Length: > 0 } && shaping?.Runs is { } runs)
        {
            runs.Apply(options, text, suppressOptionalLigatures);
        }
        return options;
    }

    internal static TextRun Run(Font font, int start, int end, bool spaced)
    {
        s_shaping.TryGetValue(font, out var shaping);
        return new TextRun
        {
            Start = start,
            End = end,
            Font = font,
            Culture = shaping?.Language,
            FeatureTags = (spaced ? shaping?.SpacedFeatures : shaping?.Features) ?? [],
        };
    }

    /// <summary>The extra advance per glyph, in em, that synthetic bold adds
    /// to <paramref name="font"/>; zero when the font is not emboldened.</summary>
    public static float SyntheticBoldTracking(Font font) =>
        s_syntheticBold.TryGetValue(font, out var tracking) ? tracking.Value : 0f;

    internal static void SetSyntheticBoldTracking(Font font, float em) => s_syntheticBold.AddOrUpdate(font, new StrongBox<float>(em));

    /// <summary>The fallback for code points <paramref name="font"/> lacks.</summary>
    public static IFontFallbackResolver? FallbackFor(Font font) =>
        s_shaping.TryGetValue(font, out var shaping) ? shaping.Fallback : SystemFallback;

    internal static FontFaceMetrics? MetricsFor(Font font) => s_shaping.TryGetValue(font, out var shaping) ? shaping.Metrics : null;

    // Layout and paint use the size before the selected face's size-adjust.
    internal static float RequestedSize(Font font) => s_shaping.TryGetValue(font, out var shaping) ? shaping.RequestedSize : font.Size;

    internal static void SetShaping(Font font, FontSpec spec, IFontFallbackResolver fallback, FontFaceMetrics? metrics = null,
        FontSelector.FontRuns? runs = null, float? requestedSize = null)
    {
        var explicitForms = false;
        List<Tag>? features = null;
        Tag[]? spacedFeatures = null;
        if (!spec.Features.IsEmpty)
        {
            var defaults = new List<Tag>(3)
            {
                KnownFeatureTags.ContextualAlternates, KnownFeatureTags.ContextualLigatures, KnownFeatureTags.Ligatures,
            };
            foreach (var feature in spec.Features)
            {
                Tag tag = feature.Tag;
                if (defaults.Remove(tag) && !feature.Enabled)
                {
                    explicitForms = true;
                }
                if (feature.Enabled && tag != KnownFeatureTags.Kerning)
                {
                    (features ??= []).Add(tag);
                }
            }

            // Tracking and inter-character justification retain explicit
            // feature requests, including ligatures requested by the author.
            spacedFeatures = features?.ToArray();
            if (explicitForms && defaults.Count > 0)
            {
                (features ??= []).AddRange(defaults);
            }
        }

        CultureInfo? language = null;
        if (spec.LanguageOverride is { } culture)
        {
            language = culture.Name.Length == 0 ? CultureInfo.InvariantCulture : new ShapingCulture(culture);
        }

        var unspacedFeatures = explicitForms ? features?.ToArray() : spacedFeatures;
        s_shaping.AddOrUpdate(font, new Shaping(fallback, unspacedFeatures, spacedFeatures, language, explicitForms,
            spec.DisableKerning, metrics, runs, requestedSize ?? font.Size));
    }

    /// <summary>
    /// Per-code-point fallback to an installed font, or <c>null</c> when the
    /// host has no font service.
    /// </summary>
    public static IFontFallbackResolver? SystemFallback => s_systemFallback.Value;

    private static readonly Lazy<SystemFontFallback?> s_systemFallback = new(CreateSystemFallback);

    private static SystemFontFallback? CreateSystemFallback()
    {
        try
        {
            if (OperatingSystem.IsAndroid())
            {
                // The font package has no Android font matcher. Search the fonts in /system/fonts instead.
                return new SystemFontFallback(null, [.. SystemFonts.Families]);
            }

            if (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
            {
                return new SystemFontFallback(null, UIKitFonts.LoadFallbackFamilies());
            }

            return new SystemFontFallback(SystemFonts.FallbackResolver, [.. SystemFonts.Families]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Without a platform font service, missing glyphs keep the
            // missing-glyph outline.
            ImageSharpFontLookupLog.SystemFallbackUnavailable(
                NullLoggerFactory.Instance.CreateLogger(typeof(ImageSharpFontLookup)), ex);
            return null;
        }
    }

    /// <summary>
    /// The installed families a CSS generic family stands for, in order of
    /// preference; empty for a name that is not a generic family. macOS names
    /// come first because osx-arm64 is the only shipped RID today.
    /// </summary>
    public static string[] ExpandGeneric(string family)
        => s_genericExpansions.TryGetValue(family, out var expansion) ? expansion : [];

    // Keyed OrdinalIgnoreCase so the resolve path never lowercases candidates.
    private static readonly FrozenDictionary<string, string[]> s_genericExpansions = BuildGenericExpansions();

    private static FrozenDictionary<string, string[]> BuildGenericExpansions()
    {
        string[] systemUi = ["-apple-system", "system-ui", "SF Pro Text", "Helvetica Neue", "Segoe UI", "Roboto"];
        return new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["serif"] = ["Times New Roman", "Times", "Georgia", "Liberation Serif", "DejaVu Serif", "Noto Serif"],
            ["sans-serif"] = ["Helvetica Neue", "Helvetica", "Arial", "Inter", "Liberation Sans", "DejaVu Sans", "Segoe UI", "Noto Sans", "Verdana"],
            ["monospace"] = ["Menlo", "Monaco", "SF Mono", "Courier New", "Courier", "Liberation Mono", "DejaVu Sans Mono", "Consolas", "Noto Sans Mono"],
            ["cursive"] = ["Snell Roundhand", "Apple Chancery", "Comic Sans MS", "Brush Script MT"],
            ["fantasy"] = ["Papyrus", "Impact", "Herculanum"],
            ["system-ui"] = systemUi,
            ["ui-sans-serif"] = systemUi,
            ["ui-serif"] = ["-apple-system", "Times New Roman", "Times"],
            ["ui-monospace"] = ["Menlo", "SF Mono", "Consolas"],
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}

internal static partial class ImageSharpFontLookupLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "system font fallback unavailable; missing glyphs will draw as boxes")]
    public static partial void SystemFallbackUnavailable(ILogger logger, Exception ex);
}
