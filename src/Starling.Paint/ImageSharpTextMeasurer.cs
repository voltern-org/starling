using System.Buffers;
using System.Globalization;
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
        bool? rtl = null, double wordSpacing = 0, bool suppressOptionalLigatures = false, bool directionalOverride = false)
    {
        var glyphs = new List<ShapedGlyph>(text.Length);
        var origins = new List<float>(text.Length);
        var paint = new List<PaintGlyph>(text.Length);
        var sources = new List<int>(text.Length);
        List<Font> faces = [font];
        var segments = new List<Segment>();
        var scalars = ArrayPool<uint>.Shared.Rent(text.Length);
        var utf16 = ArrayPool<int>.Shared.Rent(text.Length);
        var slots = ArrayPool<int>.Shared.Rent(checked(5 * text.Length));
        var pen = 0d;
        try
        {
            foreach (var run in Runs(text, rtl, directionalOverride))
            {
                segments.Clear();
                var start = 0;
                var length = 0;
                var current = font;
                uint script = 0;
                var offset = 0;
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

                    scalars[length] = (uint)cp;
                    utf16[length] = run.Start + offset;
                    length++;
                    offset += rune.Utf16SequenceLength;
                }

                segments.Add(new(current, script, start, length));
                if (run.Rtl)
                {
                    segments.Reverse();
                }

                var flags = (run.Rtl ? 1u : 0) | (disableKerning ? 2u : 0)
                    | (letterSpacing != 0 || suppressOptionalLigatures ? 4u : 0);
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
                    var tracking = letterSpacing + (face.SyntheticBold ? face.Size / 31d : 0d);
                    for (var i = 0; i < count; i++)
                    {
                        var slot = slots.AsSpan(i * 5, 5);
                        var cluster = slot[1];
                        var cp = input[cluster];
                        var source = utf16[segment.Start + cluster];
                        var x = pen + (slot[3] * scale);
                        var control = ShapedRun.IsBidiControl((int)cp);
                        if (!control && !Rune.IsWhiteSpace(new Rune(cp)))
                        {
                            paint.Add(new(glyphs.Count, (ushort)slot[0], index, (float)x, (float)(-slot[4] * scale)));
                        }

                        origins.Add((float)x);
                        glyphs.Add(new(cp, (float)pen, 0));
                        sources.Add(source);
                        if (control)
                        {
                            continue;
                        }

                        pen += slot[2] * scale;
                        if (i + 1 == count || slots[(i + 1) * 5 + 1] != cluster)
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
            ArrayPool<int>.Shared.Return(utf16);
            ArrayPool<int>.Shared.Return(slots);
        }

        int[]? sourceIndices = null;
        if (sources.Count != text.Length)
        {
            sourceIndices = [.. sources];
        }
        else
        {
            for (var i = 0; i < sources.Count; i++)
            {
                if (sources[i] != i)
                {
                    sourceIndices = [.. sources];
                    break;
                }
            }
        }

        return new ImageSharpShapedRun(text, font, [.. glyphs], pen, [.. faces], [.. paint], [.. origins], disableKerning, letterSpacing, rtl)
        {
            DirectionalOverride = directionalOverride,
            GlyphsInSourceOrder = sourceIndices is null,
            SourceIndices = sourceIndices,
        };

        static IEnumerable<BidiRuns.Run> Runs(string text, bool? rtl, bool directionalOverride)
        {
            if (directionalOverride)
            {
                yield return new BidiRuns.Run(0, text.Length, rtl == true);
                yield break;
            }

            foreach (var run in BidiRuns.Visual(text, rtl))
            {
                yield return run;
            }
        }
    }

    void IBidiTextMeasurer.ResolveBidi(ReadOnlySpan<int> scalars, bool rightToLeft, Span<int> levels, Span<int> order)
    {
        var text = new char[checked(scalars.Length * 2)];
        var index = new int[text.Length];
        var length = 0;
        int[]? rented = null;
        Span<int> lineEnds = scalars.Length < 128
            ? stackalloc int[128]
            : (rented = ArrayPool<int>.Shared.Rent(scalars.Length + 1));
        var lineCount = 0;
        // Bit 21 marks the end of each soft-wrapped line and bit 22 keeps a
        // break-spaces space in its run; the Unicode.Bidi API has neither.
        for (var i = 0; i < scalars.Length; i++)
        {
            var scalar = scalars[i];
            var value = scalar & 0x1f_ffff;
            if ((scalar & (1 << 22)) != 0 && value == ' ')
            {
                // L1 resets trailing whitespace to the paragraph level; an ON
                // neutral with the same implicit resolution keeps the space.
                value = 0xfffc;
            }
            var rune = new Rune(value);
            var count = rune.EncodeToUtf16(text.AsSpan(length));
            index.AsSpan(length, count).Fill(i);
            length += count;
            if ((scalar & (1 << 21)) != 0)
            {
                lineEnds[lineCount++] = length;
            }
        }
        if (lineCount == 0 || lineEnds[lineCount - 1] != length)
        {
            lineEnds[lineCount++] = length;
        }

        levels.Fill(rightToLeft ? 1 : 0);
        order.Fill(-1);
        var seen = new bool[scalars.Length];
        var next = 0;
        var info = BidiInfo.Create(new string(text, 0, length), rightToLeft ? Level.Rtl() : Level.Ltr());
        var lineStart = 0;
        for (var li = 0; li < lineCount; li++)
        {
            var lineEnd = lineEnds[li];
            if (lineEnd <= lineStart)
            {
                continue;
            }
            foreach (var paragraph in info.Paragraphs)
            {
                if (paragraph.Range.End <= lineStart)
                {
                    continue;
                }
                if (paragraph.Range.Start >= lineEnd)
                {
                    break;
                }
                var start = Math.Max(lineStart, paragraph.Range.Start);
                var end = Math.Min(lineEnd, paragraph.Range.End);
                if (start >= end)
                {
                    continue;
                }
                var (paraLevels, ranges) = info.VisualRuns(paragraph, new TextRange(start, end));
                foreach (var range in ranges)
                {
                    var level = paraLevels[range.Start].IsRtl() ? 1 : 0;
                    var first = next;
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

                    // VisualRuns orders runs. UAX #9 L2 also reverses the scalars within an odd run,
                    // keeping each grapheme cluster's marks after its base.
                    if (level == 1)
                    {
                        order[first..next].Reverse();
                        for (var group = first; group < next;)
                        {
                            var groupEnd = group;
                            while (groupEnd < next && IsBidiCombining(scalars[order[groupEnd]] & 0x1f_ffff))
                            {
                                groupEnd++;
                            }

                            if (groupEnd < next)
                            {
                                groupEnd++;
                            }

                            order[group..groupEnd].Reverse();
                            group = groupEnd;
                        }
                    }
                }
            }
            lineStart = lineEnd;
        }

        for (var i = 0; i < scalars.Length; i++)
        {
            if (!seen[i])
            {
                order[next++] = i;
            }
        }
        if (rented is not null)
        {
            ArrayPool<int>.Shared.Return(rented);
        }

        static bool IsBidiCombining(int scalar)
            => scalar == 0x200d
                || Rune.GetUnicodeCategory(new Rune(scalar)) is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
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
        var metrics = font.FontMetrics;
        var scale = metrics.UnitsPerEm > 0 ? font.Size / (double)metrics.UnitsPerEm : font.Size / 1000d;
        var cap = metrics.CapHeight * scale;
        if (cap <= 0)
        {
            var capBounds = BloodFonts.Paths(ShapeRun("H", font, false, 0), Vector2.Zero).Bounds;
            cap = capBounds.Height > 0 ? Math.Ceiling(-capBounds.Top) : font.Size * 0.7;
        }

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

    public TextEdgeMetrics TextEdgeMetrics(double fontSize, FontSpec spec)
    {
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return default;
        }

        var font = GetFont((float)fontSize, spec);
        var (ascent, descent, rawLeading) = ScaledMetrics(font);
        var leading = Math.Max(0, rawLeading);
        var over = ascent + Math.Floor(leading / 2);
        var under = over - (ascent + descent + leading);
        var metrics = font.FontMetrics;
        var scale = metrics.UnitsPerEm > 0 ? font.Size / metrics.UnitsPerEm : font.Size / 1000d;
        var cap = FontUnitMetrics(font).Cap;
        var ideographicOver = metrics.IdeographicOver != int.MinValue ? metrics.IdeographicOver * scale : over;
        var ideographicUnder = metrics.IdeographicUnder != int.MinValue ? metrics.IdeographicUnder * scale : under;
        var ideographicInkOver = metrics.IdeographicInkOver != int.MinValue ? metrics.IdeographicInkOver * scale : ideographicOver;
        var ideographicInkUnder = metrics.IdeographicInkUnder != int.MinValue ? metrics.IdeographicInkUnder * scale : ideographicUnder;
        var alphabetic = metrics.RomanBaseline != int.MinValue ? metrics.RomanBaseline * scale : 0;
        return new TextEdgeMetrics
        {
            TextOver = over,
            TextUnder = under,
            CapOver = cap,
            XOver = XHeight(font),
            IdeographicOver = ideographicOver,
            IdeographicUnder = ideographicUnder,
            IdeographicInkOver = ideographicInkOver,
            IdeographicInkUnder = ideographicInkUnder,
            Alphabetic = alphabetic,
        };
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
            // Round only at raster time so full-em glyphs meet the line edges.
            var exactAscent = (double)h.Ascender * font.Size / fm.UnitsPerEm;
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
    private readonly bool? _rightToLeft;

    internal bool DirectionalOverride { get; init; }
    internal bool VisualLatin => DirectionalOverride && _rightToLeft == false && SourceIndices is { Length: > 0 } source && source[0] > source[^1];
    private bool WithinWord { get; init; }

    public ImageSharpShapedRun(string text, Font font, ShapedGlyph[] glyphs, double advance,
        Font[] faces, PaintGlyph[] paintGlyphs, float[] origins, bool disableKerning, double letterSpacing, bool? rightToLeft = null)
        : base(glyphs, advance)
    {
        Origins = origins;
        Text = text;
        Font = font;
        _disableKerning = disableKerning;
        _rightToLeft = rightToLeft;
        LetterSpacing = letterSpacing;
        Faces = faces;
        PaintGlyphs = paintGlyphs;
    }

    internal override (double Ascent, double Descent)? FallbackBounds
    {
        get
        {
            if (Faces.Length <= 1)
            {
                return null;
            }

            // Slices share their original run's face list. Include only
            // fallback glyphs that actually remain in this fragment.
            double above = 0, below = 0;
            var previous = 0;
            foreach (var glyph in PaintGlyphs)
            {
                if (glyph.Face == 0 || glyph.Face == previous)
                {
                    continue;
                }
                previous = glyph.Face;
                var (ascent, descent, gap) = ImageSharpTextMeasurer.ScaledMetrics(Faces[previous]);
                var half = Math.Floor(gap / 2);
                above = Math.Max(above, ascent + half);
                below = Math.Max(below, descent + gap - half);
            }
            return previous == 0 ? null : (above, below);
        }
    }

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
        : ImageSharpTextMeasurer.ShapeRun(Text, Font, _disableKerning, LetterSpacing + spacing, _rightToLeft,
            directionalOverride: DirectionalOverride);

    internal override ShapedRun WithoutOptionalLigatures()
        => LetterSpacing != 0 ? this
            : ImageSharpTextMeasurer.ShapeRun(Text, Font, _disableKerning, LetterSpacing, _rightToLeft,
                suppressOptionalLigatures: true, directionalOverride: DirectionalOverride);

    internal override ShapedRun WithBidiDirection(bool rightToLeft, string? sliceText, bool precedingSpace, bool followingSpace)
    {
        // Re-shaping a slice in isolation breaks Arabic joining and ligatures
        // across inline boundaries. The whole word supplied its glyphs.
        var alreadyDirected = rightToLeft
            ? SourceIndices is { Length: > 1 } indices && indices[0] > indices[^1]
            : GlyphsInSourceOrder && (_rightToLeft == false || IsLatinWord(Text));
        if (sliceText is null && (WithinWord || alreadyDirected))
        {
            return this;
        }
        var text = sliceText ?? Text;
        if (rightToLeft && text.Length > 0 && (char.IsAsciiLetterOrDigit(text[0]) || ShapedRun.IsBidiControl(text[0]))
            && ShapeLatinOverride(text, precedingSpace && !_disableKerning, followingSpace && !_disableKerning) is { } visual)
        {
            return visual;
        }
        if (rightToLeft && followingSpace && !_disableKerning)
        {
            // A preceding space in an odd run follows the word visually.
            // Preserve pair kerning, but let layout own the space's advance.
            var whole = ImageSharpTextMeasurer.ShapeRun(" " + text, Font, false, LetterSpacing, true, directionalOverride: true);
            if (whole.Glyphs.Length > 1 && whole.SourceIndices is { } source && source[^1] == 0)
            {
                return whole.Slice(0, whole.Glyphs.Length - 1, text, withinWord: false);
            }
        }
        return ImageSharpTextMeasurer.ShapeRun(text, Font, _disableKerning, LetterSpacing, rightToLeft, directionalOverride: true);

        static bool IsLatinWord(string text)
        {
            foreach (var c in text)
            {
                if (!char.IsAsciiLetterOrDigit(c))
                {
                    return false;
                }
            }
            return true;
        }
    }

    private ImageSharpShapedRun? ShapeLatinOverride(string text, bool precedingSpace, bool followingSpace)
    {
        var positions = new int[text.Length];
#if STARLING_BLOOD_ENGINE
        var count = Starling.Codecs.BloodNative.BidiLatinRun(text, positions) ?? Locate(text, positions);
#else
        var count = Locate(text, positions);
#endif
        if (count <= 0 || count > text.Length)
        {
            return null;
        }
        var start = precedingSpace ? 1 : 0;
        var visual = string.Create(start + count + (followingSpace ? 1 : 0), (text, positions, count, start), static (chars, state) =>
        {
            chars[0] = ' ';
            for (var i = 0; i < state.count; i++)
            {
                chars[state.start + i] = state.text[state.positions[i]];
            }
            if (chars.Length > state.start + state.count)
            {
                chars[^1] = ' ';
            }
        });
        var whole = ImageSharpTextMeasurer.ShapeRun(visual, Font, _disableKerning, LetterSpacing, false, directionalOverride: true);
        if (whole.Glyphs.Length > start && (precedingSpace || followingSpace))
        {
            var end = whole.Glyphs.Length - (followingSpace && whole.Glyphs[^1].GlyphId == ' ' ? 1 : 0);
            whole = whole.Slice(start, end, visual.Substring(start, count), withinWord: false);
        }
        var sources = whole.SourceIndices is null && whole.Glyphs.Length == positions.Length ? positions : new int[whole.Glyphs.Length];
        for (var i = 0; i < sources.Length; i++)
        {
            var index = whole.SourceIndices?[i] ?? i;
            if ((uint)index >= count)
            {
                return null;
            }
            sources[i] = positions[index];
        }
        return new ImageSharpShapedRun(whole.Text, Font, whole.Glyphs, whole.Advance, whole.Faces, whole.PaintGlyphs,
            whole.Origins, _disableKerning, LetterSpacing, false)
        {
            DirectionalOverride = true,
            GlyphsInSourceOrder = false,
            SourceIndices = sources,
        };

        static int Locate(string value, Span<int> positions)
        {
            var n = 0;
            for (var i = value.Length - 1; i >= 0; i--)
            {
                if (char.IsAsciiLetterOrDigit(value[i]))
                {
                    positions[n++] = i;
                }
                else if (!ShapedRun.IsBidiControl(value[i]))
                {
                    return -1;
                }
            }
            return n;
        }
    }

    internal override ShapedRun WithJustification(ReadOnlySpan<float> offsets, double extra)
    {
        var origins = new float[Origins.Length];
        for (var i = 0; i < origins.Length; i++)
        {
            origins[i] = Origins[i] + offsets[i];
        }

        var ink = new PaintGlyph[PaintGlyphs.Length];
        for (var i = 0; i < ink.Length; i++)
        {
            var glyph = PaintGlyphs[i];
            ink[i] = glyph with { X = glyph.X + offsets[glyph.GlyphIndex] };
        }

        return new ImageSharpShapedRun(Text, Font, JustifiedGlyphs(offsets), Advance + extra, Faces, ink, origins, _disableKerning, LetterSpacing, _rightToLeft)
        {
            DirectionalOverride = DirectionalOverride,
            WithinWord = WithinWord,
            SourceIndices = SourceIndices,
            GlyphsInSourceOrder = GlyphsInSourceOrder,
        };
    }

    /// <summary>The run can be drawn as shaped when the draw size matches the
    /// font this run was shaped with.</summary>
    public override bool CanReuseAtSize(double fontSize) => Font.RequestedSize == (float)fontSize;

    /// <summary>
    /// Carves a backend-preserving sub-run. Glyph slicing is exact;
    /// <see cref="Text"/> slicing assumes a 1:1 glyph/character run (the caller's
    /// contract). The character-range substring is clamped to the string bounds
    /// so a non-1:1 run can never read out of range — best-effort text, never a crash.
    /// </summary>
    public override ShapedRun Slice(int startGlyph, int endGlyph)
        => Slice(startGlyph, endGlyph, null, withinWord: false);

    internal override ShapedRun Slice(int startGlyph, int endGlyph, string? sliceText)
        => Slice(startGlyph, endGlyph, sliceText, withinWord: false);

    internal override ShapedRun SliceWithinWord(int startGlyph, int endGlyph, string text)
        => Slice(startGlyph, endGlyph, text, withinWord: true);

    private ImageSharpShapedRun Slice(int startGlyph, int endGlyph, string? sliceText, bool withinWord)
    {
        var (glyphs, advance) = SliceGlyphs(Glyphs, Advance, startGlyph, endGlyph);
        if (sliceText is null)
        {
            var start = Math.Min(startGlyph, Text.Length);
            var length = Math.Min(endGlyph - startGlyph, Text.Length - start);
            sliceText = Text.Substring(start, length);
        }

        // Adjacent fragments within a word keep the shaping offset of the
        // first glyph. A new word starts at its own origin.
        var startX = withinWord && startGlyph < Glyphs.Length ? Glyphs[startGlyph].X
            : startGlyph < Origins.Length ? Origins[startGlyph] : 0f;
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

        int[]? sources = null;
        if (SourceIndices is not null && startGlyph < endGlyph)
        {
            sources = SourceIndices[startGlyph..endGlyph];
            var origin = sources[0];
            for (var i = 1; i < sources.Length; i++)
            {
                origin = Math.Min(origin, sources[i]);
            }
            for (var i = 0; i < sources.Length; i++)
            {
                sources[i] -= origin;
            }
        }
        return new ImageSharpShapedRun(sliceText, Font, glyphs, advance, Faces, paintGlyphs, origins, _disableKerning, LetterSpacing, _rightToLeft)
        {
            GlyphsInSourceOrder = sources is null,
            SourceIndices = sources,
            DirectionalOverride = DirectionalOverride,
            WithinWord = withinWord,
        };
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
