using System.Globalization;
using System.Runtime.InteropServices;

namespace Starling.Layout.Text;

/// <summary>
/// One shaped glyph in a run: a glyph id and its pen position relative to the
/// run origin (0,0).
/// <para>
/// <b>Pen positions are authoritative</b> and renderer-neutral — layout slices
/// and hit-tests on them. <see cref="GlyphId"/> is best-effort: it is the
/// shaping engine's glyph index, which is <i>not portable</i> across shaping
/// engines (the ImageSharp measurer cannot read OpenType ids from SixLabors'
/// public surface and carries the codepoint as a stand-in; a skrifa/HarfBuzz
/// backend emits its own ids). A non-ImageSharp paint backend therefore re-shapes
/// the run's source text with its own engine rather than trusting these ids —
/// the neutral text contract a backend relies on is the source text plus the
/// <c>FontSpec</c> carried on the draw item, with these positions for layout.
/// </para>
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ShapedGlyph(uint GlyphId, float X, float Y);

/// <summary>
/// A pre-shaped text run. Produced by <see cref="ITextMeasurer.Shape"/> at
/// layout time and carried unchanged through the display list to the paint
/// backend. Layout consumes only glyph positions and total advance; concrete
/// implementations may carry renderer-specific data as well.
/// </summary>
public abstract class ShapedRun
{
    /// <summary>
    /// Initializes a shaped run from origin-relative glyph positions and an
    /// advance width.
    /// </summary>
    protected ShapedRun(ShapedGlyph[] glyphs, double advance)
    {
        Glyphs = glyphs;
        Advance = advance;
    }

    /// <summary>
    /// The shaped glyphs, with pen positions relative to (0, 0) along the
    /// run's baseline. Layout uses these to slice simple runs without
    /// re-entering the shaper.
    /// </summary>
    public ShapedGlyph[] Glyphs { get; }

    /// <summary>
    /// The post-run pen advance — the total width of the shaped text.
    /// </summary>
    public double Advance { get; }

    /// <summary>Additional character spacing in CSS pixels, retained when paint must reshape.</summary>
    public double LetterSpacing { get; protected init; }

    /// <summary>Whether the glyphs follow their source characters in logical order.</summary>
    internal bool GlyphsInSourceOrder { get; init; } = true;

    // Needed only for ligatures, combining marks and reordered glyphs.
    internal int[]? SourceIndices { get; init; }

    // CSS Inline 3 §5.3. Extra ascent and descent affect normal line
    // bounds, while explicit line heights use the first available font.
    internal virtual (double Ascent, double Descent)? FallbackBounds => null;

    internal virtual ShapedRun WithoutOptionalLigatures() => this;

    // A paragraph can resolve a neutral or override differently from a word
    // shaped in isolation. Keep the original source and cache entry intact.
    internal virtual ShapedRun WithBidiDirection(bool rightToLeft, string? sliceText, bool precedingSpace, bool followingSpace) => this;

    internal static bool IsBidiControl(int c) =>
        c is 0x061c or 0x200e or 0x200f or >= 0x202a and <= 0x202e or >= 0x2066 and <= 0x2069;

    // Justification moves shaped glyphs as a unit with their combining marks.
    // The input is a visual offset for each glyph, independent of text order.
    internal virtual ShapedRun WithJustification(ReadOnlySpan<float> offsets, double extra)
        => new GlyphShapedRun(JustifiedGlyphs(offsets), Advance + extra)
        {
            LetterSpacing = LetterSpacing,
            GlyphsInSourceOrder = GlyphsInSourceOrder,
            SourceIndices = SourceIndices,
        };

    internal ShapedGlyph[] JustifiedGlyphs(ReadOnlySpan<float> offsets)
    {
        var glyphs = new ShapedGlyph[Glyphs.Length];
        for (var i = 0; i < glyphs.Length; i++)
        {
            glyphs[i] = Glyphs[i] with { X = Glyphs[i].X + offsets[i] };
        }
        return glyphs;
    }

    /// <summary>
    /// Whether the paint backend can reuse this run's pre-shaped data to draw at
    /// <paramref name="fontSize"/> without re-shaping. The backend asks the run
    /// instead of pattern-matching its concrete type, so a non-ImageSharp run
    /// (e.g. <see cref="GlyphShapedRun"/>) is handled without a down-cast. Default
    /// false — a run that carries no renderer-ready payload forces the slow path.
    /// </summary>
    public virtual bool CanReuseAtSize(double fontSize) => false;

