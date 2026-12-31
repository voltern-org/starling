using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using SixLabors.Fonts;
using SixLabors.Fonts.Tables.AdvancedTypographic;
using Starling.Layout.Text;
using ShapedGlyph = Starling.Layout.Text.ShapedGlyph;

namespace Starling.Paint;

/// <summary>
/// <see cref="ITextMeasurer"/> backed by SixLabors.Fonts: real shaped glyph
/// advances and sized font metrics via <see cref="TextMeasurer"/>. Used by the
/// ImageSharp paint backend.
/// <para>
/// Typefaces are loaded from the same embedded TTF/OTF resources
/// <see cref="FontResolver"/> uses (bundled OpenSans plus anything else
/// stamped into <c>Resources/Fonts/</c>). SixLabors.Fonts owns no native
/// resources, so disposal is bookkeeping only — but we still flag and guard
/// re-entry so misuse trips loudly instead of returning stale measurements.
/// </para>
/// </summary>
public sealed class ImageSharpTextMeasurer : ITextMeasurer, IBidiTextMeasurer, IDisposable
{
    private readonly FontResolver _fonts;
    private readonly FontSelector _selector;
    // SixLabors.Fonts applies kerning and contextual shaping within the text
    // passed to one Shape call; separate Starling layout runs are shaped
    // independently, so no adjustment can cross those boundaries. With the font
    // collection and text options fixed for this measurer, the same
    // (text, size, spec) produces the same origin-relative glyph advances.
    // Layout and paint treat the cached run as read-only, so the same instance
    // can back many TextFragments. Article-class pages repeat common tokens
    // ("the", " ", ",", digits) hundreds of times; without the cache, those
    // repeated runs and fallback per-word shapes would re-enter SixLabors.Fonts
    // each time.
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

