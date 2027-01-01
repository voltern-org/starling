using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Starling.Common.Text;
using Starling.Css.Cascade;
using Starling.Css.FontLoading;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Text;

/// <summary>
/// One OpenType variation-axis setting. <see cref="Tag"/> is the four-letter
/// axis identifier ("wght", "wdth", "opsz", "ital", "slnt", or any font-
/// defined custom axis), <see cref="Value"/> the numeric coordinate on that
/// axis. Sorted by tag in <see cref="FontSpec"/> so two specs reach the same
/// cache entry regardless of authored order.
/// </summary>
public readonly record struct FontVariation(string Tag, float Value);

/// <summary>The faux styles <c>font-synthesis</c> allows when the matched
/// face lacks the requested weight or slope (CSS Fonts 4 §2.8).</summary>
[Flags]
public enum FontSynthesis
{
    None = 0,
    Weight = 1,
    Style = 2,
    WeightAndStyle = Weight | Style,
}

/// <summary>
/// One font request: a prioritised family list, the requested weight,
/// width and style (<see cref="Selection"/>), and the OpenType variation-axis
/// settings the author set with <c>font-variation-settings</c> or
/// <c>font-optical-sizing</c>, and the faux styles <see cref="Synthesis"/>
/// allows. Layout and paint resolve a spec to a face with the same matcher,
/// so both see the same face for a run.
/// <para>
/// <see cref="Equals(FontSpec?)"/> compares families element-wise so two
/// instances built from the same cascade compare equal (the default record
/// <c>Equals</c> for a reference-typed list would use reference equality and
/// blow caches keyed on FontSpec).
/// </para>
/// </summary>
public sealed record FontSpec(
    IReadOnlyList<string> Families,
    FontSelection Selection,
    IReadOnlyList<FontVariation> Variations,
    FontSynthesis Synthesis = FontSynthesis.WeightAndStyle)
{
    public static readonly FontSpec Default = new(["sans-serif"], FontSelection.Default, Array.Empty<FontVariation>());

    public bool DisableKerning { get; init; }

    // A block's base direction applies even when a word begins in another
    // script. Unstyled measurement and plaintext can infer it from the run.
    internal bool? RightToLeft { get; init; }

    /// <summary>Multiply the computed font size by this factor to measure glyphs.</summary>
    public double SizeScale { get; internal init; } = 1;

    // Fallback faces use their own metric, even if the first face needs
    // no scaling to satisfy this ratio.
    internal (string Metric, double Ratio)? SizeAdjustment { get; init; }
    internal bool AutomaticOpticalSize { get; init; }

    internal ImmutableArray<FontFeature> Features { get; init; } = [];
    internal ImmutableArray<FontAlternate> NamedAlternates { get; init; } = [];
    internal FontLanguage? LanguageOverride { get; init; }

    public bool Equals(FontSpec? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Selection != other.Selection || Synthesis != other.Synthesis || DisableKerning != other.DisableKerning || SizeScale != other.SizeScale
            || RightToLeft != other.RightToLeft || LanguageOverride != other.LanguageOverride || !Features.AsSpan().SequenceEqual(other.Features.AsSpan())
            || AutomaticOpticalSize != other.AutomaticOpticalSize || SizeAdjustment != other.SizeAdjustment
            || !NamedAlternates.AsSpan().SequenceEqual(other.NamedAlternates.AsSpan()))
        {
            return false;
        }

        if (Families.Count != other.Families.Count)
        {
            return false;
        }

        for (var i = 0; i < Families.Count; i++)
        {
            if (!string.Equals(Families[i], other.Families[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        if (Variations.Count != other.Variations.Count)
        {
            return false;
        }

        for (var i = 0; i < Variations.Count; i++)
        {
            if (Variations[i] != other.Variations[i])
            {
                return false;
            }
        }
        return true;
    }

    public override int GetHashCode()
    {
        // Measurement caches hash a spec on every shaped word, so only the
        // first family is hashed; Equals still compares the whole list.
        var hash = new HashCode();
        hash.Add(Selection);
        hash.Add(Synthesis);
        hash.Add(DisableKerning);
        hash.Add(RightToLeft);
        hash.Add(SizeScale);
        hash.Add(SizeAdjustment);
        hash.Add(AutomaticOpticalSize);
        hash.Add(LanguageOverride);
        hash.Add(Features.Length);
        hash.Add(NamedAlternates.Length);
        if (!NamedAlternates.IsEmpty)
        {
            hash.Add(NamedAlternates[0]);
        }
        if (!Features.IsEmpty)
        {
            hash.Add(Features[0]);
        }
        hash.Add(Families.Count);
        hash.Add(Variations.Count);
        if (Families.Count > 0)
        {
            hash.Add(Families[0], StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// Builds a <see cref="FontSpec"/> from a computed style. Used by both
    /// inline layout (to call the measurer) and the display-list builder (to
    /// stamp DrawText records) so the two make the same request.
    /// </summary>
    public static FontSpec FromStyle(ComputedStyle? style)
    {
        if (style is null)
        {
            return Default;
        }

        // A computed style never changes, and layout asks for the spec of the
        // same style once per text run and per intrinsic-size probe.
        return s_byStyle.GetValue(style, Build);
    }

    private static readonly ConditionalWeakTable<ComputedStyle, FontSpec> s_byStyle = new();

    private static FontSpec Build(ComputedStyle style)
    {
        var features = FontFeatures.FromStyle(style, out var disableKerning);
        double? optical = style.Get(PropertyId.FontOpticalSizing) is not CssKeyword { Name: "none" }
            && style.Get(PropertyId.FontSize) is CssLength { Unit: CssLengthUnit.Px, Value: > 0 } size ? size.Value : null;
        var variations = ExtractVariations(style.Get(PropertyId.FontVariationSettings), optical, out var automatic);
        return new FontSpec(ExtractFamilies(style.Get(PropertyId.FontFamily)), ExtractSelection(style), variations, ExtractSynthesis(style))
        {
            DisableKerning = disableKerning,
            AutomaticOpticalSize = automatic,
            RightToLeft = style.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "plaintext" }
                ? null : style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" },
            SizeScale = style.FontSizeScale,
            SizeAdjustment = style.Get(PropertyId.FontSizeAdjust) switch
            {
                CssNumber ratio => ("ex-height", ratio.Value),
                CssValueList { Values: [CssKeyword metric, CssNumber ratio] } => (metric.Name, ratio.Value),
                _ => null,
            },
            Features = features,
            NamedAlternates = style.NamedAlternates,
            LanguageOverride = FontLanguage.Override(style),
        };
    }

    private static FontSynthesis ExtractSynthesis(ComputedStyle style)
    {
        var synthesis = FontSynthesis.None;
        if (style.Get(PropertyId.FontSynthesisWeight) is not CssKeyword { Name: "none" })
        {
            synthesis |= FontSynthesis.Weight;
        }

        if (style.Get(PropertyId.FontSynthesisStyle) is not CssKeyword { Name: "none" })
        {
            synthesis |= FontSynthesis.Style;
        }

        return synthesis;
    }

    /// <summary>The computed <c>font-weight</c>, <c>font-stretch</c> and
    /// <c>font-style</c> of <paramref name="style"/>.</summary>
    public static FontSelection ExtractSelection(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return ComputedFontSelection.From(style.Get(PropertyId.FontWeight), style.Get(PropertyId.FontStretch), style.Get(PropertyId.FontStyle));
    }

    /// <summary>
    /// Builds the author's variation-axis list: <c>opsz</c> from
    /// <c>font-optical-sizing: auto</c>, then explicit
    /// <c>font-variation-settings</c>, which win (CSS Fonts 4 §7). The
    /// <c>wght</c>, <c>wdth</c> and <c>slnt</c> axes come from the matched
    /// face and <see cref="Selection"/> when the font is resolved. Output is
    /// sorted by tag so equality and caching are order-independent.
    /// </summary>
    internal static FontVariation[] ExtractVariations(CssValue value, double? optical, out bool automatic)
    {
        var axes = new Dictionary<string, float>(StringComparer.Ordinal);
        if (value is CssValueList settings)
        {
            ApplyExplicitSettings(settings.Values, axes);
        }

        // Keep the source of opsz. A matched face can change its effective
        // size or supply a descriptor over the automatic axis.
        automatic = optical is > 0 && axes.TryAdd("opsz", (float)optical.Value);

        if (axes.Count == 0)
        {
            return Array.Empty<FontVariation>();
        }

        var result = new FontVariation[axes.Count];
        var i = 0;
        foreach (var kv in axes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            result[i++] = new FontVariation(kv.Key, kv.Value);
        }

        return result;
    }

    internal static void ApplyExplicitSettings(IReadOnlyList<CssValue> values, Dictionary<string, float> axes)
    {
        // The generic value parser leaves commas in the list as empty-name
        // CssKeywords (the tokenizer's Comma token has Value=""). Walk pairs
        // of (CssString tag, CssNumber value), skipping empty separators.
        string? pendingTag = null;
        foreach (var v in values)
        {
            switch (v)
            {
                case CssString s when s.Value.Length == 4:
                    pendingTag = s.Value;
                    break;
                case CssNumber num when pendingTag is not null:
                    axes[pendingTag] = (float)num.Value;
                    pendingTag = null;
                    break;
                case CssKeyword kw when kw.Name.Length == 0:
                    // comma — reset.
                    pendingTag = null;
                    break;
                case CssKeyword kw when kw.Name == "normal":
                    // `font-variation-settings: normal` — clear explicit axes.
                    // Auto-derived wght/wdth survive since they live in `axes`
                    // from earlier; explicit "normal" just means no overrides.
                    return;
            }
        }
    }

    internal static IReadOnlyList<string> ExtractFamilies(CssValue value)
    {
        // The CSS value parser leaves commas in CssValueList as empty-name
        // CssKeywords (the tokenizer emits a Comma token with Value=""); skip
        // those. Falls back to "sans-serif" when nothing usable parses.
        switch (value)
        {
            case CssKeyword kw when kw.Name.Length > 0: return new[] { kw.Name };
            case CssString s when s.Value.Length > 0: return new[] { s.Value };
            case CssValueList vl:
                var families = new List<string>(vl.Values.Count);
                foreach (var v in vl.Values)
                {
                    switch (v)
                    {
                        case CssKeyword k when k.Name.Length > 0: families.Add(k.Name); break;
                        case CssString str when str.Value.Length > 0: families.Add(str.Value); break;
                    }
                }
                if (families.Count > 0)
                {
                    return families;
                }

                break;
        }
        return Default.Families;
    }
}

/// <summary>The font metrics that CSS Inline 3 §6 text-box edges name, in CSS
/// px relative to the alphabetic baseline. Values above the baseline are
/// positive, and under edges are negative below it.</summary>
public readonly record struct TextEdgeMetrics
{
    public required double TextOver { get; init; }
    public required double TextUnder { get; init; }
    public required double CapOver { get; init; }
    public required double XOver { get; init; }
    public required double IdeographicOver { get; init; }
    public required double IdeographicUnder { get; init; }
    public required double IdeographicInkOver { get; init; }
    public required double IdeographicInkUnder { get; init; }
    public required double Alphabetic { get; init; }
}

/// <summary>
/// Layout's text-measurement seam. The paint module supplies the real
/// implementation backed by font metrics; layout keeps a coarse fallback so
/// it can produce a usable tree without a paint dependency.
/// </summary>
public interface ITextMeasurer
{
    /// <summary>Advance width in CSS px for <paramref name="text"/> at the given font size and spec.</summary>
    double MeasureWidth(string text, double fontSize, FontSpec spec);

    /// <summary>
    /// Shape <paramref name="text"/> into a positioned glyph run plus its
    /// total advance. Implementations without real font support (e.g.
    /// <see cref="DefaultTextMeasurer"/>) may return an empty
    /// <see cref="ShapedRun.Glyphs"/> array with a heuristic advance — the
    /// paint backend treats that as "shape at paint time".
    /// </summary>
    ShapedRun Shape(string text, double fontSize, FontSpec spec);

    /// <summary>Line-height for the given font at the given size when CSS <c>line-height: normal</c> applies.</summary>
    double NormalLineHeight(double fontSize, FontSpec spec);

    /// <summary>Distance from the top of the line box to the alphabetic baseline.</summary>
    double Baseline(double fontSize, FontSpec spec);

    /// <summary>Alphabetic baseline measured from the top of a line with the given used height.</summary>
    double Baseline(double fontSize, FontSpec spec, double lineHeight)
        => Baseline(fontSize, spec) + Math.Floor((lineHeight - NormalLineHeight(fontSize, spec)) / 2);

    /// <summary>The font's x-height in CSS px: the height of its lowercase
    /// letters above the baseline, which <c>ex</c> and
    /// <c>vertical-align: middle</c> use.</summary>
    double XHeight(double fontSize, FontSpec spec);

    /// <summary>Fonts without baseline tables use the text edges for ideographs.</summary>
    TextEdgeMetrics TextEdgeMetrics(double fontSize, FontSpec spec)
    {
        var scaled = fontSize * spec.SizeScale;
        var over = Baseline(fontSize, spec);
        var under = over - NormalLineHeight(fontSize, spec);
        var x = XHeight(fontSize, spec);
        return new TextEdgeMetrics
        {
            TextOver = over,
            TextUnder = under,
            CapOver = scaled * 0.66,
            XOver = x,
            IdeographicOver = over,
            IdeographicUnder = under,
            IdeographicInkOver = over,
            IdeographicInkUnder = under,
            Alphabetic = 0,
        };
    }

    /// <summary>
    /// The font's average and widest character widths in CSS px, which size a
    /// text field, or null when the font has no OS/2 average width.
    /// </summary>
    CharWidths? CharWidths(double fontSize, FontSpec spec);

    /// <summary>
    /// The fonts this measurer reads. Two measurers with equal values shape and
    /// measure text alike, so layout reuses shaped text across them. The
    /// default is the measurer itself, which shares nothing.
    /// </summary>
    object FontEnvironment => this;
}

/// <summary>Uses the text backend for bidi resolution when the native engine is unavailable.</summary>
internal interface IBidiTextMeasurer
{
    void ResolveBidi(ReadOnlySpan<int> scalars, bool rightToLeft, Span<int> levels, Span<int> order);
}

/// <summary>
/// A font's OS/2 <c>xAvgCharWidth</c> and the width of its <c>head</c>
/// bounding box, both scaled to CSS px.
/// </summary>
public readonly record struct CharWidths(double Average, double Max);

/// <summary>
/// Default measurer: assumes a roughly proportional sans-serif with an average
/// glyph advance of ~0.5em. Good enough for layout to wrap text and choose
/// line counts. The heuristic uses the adjusted size for all families.
/// </summary>
public sealed class DefaultTextMeasurer : ITextMeasurer
{
    public static readonly DefaultTextMeasurer Instance = new();

    public double MeasureWidth(string text, double fontSize, FontSpec spec)
    {
        ArgumentNullException.ThrowIfNull(text);
        fontSize *= spec.SizeScale;
        double total = 0;
        foreach (var c in text)
        {
            total += AverageAdvanceFactor(c) * fontSize;
        }
        return total;
    }

    /// <summary>
    /// The heuristic has no real glyphs to emit; return an empty
    /// <see cref="ShapedRun.Glyphs"/> array so the paint backend shapes at
    /// paint time. The advance is the heuristic width.
    /// </summary>
    public ShapedRun Shape(string text, double fontSize, FontSpec spec)
        => new GlyphShapedRun(Array.Empty<ShapedGlyph>(), MeasureWidth(text, fontSize, spec));

    public double NormalLineHeight(double fontSize, FontSpec spec) => fontSize * spec.SizeScale * 1.2;

    public double Baseline(double fontSize, FontSpec spec) => fontSize * spec.SizeScale * 0.8;

    public double XHeight(double fontSize, FontSpec spec) => fontSize * spec.SizeScale * 0.5;

    public CharWidths? CharWidths(double fontSize, FontSpec spec) => null;

    /// <summary>Every instance measures alike.</summary>
    public object FontEnvironment => typeof(DefaultTextMeasurer);

    private static double AverageAdvanceFactor(char c) => c switch
    {
        ' ' or '\t' => 0.28,
        'i' or 'l' or 'I' or '|' or '!' or '.' or ',' or ';' or ':' or '\'' or '`' => 0.28,
        'm' or 'M' or 'w' or 'W' => 0.85,
        _ when c >= '0' && c <= '9' => 0.55,
        _ when char.IsUpper(c) => 0.65,
        _ when char.IsLower(c) => 0.52,
        _ => 0.5,
    };
}
