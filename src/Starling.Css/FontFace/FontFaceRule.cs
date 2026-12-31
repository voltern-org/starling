using Starling.Css.FontLoading;
using Starling.Css.Values;

namespace Starling.Css.FontFace;

/// <summary>
/// A parsed <c>@font-face</c> at-rule. The font-face fetcher resolves each
/// <see cref="Sources"/> entry — <see cref="LocalFontSource"/> via the system
/// font manager, <see cref="UrlFontSource"/> via the document loader — and
/// registers the first source that loads under <see cref="FamilyName"/>.
/// <para>
/// <see cref="UnicodeRange"/> restricts the codepoints the face applies to;
/// it's how sites split a single web font into Latin / Cyrillic / CJK
/// subsets (e.g. Google Fonts ships separate <c>@font-face</c> rules per
/// script). When omitted (<c>null</c>) the face covers the full U+0–10FFFF
/// range.
/// </para>
/// </summary>
public sealed record FontFaceRule(
    string FamilyName,
    IReadOnlyList<FontFaceSource> Sources,
    DeclaredFontFaceTraits Declared,
    UnicodeRangeSet? UnicodeRange) : IFontFaceCandidate
{
    /// <summary>The traits the face matches with before its data loads; an
    /// <c>auto</c> axis takes the initial value of the property.</summary>
    public FontFaceTraits Traits => Declared.Resolve(FontFaceTraits.Default);

    /// <summary>The <c>font-display</c> descriptor.</summary>
    public FontDisplay Display { get; init; }

    public FontFaceSettings Settings { get; init; }
}

/// <summary>Font-face metric overrides in multiples of the effective font size.
/// A null line metric preserves the corresponding value in the font.</summary>
public sealed record FontFaceMetrics(double? Ascent, double? Descent, double? LineGap, double SizeAdjust)
{
    internal static FontFaceMetrics? Create(double? ascent, double? descent, double? gap, double? adjust)
        => ascent is null && descent is null && gap is null && adjust is null or 100
            ? null : new(ascent / 100, descent / 100, gap / 100, (adjust ?? 100) / 100);
}

/// <summary>OpenType and metric defaults for a single selected font face.</summary>
public readonly record struct FontFaceSettings
{
    // Preserve canonical strings for cheap value equality when the font
    // set changes. Only the selected face needs typed settings.
    private readonly string? _features;
    private readonly string? _variations;

    internal FontFaceSettings(string? features, string? variations, string? languageOverride, FontFaceMetrics? metrics)
    {
        _features = features is null or "normal" or "" ? null : features;
        _variations = variations is null or "normal" or "" ? null : variations;
        LanguageOverride = languageOverride;
        Metrics = metrics;
    }

    public CssValue? Features => Parse(_features);
    public CssValue? Variations => Parse(_variations);
    public string? LanguageOverride { get; }
    public FontFaceMetrics? Metrics { get; }

    public static FontFaceSettings From(FontLoading.FontFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        return new FontFaceSettings(face.FeatureSettings, face.VariationSettings, null, FontFaceMetrics.Create(
            Read(face.AscentOverride), Read(face.DescentOverride), Read(face.LineGapOverride),
            Read(face.ConnectedRule?.Style.SizeAdjust)));

        static double? Read(string? text) => text is not (null or "" or "normal")
            && FontValueReader.Create(text) is { } reader
            && FontFaceDescriptorParser.TryMetric(reader, sizeAdjust: false, out var value) ? value : null;
    }

    private static CssValue? Parse(string? value) =>
        value is not null && FontValueReader.Parse(value) is { } items ? CssValueParser.Parse(items) : null;
}

/// <summary>The <c>font-display</c> descriptor (CSS Fonts 4 §4.9).</summary>
public enum FontDisplay
{
    Auto = 0,
    Block,
    Swap,
    Fallback,
    Optional,
}

/// <summary>A single entry in a <c>@font-face src:</c> list.</summary>
public abstract record FontFaceSource;

/// <summary>
/// <c>src: local(name)</c> — refer to one installed font face by its full
/// font name or PostScript name. <see cref="Name"/> is never a generic family
/// keyword: CSS Fonts 4 §4.3.3.1 makes an unquoted generic invalid.
/// </summary>
public sealed record LocalFontSource(string Name) : FontFaceSource;

/// <summary>
/// <c>src: url("file.woff2") format(woff2) tech(variations)</c> — refer to a
/// font fetched from a URL. The fetcher skips a source whose
/// <see cref="Format"/> or <see cref="Technologies"/> the paint stack cannot
/// use, before paying for the request.
/// </summary>
public sealed record UrlFontSource(
    string Url,
    FontSourceFormat Format,
    FontSourceTechnologies Technologies) : FontFaceSource;

/// <summary>
/// The container format named by <c>format()</c> (CSS Fonts 4 §4.3.1,
/// <c>&lt;font-format&gt;</c>).
/// </summary>
public enum FontSourceFormat
{
    /// <summary>The source has no <c>format()</c>.</summary>
    Unset = 0,
    Collection,
    EmbeddedOpenType,
    OpenType,
    Svg,
    TrueType,
    Woff,
    Woff2,
}

/// <summary>
/// The font technologies a source requires, from <c>tech()</c> or a legacy
/// <c>"*-variations"</c> format string (CSS Fonts 4 §4.3.1,
/// <c>&lt;font-tech&gt;</c>).
/// </summary>
[Flags]
public enum FontSourceTechnologies
{
    None = 0,
    FeaturesOpenType = 1 << 0,
    FeaturesAat = 1 << 1,
    FeaturesGraphite = 1 << 2,
    ColorColrV0 = 1 << 3,
    ColorColrV1 = 1 << 4,
    ColorSvg = 1 << 5,
    ColorSbix = 1 << 6,
    ColorCbdt = 1 << 7,
    Variations = 1 << 8,
    Palettes = 1 << 9,
    Incremental = 1 << 10,
}
