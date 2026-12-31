using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;
using Starling.Layout.Text;
using Unicode.Bidi;
using ShapedGlyph = Starling.Layout.Text.ShapedGlyph;

namespace Starling.Paint;

/// <summary>Shares Fibrin's glyph positions between layout and paint.</summary>
public sealed class ImageSharpTextMeasurer : ITextMeasurer, IBidiTextMeasurer, IDisposable
{
    private readonly FontResolver _fonts;
    private readonly FontSelector _selector;
    private readonly ShapeCache _shapeCache = new();
    private bool _disposed;

    private readonly record struct ShapeCacheKey(string Text, float Size, FontSpec Spec);

    // A painter keeps one measurer for the life of a page, and editing a text
    // node shapes a new string on every keystroke, so the cache keeps only the
    // runs used recently. A hit in the previous generation moves the run to the
    // current one. When the current generation fills, the previous one is
    // dropped, which holds the cache under twice the generation budget.
    private sealed class ShapeCache
    {
        // Weight tracks retained memory: a cached run costs about as much as
        // EntryWeight characters, plus the glyph arrays for its own characters.
        private const int EntryWeight = 12;
        private const int GenerationBudget = 256 * 1024;

        private readonly Lock _gate = new();
        private Dictionary<ShapeCacheKey, ShapedRun> _current = [];
        private Dictionary<ShapeCacheKey, ShapedRun> _previous = [];
        private int _currentWeight;

        public bool TryGet(ShapeCacheKey key, [MaybeNullWhen(false)] out ShapedRun run)
        {
            lock (_gate)
            {
                if (_current.TryGetValue(key, out run))
                {
                    return true;
                }

                if (!_previous.Remove(key, out run))
                {
                    return false;
                }

                AddCurrent(key, run);
                return true;
            }
        }

        public void Add(ShapeCacheKey key, ShapedRun run)
        {
            lock (_gate)
            {
                AddCurrent(key, run);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _current = [];
                _previous = [];
                _currentWeight = 0;
            }
        }

        private void AddCurrent(ShapeCacheKey key, ShapedRun run)
        {
            if (!_current.TryAdd(key, run))
            {
                return;
            }

            _currentWeight += key.Text.Length + EntryWeight;
            if (_currentWeight >= GenerationBudget)
            {
                _previous = _current;
                _current = [];
                _currentWeight = 0;
            }
        }
    }

    public ImageSharpTextMeasurer(FontResolver? fonts = null, FontFaceRegistry? webFonts = null)
    {
        _fonts = fonts ?? FontResolver.Default;
        _selector = FontSelector.For(webFonts);
        FontEnvironment = new LoadedFonts(_fonts, webFonts, webFonts?.Version ?? 0);
    }

    /// <summary>The resolver and the web fonts registered when this measurer was made.</summary>
    public object FontEnvironment { get; }

    private sealed record LoadedFonts(FontResolver Resolver, FontFaceRegistry? WebFonts, int WebFontVersion);