        var font = GetFont(size, spec);
        var shaped = ShapeRun(text, font, spec.DisableKerning, 0, spec.RightToLeft);
        _shapeCache.Add(key, shaped);
        return shaped;
    }

    /// <summary>
    /// Lays out <paramref name="text"/> in <paramref name="font"/> once and keeps both the layout pen positions
    /// and the glyph ids and origins paint draws, so glyph-mask paint never lays the text out again. The run
    /// does not keep the SixLabors text block, which costs several times the glyph data.
    /// </summary>
    internal static ImageSharpShapedRun ShapeRun(string text, Font font, bool disableKerning, double letterSpacing,
        bool? rightToLeft = null, bool suppressOptionalLigatures = false, bool directionalOverride = false)
    {
        var options = ImageSharpFontLookup.BaselineTextOptions(font, disableKerning, suppressOptionalLigatures || letterSpacing != 0, text);
        options.TextDirection = ImageSharpShapedRun.Direction(rightToLeft);
        options.TextBidiMode = directionalOverride ? TextBidiMode.Override : TextBidiMode.Normal;
        if (font.Size > 0)
        {
            options.Tracking += (float)(letterSpacing / font.Size);
        }
        var textBlock = new TextBlock(text, options);
        var measured = textBlock.Measure(-1);
        var metrics = measured.GetGlyphMetrics().Span;

        var glyphs = new ShapedGlyph[metrics.Length];
        var inkCount = 0;
        foreach (ref readonly var metric in metrics)
        {
            if (metric.Bounds.Width > 0 && metric.Bounds.Height > 0)
            {
                inkCount++;
            }
        }

        var paintGlyphs = inkCount == 0 ? [] : new PaintGlyph[inkCount];
        var next = 0;
        List<Font>? faces = null;
        var origins = new float[metrics.Length];
        var pen = 0d;
        var hidden = 0f;
        int[]? sourceIndices = metrics.Length < text.Length && metrics.Length < text.AsSpan().TrimEnd(' ').Length
            ? new int[metrics.Length] : null;
        for (var i = 0; i < metrics.Length; i++)
        {
            var gm = metrics[i];
            if (gm.StringIndex != i && sourceIndices is null)
            {
                sourceIndices = new int[metrics.Length];
                for (var k = 0; k < i; k++)
                {
                    sourceIndices[k] = k;
                }
            }
            if (sourceIndices is not null)
            {
                sourceIndices[i] = gm.StringIndex;
            }
            glyphs[i] = new ShapedGlyph((uint)gm.CodePoint.Value, (float)pen, 0f);
            if (letterSpacing != 0 && (uint)gm.StringIndex < text.Length && ShapedRun.IsBidiControl(text[gm.StringIndex]))
            {
                // Tracking in the shaper includes invisible direction marks.
                hidden += gm.Advance.Width;
                origins[i] = (float)pen;
                continue;
            }
            pen += gm.Advance.Width;
            var offset = GlyphInkOffset(gm.Font, gm.GlyphId, options.ColorFontSupport);
            origins[i] = gm.Bounds.X - offset.X - hidden;

            // A glyph with no ink box (a space, a joiner) draws nothing.
            if (!(gm.Bounds.Width > 0 && gm.Bounds.Height > 0))
            {
                continue;
            }

            var face = 0;
            if (!font.Equals(gm.Font))
            {
                faces ??= [font];
                face = faces.IndexOf(gm.Font);
                if (face < 0)
                {
                    face = faces.Count;
                    faces.Add(gm.Font);
                }
            }

            paintGlyphs[next++] = new PaintGlyph(i, gm.GlyphId, face, origins[i], gm.Bounds.Y - offset.Y);
        }

        var advance = StableAdvance(measured.Advance.Width - hidden, pen, metrics.Length);
        return new ImageSharpShapedRun(text, font, glyphs, advance, faces?.ToArray() ?? [font], paintGlyphs, origins, disableKerning, letterSpacing, rightToLeft)
        {
            DirectionalOverride = directionalOverride,
            GlyphsInSourceOrder = sourceIndices is null,
            SourceIndices = sourceIndices,
        };
    }

    // Each single-precision pen addition can lose up to half a unit in
    // the last place. Outside that bound preserve the shaper's width.
    internal static float StableAdvance(float width, double sum, int count)
        => width is > 0 and < float.MaxValue
            && Math.Abs(width - sum) <= (MathF.BitIncrement(width) - width) * (0.5d * count) ? (float)sum : width;

    void IBidiTextMeasurer.ResolveBidi(ReadOnlySpan<int> scalars, bool rightToLeft, Span<int> levels, Span<int> order)
    {
        // The portable backend exposes source offsets in visual order.
        // Map UTF-16 offsets back to scalar positions, including astral text.
        var text = new char[checked(scalars.Length * 2)];
        var index = new int[text.Length];
        var length = 0;
        for (var i = 0; i < scalars.Length; i++)
        {
            var rune = new System.Text.Rune(scalars[i] & 0x1f_ffff);
            var count = rune.EncodeToUtf16(text.AsSpan(length));
            index.AsSpan(length, count).Fill(i);
            length += count;
        }
        var options = new TextOptions(GetFont(16, FontSpec.Default))
        {
            TextDirection = ImageSharpShapedRun.Direction(rightToLeft),
        };
        var glyphs = new TextBlock(new string(text, 0, length), options).Measure(-1).GetGlyphMetrics().Span;
        var rank = new int[scalars.Length];
        Array.Fill(rank, -1);
        order.Fill(-1);
        var next = 0;
        foreach (ref readonly var glyph in glyphs)
        {
            var source = index[glyph.StringIndex];
            if (rank[source] < 0)
            {
                rank[source] = next;
                order[next++] = source;
            }
        }
        // L1. The paragraph shaper does not see soft wraps. Collect
        // trailing spaces at the visual start of each RTL line, including
        // any the shaper omitted at the end of the paragraph.
        if (rightToLeft)
        {
            var trailing = 0;
            var trim = true;
            for (var i = scalars.Length - 1; i >= 0; i--)
            {
                trim |= (scalars[i] & 0x200000) != 0;
                var code = scalars[i] & 0x1f_ffff;
                if (trim && code == ' ' && (scalars[i] & 0x400000) == 0)
                {
                    index[trailing++] = i;
                    rank[i] = -2;
                }
                else if (code is not (>= 0x202a and <= 0x202e or >= 0x2066 and <= 0x2069))
                {
                    trim = false;
                }
            }
            if (trailing > 0)
            {
                var count = trailing;
                for (var i = 0; i < next; i++)
                {
                    if (rank[order[i]] != -2)
                    {
                        index[count++] = order[i];
                    }
                }
                index.AsSpan(0, count).CopyTo(order);
                order[count..].Fill(-1);
                for (var i = 0; i < count; i++)
                {
                    rank[index[i]] = i;
                }
            }
        }
        // Only parity is needed for the direction of a shaped word.
        for (var i = 0; i < rank.Length; i++)
        {
            if (rank[i] < 0)
            {
                levels[i] = -1;
                continue;
            }
            var before = i == 0 ? -1 : rank[i - 1];
            var after = i + 1 == rank.Length ? -1 : rank[i + 1];
            var reversed = after == rank[i] - 1 && after >= 0 || before == rank[i] + 1;
            var forward = before == rank[i] - 1 && before >= 0 || after == rank[i] + 1;
            if (!forward && !reversed && before >= 0 && after >= 0)
            {
                // A separator between two number runs can stand alone.
                // Its neighbors reverse as groups, leaving a gap on each side.
                reversed = before > rank[i] && after < rank[i];
                forward = before < rank[i] && after > rank[i];
            }
            levels[i] = reversed || (!forward && rightToLeft) ? 1 : 0;
        }
    }

    // Layout reports each glyph's ink box, and the ink box sits a fixed offset from the glyph origin that a
    // glyph-id draw takes. Subtracting it recovers the origin, with any shaping offset of the glyph included.
    internal static Vector2 GlyphInkOffset(Font font, ushort glyphId, ColorFontSupport colorSupport)
    {
        var offsets = s_inkOffsets.GetValue(font, static _ => new ConcurrentDictionary<ushort, Vector2>());
        if (offsets.TryGetValue(glyphId, out var offset))
        {
            return offset;
        }

        // Color layers can extend beyond the base outline or replace it entirely.
        var bounds = TextMeasurer.MeasureBounds(glyphId, new GlyphOptions
        {
            Font = font,
            TextBaseline = TextBaseline.Alphabetic,
            ColorFontSupport = colorSupport,
        });
        offset = new Vector2(bounds.X, bounds.Y);
        offsets.TryAdd(glyphId, offset);
        return offset;
    }

    private static readonly ConditionalWeakTable<Font, ConcurrentDictionary<ushort, Vector2>> s_inkOffsets = new();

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
            return new CharWidths(0, 0);
        }
        var font = GetFont((float)fontSize, spec);
        var metrics = font.FontMetrics;
        if (!metrics.TryGetTableData(Tag.Parse("OS/2"), out var os2) || os2.Length < 4
            || !metrics.TryGetTableData(Tag.Parse("head"), out var head) || head.Length < 44)
        {
            return null;
        }

        var average = BinaryPrimitives.ReadInt16BigEndian(os2.Span[2..]);
        if (average <= 0)
        {
            return null;
        }

        var xMin = BinaryPrimitives.ReadInt16BigEndian(head.Span[36..]);
        var xMax = BinaryPrimitives.ReadInt16BigEndian(head.Span[40..]);
        var scale = (double)font.Size / metrics.UnitsPerEm;
        return new CharWidths(average * scale, (xMax - xMin) * scale);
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

        var bounds = TextMeasurer.MeasureBounds("x", ImageSharpFontLookup.BaselineTextOptions(font));
        return bounds.Height > 0 ? Math.Ceiling(-bounds.Top) : font.Size * 0.5;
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
        double fontSize = font.Size;
        var scale = fontSize / metrics.UnitsPerEm;
        var cap = metrics.CapHeight * scale;
        if (cap <= 0)
        {
            var bounds = TextMeasurer.MeasureBounds("H", ImageSharpFontLookup.BaselineTextOptions(font));
            cap = bounds.Height > 0 ? Math.Ceiling(-bounds.Top) : fontSize * 0.7;
        }

        // CSS Values 4 §6.1.1. Without the water ideograph, assume one em.
        if (!metrics.TryGetGlyphMetrics(new SixLabors.Fonts.Unicode.CodePoint(0x6c34),
            TextAttributes.None, TextDecorations.None, LayoutMode.HorizontalTopBottom,
            ColorFontSupport.None, null, out var water) || water.GlyphId == 0)
        {
            return (cap, fontSize, fontSize);
        }

        return (cap, water.AdvanceWidth * scale, water.AdvanceHeight > 0 ? water.AdvanceHeight * scale : fontSize);
    }

    // SixLabors.Fonts exposes ascender/descender/line-gap in font design units
    // on HorizontalMetrics; scale by (fontSize / UnitsPerEm) to get CSS px.
    // Descender is signed (negative below baseline in OpenType) — abs it so
    // it composes additively with ascender. Each metric is rounded to whole
    // pixels on its own, as Chrome does, so a normal line box and its
    // baseline land on the same pixels as Chrome's.
    internal static (double Ascent, double Descent, double Leading) ScaledMetrics(Font font)
    {
        var raw = IntrinsicMetrics(font);
        if (ImageSharpFontLookup.MetricsFor(font) is not { } overrides)
        {
            return raw;
        }

        // A zero percentage replaces the metric. Only normal keeps the
        // intrinsic value, independently for ascent, descent and line gap.
        Span<double> values = [font.Size, raw.Ascent, raw.Descent, raw.Leading,
            overrides.Ascent ?? double.NaN, overrides.Descent ?? double.NaN, overrides.LineGap ?? double.NaN];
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

    private static (double Ascent, double Descent, double Leading) IntrinsicMetrics(Font font)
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
            return (exactAscent, font.Size - exactAscent, 0);
        }

        var scale = font.Size / fm.UnitsPerEm;
        var ascent = Math.Round(h.Ascender * scale, MidpointRounding.AwayFromZero);
        var descent = Math.Round(descentUnits * scale, MidpointRounding.AwayFromZero);
        var leading = Math.Round(h.LineGap * scale, MidpointRounding.AwayFromZero);
        return (ascent, descent, leading);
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
    private TextBlock? _textBlock;
    private readonly bool _disableKerning;
    private readonly bool? _rightToLeft;
    internal bool DirectionalOverride { get; init; }
    internal bool VisualLatin => DirectionalOverride && _rightToLeft == false && SourceIndices is { Length: > 0 } source && source[0] > source[^1];
    private bool WithinWord { get; init; }

    internal static TextDirection Direction(bool? rightToLeft) => rightToLeft switch
    {
        true => TextDirection.RightToLeft,
        false => TextDirection.LeftToRight,
        null => TextDirection.Auto,
    };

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

    /// <summary>
    /// The text represented by this shaped run.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// The concrete ImageSharp font used to prepare <see cref="TextBlock"/>.
    /// </summary>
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
    /// The SixLabors text block for a draw the glyph raster cache cannot serve, shaped on first use.
    /// </summary>
    public TextBlock TextBlock => Volatile.Read(ref _textBlock) ?? CreateTextBlock();

    private TextBlock CreateTextBlock()
    {
        var options = ImageSharpFontLookup.BaselineTextOptions(Font, _disableKerning, LetterSpacing != 0, Text);
        options.TextDirection = Direction(_rightToLeft);
        options.TextBidiMode = DirectionalOverride ? TextBidiMode.Override : TextBidiMode.Normal;
        if (Font.Size > 0)
        {
            options.Tracking += (float)(LetterSpacing / Font.Size);
        }
        var block = new TextBlock(Text, options);
        return Interlocked.CompareExchange(ref _textBlock, block, null) ?? block;
    }

    public override ShapedRun WithLetterSpacing(string text, double spacing) => spacing == 0
        ? this
        : ImageSharpTextMeasurer.ShapeRun(Text, Font, _disableKerning, LetterSpacing + spacing, _rightToLeft, directionalOverride: DirectionalOverride);

    internal override ShapedRun WithoutOptionalLigatures()
        => LetterSpacing != 0 ? this
            : ImageSharpTextMeasurer.ShapeRun(Text, Font, _disableKerning, LetterSpacing, _rightToLeft, suppressOptionalLigatures: true,
                directionalOverride: DirectionalOverride);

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
        if (rightToLeft && text.Length > 0 && (char.IsAsciiLetterOrDigit(text[0]) || IsBidiControl(text[0]))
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
                return whole.Slice(0, whole.Glyphs.Length - 1, text);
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
                else if (!IsBidiControl(value[i]))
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
    public override bool CanReuseAtSize(double fontSize) => ImageSharpFontLookup.RequestedSize(Font) == (float)fontSize;

    /// <summary>
    /// Carves a backend-preserving sub-run. Glyph slicing is exact;
    /// <see cref="Text"/> slicing assumes a 1:1 glyph/character run (the caller's
    /// contract). The character-range substring is clamped to the string bounds
    /// so a non-1:1 run can never read out of range — best-effort text, never a crash.
    /// </summary>
    public override ShapedRun Slice(int startGlyph, int endGlyph)
        => Slice(startGlyph, endGlyph, null);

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
            var origin = sources.Min();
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