    /// <summary>Returns a run with additional character spacing in CSS pixels.</summary>
    public virtual ShapedRun WithLetterSpacing(string text, double spacing)
    {
        if (spacing == 0)
        {
            return this;
        }

        var glyphs = new ShapedGlyph[Glyphs.Length];
        var visible = 0;
        for (var i = 0; i < glyphs.Length; i++)
        {
            glyphs[i] = Glyphs[i] with { X = Glyphs[i].X + (float)(visible * spacing) };
            var source = SourceIndices?[i] ?? i;
            if ((uint)source >= text.Length || !IsBidiControl(text[source]))
            {
                visible++;
            }
        }

        var elements = 0;
        for (var start = 0; start < text.Length;)
        {
            if (!IsBidiControl(text[start]))
            {
                elements++;
            }
            start += StringInfo.GetNextTextElementLength(text.AsSpan(start));
        }

        return new GlyphShapedRun(glyphs, Advance + elements * spacing)
        {
            GlyphsInSourceOrder = GlyphsInSourceOrder,
            SourceIndices = SourceIndices,
            LetterSpacing = LetterSpacing + spacing,
        };
    }

    /// <summary>
    /// Carve a sub-run out of an already-shaped run. Used by inline layout to
    /// shape a whole text run once and then split the result per-word for the
    /// existing per-fragment data structures (hit-testing, alignment, line
    /// wrapping). Pen positions in the returned run start at 0, so the slice
    /// can drop into a <see cref="Box.TextFragment"/> exactly as if it had
    /// been shaped on its own.
    /// <para>
    /// Assumes a 1:1 glyph-to-character mapping. The caller is responsible for
    /// detecting non-1:1 cases (combining marks, surrogate pairs, ligatures,
    /// complex script reshaping) and reordered glyphs before slicing by character index.
    /// </para>
    /// </summary>
    /// <param name="startGlyph">Inclusive start glyph index into <see cref="Glyphs"/>.</param>
    /// <param name="endGlyph">Exclusive end glyph index. <c>endGlyph == Glyphs.Length</c>
    /// means "to the end of the run"; the slice's advance then uses this run's
    /// <see cref="Advance"/> as the trailing pen-X.</param>
    public abstract ShapedRun Slice(int startGlyph, int endGlyph);

    // Layout already owns the exact substring for a 1:1 run. Backends
    // that retain it can reuse it along with the sliced glyphs.
    internal virtual ShapedRun Slice(int startGlyph, int endGlyph, string? sliceText)
        => Slice(startGlyph, endGlyph);

    internal virtual ShapedRun SliceWithinWord(int startGlyph, int endGlyph, string text)
        => Slice(startGlyph, endGlyph, text);

    /// <summary>
    /// Slices the backend-neutral glyph data shared by all shaped-run
    /// implementations.
    /// </summary>
    protected static (ShapedGlyph[] Glyphs, double Advance) SliceGlyphs(
        ShapedGlyph[] glyphs,
        double advance,
        int startGlyph,
        int endGlyph)
    {
        if (startGlyph < 0 || endGlyph > glyphs.Length || startGlyph > endGlyph)
        {
            throw new ArgumentOutOfRangeException(nameof(startGlyph));
        }

        if (startGlyph == endGlyph)
        {
            return (Array.Empty<ShapedGlyph>(), 0d);
        }

        var startX = glyphs[startGlyph].X;
        // The pen-X just past the slice's last glyph: either the next glyph's
        // origin (intermediate slice) or the whole run's total advance (slice
        // touches the run's tail). Both are computed without a re-shape.
        var endX = endGlyph < glyphs.Length ? glyphs[endGlyph].X : (float)advance;

        var sliced = new ShapedGlyph[endGlyph - startGlyph];
        for (var i = 0; i < sliced.Length; i++)
        {
            var g = glyphs[startGlyph + i];
            sliced[i] = new ShapedGlyph(g.GlyphId, g.X - startX, g.Y);
        }

        return (sliced, endX - startX);
    }
}

/// <summary>
/// Backend-neutral shaped run containing only glyph positions and advance.
/// </summary>
public sealed class GlyphShapedRun : ShapedRun
{
    /// <summary>
    /// Initializes a backend-neutral shaped run.
    /// </summary>
    public GlyphShapedRun(ShapedGlyph[] glyphs, double advance)
        : base(glyphs, advance)
    {
    }

    /// <summary>
    /// Carves a backend-neutral sub-run from a 1:1 glyph/character run.
    /// </summary>
    public override ShapedRun Slice(int startGlyph, int endGlyph)
    {
        var (glyphs, advance) = SliceGlyphs(Glyphs, Advance, startGlyph, endGlyph);
        return new GlyphShapedRun(glyphs, advance) { LetterSpacing = LetterSpacing };
    }
}