    public double MeasureWidth(string text, double fontSize, FontSpec spec)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || fontSize <= 0)
        {
            return 0d;
        }

        return Shape(text, fontSize, spec).Advance;
    }

    /// <summary>
    /// Shape <paramref name="text"/> once and cache the result. Returns the
    /// per-glyph pen positions plus the total advance.
    /// <para>
    /// <see cref="ShapedGlyph.GlyphId"/> carries the codepoint, because layout,
    /// selection and hit testing read it as a character. The positions are what
    /// layout uses, to slice a whole-run shape into per-word <c>TextFragment</c>s
    /// without re-shaping each word. The paint backend draws the run's
    /// <see cref="ImageSharpShapedRun.PaintGlyphs"/>, which hold the font's glyph ids.
    /// </para>
    /// <para>
    /// Inline layout slices runs with one glyph per UTF-16 code unit in source order.
    /// For complex or reordered runs, it uses the cached shape of each word.
    /// </para>
    /// </summary>
    public ShapedRun Shape(string text, double fontSize, FontSpec spec)
    {
        ArgumentNullException.ThrowIfNull(text);
        fontSize *= spec.SizeScale;
        if (text.Length == 0 || fontSize <= 0)
        {
            return new GlyphShapedRun(Array.Empty<ShapedGlyph>(), 0d);
        }

        var size = (float)fontSize;
        var key = new ShapeCacheKey(text, size, spec);
        if (_shapeCache.TryGet(key, out var hit))
        {
            return hit;
        }

        var shaped = ShapeRun(text, GetFont(size, spec), spec.DisableKerning, 0, spec.RightToLeft);
        _shapeCache.Add(key, shaped);
        return shaped;
    }

    private readonly record struct Segment(Font Font, uint Script, int Start, int End);

    internal static ImageSharpShapedRun ShapeRun(string text, Font font, bool disableKerning, double letterSpacing,
        bool? rtl = null, double wordSpacing = 0)
    {
        var glyphs = new List<ShapedGlyph>(text.Length);
        var origins = new List<float>(text.Length);
        var paint = new List<PaintGlyph>(text.Length);
        List<Font> faces = [font];
        var segments = new List<Segment>();
        var scalars = ArrayPool<uint>.Shared.Rent(text.Length);
        var slots = ArrayPool<int>.Shared.Rent(checked(5 * text.Length));
        var pen = 0d;
        var inSourceOrder = true;
        try
        {
            foreach (var run in BidiRuns.Visual(text, rtl))
            {
                segments.Clear();
                var start = 0;
                var length = 0;
                var current = font;
                uint script = 0;
                foreach (var rune in text.AsSpan(run.Start, run.Length).EnumerateRunes())
                {
                    var cp = rune.Value;
                    var nextScript = BloodFonts.Script(cp);
                    var face = cp is 0x200C or 0x200D or >= 0xFE00 and <= 0xFE0F ? current : font.Fallback(cp);
                    if (length > start && (face != current || (script != 0 && nextScript != 0 && nextScript != script)))
                    {
                        segments.Add(new(current, script, start, length));
                        start = length;
                    }

                    current = face;
                    if (nextScript != 0)
                    {
                        script = nextScript;
                    }

                    scalars[length++] = (uint)cp;
                }

                segments.Add(new(current, script, start, length));
                if (run.Rtl)
                {
                    segments.Reverse();
                }

                var flags = (run.Rtl ? 1u : 0) | (disableKerning ? 2u : 0) | (letterSpacing != 0 ? 4u : 0);
                foreach (var segment in segments)
                {
                    var input = scalars.AsSpan(segment.Start, segment.End - segment.Start);
                    var face = segment.Font;
                    var count = BloodFonts.Shape(face, segment.Script, flags, input, slots);
                    if (count < 0)
                    {
                        var larger = ArrayPool<int>.Shared.Rent(checked(-count * 5));
                        ArrayPool<int>.Shared.Return(slots);
                        slots = larger;
                        count = BloodFonts.Shape(face, segment.Script, flags, input, slots);
                    }

                    var index = faces.IndexOf(face);
                    if (index < 0)
                    {
                        index = faces.Count;
                        faces.Add(face);
                    }

                    var scale = face.Size / face.FontMetrics.UnitsPerEm;
                    var tracking = (float)letterSpacing + (face.SyntheticBold ? face.Size / 31 : 0);
                    for (var i = 0; i < count; i++)
                    {
                        var slot = slots.AsSpan(i * 5, 5);
                        var cp = input[slot[1]];
                        var x = pen + (slot[3] * scale);
                        inSourceOrder &= run.Start + segment.Start + slot[1] == glyphs.Count && cp <= char.MaxValue;
                        if (!Rune.IsWhiteSpace(new Rune(cp)))
                        {
                            paint.Add(new(glyphs.Count, (ushort)slot[0], index, (float)x, (float)(-slot[4] * scale)));
                        }

                        origins.Add((float)x);
                        glyphs.Add(new(cp, (float)pen, 0));
                        pen += slot[2] * scale;
                        if (i + 1 == count || slots[(i + 1) * 5 + 1] != slot[1])
                        {
                            pen += tracking + (cp is 32 or 160 ? wordSpacing : 0);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(scalars);
            ArrayPool<int>.Shared.Return(slots);
        }

        return new ImageSharpShapedRun(text, font, [.. glyphs], pen, [.. faces], [.. paint], [.. origins], disableKerning, letterSpacing, rtl)
        {
            GlyphsInSourceOrder = inSourceOrder && glyphs.Count == text.Length,
        };
    }

    void IBidiTextMeasurer.ResolveBidi(ReadOnlySpan<int> scalars, bool rightToLeft, Span<int> levels, Span<int> order)
    {
        var text = new char[checked(scalars.Length * 2)];
        var index = new int[text.Length];
        var length = 0;
        for (var i = 0; i < scalars.Length; i++)
        {
            var rune = new Rune(scalars[i] & 0x1f_ffff);
            var count = rune.EncodeToUtf16(text.AsSpan(length));
            index.AsSpan(length, count).Fill(i);
            length += count;
        }

        levels.Fill(rightToLeft ? 1 : 0);
        order.Fill(-1);
        var seen = new bool[scalars.Length];
        var next = 0;
        var info = BidiInfo.Create(new string(text, 0, length), rightToLeft ? Level.Rtl() : Level.Ltr());
        foreach (var paragraph in info.Paragraphs)
        {
            var (paraLevels, ranges) = info.VisualRuns(paragraph, paragraph.Range);
            foreach (var range in ranges)
            {
                var level = paraLevels[range.Start].IsRtl() ? 1 : 0;
                for (var utf = range.Start; utf < range.Start + range.Length; utf++)
                {
                    var source = index[utf];
                    levels[source] = level;
                    if (!seen[source])
                    {
                        seen[source] = true;
                        order[next++] = source;
                    }
                }
            }
        }

        for (var i = 0; i < scalars.Length; i++)
        {
            if (!seen[i])
            {
                order[next++] = i;
            }
        }
    }

    internal (double Cap, double IcWidth, double IcHeight) FontUnitMetrics(double fontSize, FontSpec spec)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return (0, 0, 0);
        }

        return FontUnitMetrics(GetFont((float)fontSize, spec));
    }

    internal static (double Cap, double IcWidth, double IcHeight) FontUnitMetrics(Font font)
    {
        var capBounds = BloodFonts.Paths(ShapeRun("H", font, false, 0), Vector2.Zero).Bounds;
        var cap = capBounds.Height > 0 ? Math.Ceiling(-capBounds.Top) : font.Size * 0.7;
        var water = ShapeRun("\u6c34", font, false, 0);
        var width = water.Advance > 0 ? water.Advance : font.Size;
        return (cap, width, font.Size);
    }

    public double NormalLineHeight(double fontSize, FontSpec spec)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return 0;
        }

        var font = GetFont((float)fontSize, spec);
        var (ascent, descent, leading) = ScaledMetrics(font);
        return ascent + descent + leading;
    }

    public double Baseline(double fontSize, FontSpec spec)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return 0;
        }

        var font = GetFont((float)fontSize, spec);
        var (ascent, _, leading) = ScaledMetrics(font);
        // Match inline layout: an odd pixel of leading goes below the baseline.
        return ascent + Math.Floor(leading / 2.0);
    }

    public double Baseline(double fontSize, FontSpec spec, double lineHeight)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return Math.Floor(lineHeight / 2);
        }

        var (ascent, descent, _) = ScaledMetrics(GetFont((float)fontSize, spec));
        // The used height already includes any font line gap. Split the total leading once.
        return ascent + Math.Floor((lineHeight - (ascent + descent)) / 2);
    }

    public CharWidths? CharWidths(double fontSize, FontSpec spec)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return null;
        }

        var metrics = GetFont((float)fontSize, spec).FontMetrics;
        if (metrics.AverageCharWidth <= 0)
        {
            return null;
        }

        var scale = fontSize / metrics.UnitsPerEm;
        return new CharWidths(metrics.AverageCharWidth * scale, metrics.MaxCharWidth * scale);
    }

    public double XHeight(double fontSize, FontSpec spec)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return 0;
        }

        // Chrome uses the OS/2 sxHeight, or for a font without one the height
        // of its 'x' glyph rounded out to whole pixels.
        return XHeight(GetFont((float)fontSize, spec));
    }

    internal static double XHeight(Font font)
    {
        var fm = font.FontMetrics;
        if (fm.XHeight > 0)
        {
            return fm.XHeight * font.Size / fm.UnitsPerEm;
        }

        var bounds = BloodFonts.Paths(ShapeRun("x", font, false, 0), Vector2.Zero).Bounds;
        return bounds.Height > 0 ? Math.Ceiling(-bounds.Top) : font.Size * 0.5;
    }

    // Descender is signed (negative below baseline in OpenType) — abs it so
    // it composes additively with ascender. Each metric is rounded to whole
    // pixels on its own, as Chrome does, so a normal line box and its
    // baseline land on the same pixels as Chrome's.
    internal static (double Ascent, double Descent, double Leading) ScaledMetrics(Font font)
    {
        var fm = font.FontMetrics;
        var h = fm.HorizontalMetrics;
        var descentUnits = Math.Abs(h.Descender);
        if (h.LineGap == 0 && h.Ascender + descentUnits == fm.UnitsPerEm)
        {
            // Match the glyph paths' 26.6 fixed-point grid. Whole-pixel
            // rounding moves the ink away from the edges of a full-em line.
            const double fontGrid = 64;
            var scaledAscent = (double)h.Ascender * font.Size / fm.UnitsPerEm;
            var exactAscent = Math.Round(scaledAscent * fontGrid, MidpointRounding.AwayFromZero) / fontGrid;
            return ApplyDescriptorMetrics(font, (exactAscent, font.Size - exactAscent, 0));
        }

        var scale = font.Size / fm.UnitsPerEm;
        var ascent = Math.Round(h.Ascender * scale, MidpointRounding.AwayFromZero);
        var descent = Math.Round(descentUnits * scale, MidpointRounding.AwayFromZero);
        var leading = Math.Round(h.LineGap * scale, MidpointRounding.AwayFromZero);
        return ApplyDescriptorMetrics(font, (ascent, descent, leading));
    }

    private static (double Ascent, double Descent, double Leading) ApplyDescriptorMetrics(
        Font font, (double Ascent, double Descent, double Leading) raw)
    {
        if (font.DescriptorMetrics is not { } overrides)
        {
            return raw;
        }

        Span<double> values =
        [
            font.Size, raw.Ascent, raw.Descent, raw.Leading,
            overrides.Ascent ?? double.NaN, overrides.Descent ?? double.NaN, overrides.LineGap ?? double.NaN,
        ];
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCssFontAdjust(values, 3))
        {
            return (values[1], values[2], values[3]);
        }
