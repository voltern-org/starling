using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.Fonts;

namespace Starling.Paint;

/// <summary>
/// Text options and font fallback shared by the ImageSharp backend, the text
/// measurer and the canvas rasterizer. <see cref="FontSelector"/> chooses
/// the font; this class supplies the per-code-point fallback that goes with
/// it, so measurement and paint draw missing glyphs from the same faces.
/// </summary>
internal static class ImageSharpFontLookup
{
    // The fallback chain of each font FontSelector created. A font lives in
    // the selector's cache, so the entry lives as long as the font is used.
    private static readonly ConditionalWeakTable<Font, IFontFallbackResolver> s_fallbacks = new();

    private static readonly ConditionalWeakTable<Font, StrongBox<float>> s_syntheticBold = new();

    /// <summary>
    /// Options for a run drawn with its alphabetic baseline at the origin.
    /// The default origin is the top of a line box one em tall, which puts
    /// the baseline above the one layout computes from the font's ascent.
    /// Code points <paramref name="font"/> lacks come from the later faces of
    /// its family list, then from an installed font chosen per code point by
    /// <see cref="SystemFallback"/>.
    /// </summary>
    public static TextOptions BaselineTextOptions(Font font, bool disableKerning = false)
    {
        var options = new TextOptions(font)
        {
            TextBaseline = TextBaseline.Alphabetic,
            FontFallbackResolver = FallbackFor(font),
            Tracking = SyntheticBoldTracking(font),
        };
        if (disableKerning)
        {
            options.KerningMode = KerningMode.None;
        }
        return options;
    }

    /// <summary>The extra advance per glyph, in em, that synthetic bold adds
    /// to <paramref name="font"/>; zero when the font is not emboldened.</summary>
    public static float SyntheticBoldTracking(Font font) =>
        s_syntheticBold.TryGetValue(font, out var tracking) ? tracking.Value : 0f;

    internal static void SetSyntheticBoldTracking(Font font, float em) => s_syntheticBold.AddOrUpdate(font, new StrongBox<float>(em));

    /// <summary>The fallback for code points <paramref name="font"/> lacks.</summary>
    public static IFontFallbackResolver? FallbackFor(Font font) =>
        s_fallbacks.TryGetValue(font, out var fallback) ? fallback : SystemFallback;

    /// <summary>Records the fallback chain <see cref="FontSelector"/> built
    /// for <paramref name="font"/>.</summary>
    internal static void SetFallback(Font font, IFontFallbackResolver fallback) => s_fallbacks.AddOrUpdate(font, fallback);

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