#endif
        for (var i = 1; i <= 3; i++)
        {
            var metric = values[i + 3] * values[0];
            if (metric >= 0 && double.IsFinite(metric))
            {
                values[i] = metric;
            }
        }

        return (values[1], values[2], values[3]);
    }

    private Font GetFont(float size, FontSpec spec)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _selector.Resolve(spec, size);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shapeCache.Clear();
    }
}

/// <summary>
/// One glyph paint draws: the font's glyph id, the face in <see cref="ImageSharpShapedRun.Faces"/>, and the
/// glyph origin on the baseline in CSS px from the run origin. <see cref="GlyphIndex"/> is the glyph's index
/// in <see cref="ShapedRun.Glyphs"/>.
/// </summary>
internal readonly record struct PaintGlyph(int GlyphIndex, ushort GlyphId, int Face, float X, float Y);

/// <summary>
/// ImageSharp-backed shaped run that carries the positioned glyphs through
/// layout into paint.
/// </summary>
internal sealed class ImageSharpShapedRun : ShapedRun
{
    private readonly bool _disableKerning;

    public ImageSharpShapedRun(string text, Font font, ShapedGlyph[] glyphs, double advance,
        Font[] faces, PaintGlyph[] paintGlyphs, float[] origins, bool disableKerning, double letterSpacing, bool? rightToLeft = null)
        : base(glyphs, advance)
    {
        Origins = origins;
        Text = text;
        Font = font;
        _disableKerning = disableKerning;
        LetterSpacing = letterSpacing;
        Faces = faces;
        PaintGlyphs = paintGlyphs;
        RightToLeft = rightToLeft;
    }

    internal bool? RightToLeft { get; }

    /// <summary>
    /// The text represented by this shaped run.
    /// </summary>
    public string Text { get; }

    public Font Font { get; }

    /// <summary>The faces the glyphs come from: <see cref="Font"/> first, then any fallback faces.</summary>
    public Font[] Faces { get; }

    /// <summary>
    /// The x of each glyph's origin with kerning and shaping offsets applied, which <see cref="ShapedRun.Glyphs"/>
    /// pen positions leave out. Empty when not known.
    /// </summary>
    public float[] Origins { get; }

    /// <summary>The glyphs that have ink, in drawing order.</summary>
    public PaintGlyph[] PaintGlyphs { get; }

    public override ShapedRun WithLetterSpacing(string text, double spacing) => spacing == 0
        ? this
        : ImageSharpTextMeasurer.ShapeRun(Text, Font, _disableKerning, LetterSpacing + spacing, RightToLeft);

    internal override ShapedRun WithBidiDirection(bool rightToLeft, string? sliceText, bool precedingSpace, bool followingSpace)
    {
        var text = sliceText ?? Text;
        if (sliceText is null && !rightToLeft && GlyphsInSourceOrder && !precedingSpace && !followingSpace)
        {
            return this;
        }

        if (precedingSpace)
        {
            text = " " + text;
        }

        if (followingSpace)
        {
            text += " ";
        }

        var shaped = ImageSharpTextMeasurer.ShapeRun(text, Font, _disableKerning, LetterSpacing, rightToLeft);
        if (sliceText is not null && shaped is ImageSharpShapedRun run && run.Glyphs.Length > (precedingSpace ? 1 : 0) + (followingSpace ? 1 : 0))
        {
            var start = precedingSpace ? 1 : 0;
            var end = run.Glyphs.Length - (followingSpace ? 1 : 0);
            return run.Slice(start, end, sliceText);
        }

        return shaped;
    }

    internal override ShapedRun WithJustification(ReadOnlySpan<float> offsets, double extra)
    {
        var origins = new float[Origins.Length];
        for (var i = 0; i < origins.Length; i++)
        {
            origins[i] = Origins[i] + ((uint)i < (uint)offsets.Length ? offsets[i] : 0);
        }

        var ink = new PaintGlyph[PaintGlyphs.Length];
        for (var i = 0; i < ink.Length; i++)
        {
            var glyph = PaintGlyphs[i];
            var shift = (uint)glyph.GlyphIndex < (uint)offsets.Length ? offsets[glyph.GlyphIndex] : 0;
            ink[i] = glyph with { X = glyph.X + shift };
        }

        return new ImageSharpShapedRun(Text, Font, JustifiedGlyphs(offsets), Advance + extra, Faces, ink, origins, _disableKerning, LetterSpacing, RightToLeft)
        {
            GlyphsInSourceOrder = GlyphsInSourceOrder,
            SourceIndices = SourceIndices,
        };
    }

    /// <summary>The run can be drawn as shaped when the draw size matches the
    /// font this run was shaped with.</summary>
    public override bool CanReuseAtSize(double fontSize) => Font.Size == fontSize;

    /// <summary>
    /// Carves a backend-preserving sub-run. Glyph slicing is exact;
    /// <see cref="Text"/> slicing assumes a 1:1 glyph/character run (the caller's
    /// contract). The character-range substring is clamped to the string bounds
    /// so a non-1:1 run can never read out of range — best-effort text, never a crash.
    /// </summary>
    public override ShapedRun Slice(int startGlyph, int endGlyph)
        => Slice(startGlyph, endGlyph, null);

    internal override ShapedRun Slice(int startGlyph, int endGlyph, string? sliceText)
    {
        var (glyphs, advance) = SliceGlyphs(Glyphs, Advance, startGlyph, endGlyph);
        if (sliceText is null)
        {
            var start = Math.Min(startGlyph, Text.Length);
            var length = Math.Min(endGlyph - startGlyph, Text.Length - start);
            sliceText = Text.Substring(start, length);
        }

        // A slice draws as its own text would, without kerning against the previous glyph.
        var startX = startGlyph < Origins.Length ? Origins[startGlyph] : 0f;
        var sourceOrigins = Origins.AsSpan()[Math.Min(startGlyph, Origins.Length)..Math.Min(endGlyph, Origins.Length)];
        var origins = sourceOrigins.IsEmpty ? [] : new float[sourceOrigins.Length];
        for (var i = 0; i < origins.Length; i++)
        {
            origins[i] = sourceOrigins[i] - startX;
        }

        var first = FirstInkAtOrAfter(startGlyph);
        var last = FirstInkAtOrAfter(endGlyph);
        var paintGlyphs = first == last ? [] : new PaintGlyph[last - first];
        for (var i = 0; i < paintGlyphs.Length; i++)
        {
            var glyph = PaintGlyphs[first + i];
            paintGlyphs[i] = glyph with { GlyphIndex = glyph.GlyphIndex - startGlyph, X = glyph.X - startX };
        }

        return new ImageSharpShapedRun(sliceText, Font, glyphs, advance, Faces, paintGlyphs, origins, _disableKerning, LetterSpacing, RightToLeft);
    }

    // ShapeRun emits ink in increasing glyph-index order, omitting spaces and joiners.
    private int FirstInkAtOrAfter(int glyphIndex)
    {
        var low = 0;
        var high = Math.Min(glyphIndex, PaintGlyphs.Length);
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (PaintGlyphs[mid].GlyphIndex < glyphIndex)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }
        return low;
    }
}
