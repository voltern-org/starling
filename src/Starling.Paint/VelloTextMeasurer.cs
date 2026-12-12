using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Layout.Text;
using Starling.Paint.Vello;

namespace Starling.Paint;

/// <summary>
/// Shares Parley's positioned glyphs between layout and paint.
/// </summary>
public sealed class VelloTextMeasurer : ITextMeasurer, IBidiTextMeasurer, IDisposable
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

    public VelloTextMeasurer(FontResolver? fonts = null, FontFaceRegistry? webFonts = null)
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
    /// <see cref="VelloShapedRun.PaintGlyphs"/>, which hold the font's glyph ids.
    /// </para>
    /// <para>
    /// Inline layout slices runs with one glyph per UTF-16 code unit in source order.
    /// For complex or reordered runs, it uses the cached shape of each word.
    /// </para>
    /// </summary>
    public ShapedRun Shape(string text, double fontSize, FontSpec spec)
    {
        ArgumentNullException.ThrowIfNull(text);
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

        var shaped = ShapeRun(text, GetFont(size, spec), spec.DisableKerning, 0);
        _shapeCache.Add(key, shaped);
        return shaped;
    }

    internal static VelloShapedRun ShapeRun(string text, Font font, bool disableKerning, double letterSpacing, bool? rightToLeft = null)
    {
        var metrics = ShapeNative(text, font, disableKerning, letterSpacing, rightToLeft, out var faces);
        var glyphs = new ShapedGlyph[metrics.Length];
        var paintGlyphs = new PaintGlyph[metrics.Length];
        var origins = new float[metrics.Length];
        var pen = 0f;
        var inSourceOrder = metrics.Length == text.Length;
        for (var i = 0; i < metrics.Length; i++)
        {
            var gm = metrics[i];
            inSourceOrder &= gm.Cluster == i;
            var codePoint = Rune.TryGetRuneAt(text, gm.Cluster, out var rune) ? rune : Rune.ReplacementChar;
            glyphs[i] = new ShapedGlyph((uint)codePoint.Value, pen, 0f);
            origins[i] = pen + gm.X;
            paintGlyphs[i] = new PaintGlyph(i, checked((ushort)gm.GlyphId), gm.Face, origins[i], gm.Y);
            pen += gm.Advance;
        }

        return new VelloShapedRun(text, font, glyphs, pen, faces, paintGlyphs, origins, disableKerning, letterSpacing)
        {
            GlyphsInSourceOrder = inSourceOrder,
            RightToLeft = rightToLeft,
        };
    }

    // Consume the borrowed glyphs before another shape on this thread.
    private static unsafe ReadOnlySpan<VelloNative.ShapeGlyph> ShapeNative(string text, Font font, bool disableKerning,
        double letterSpacing, bool? rightToLeft, out Font[] faces)
    {
        if (text.Length == 0)
        {
            faces = [font];
            return [];
        }

        var fonts = new List<Font> { font };
        var spans = new List<VelloNative.ShapeSpan>();
        var start = 0;
        Font? previous = null;
        foreach (var rune in text.EnumerateRunes())
        {
            // Joiners and variation selectors belong to the preceding face even without cmap entries.
            var current = previous != null && rune.Value is 0x200C or 0x200D or >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF
                ? previous : font.Resolve(rune.Value);
            if (current != previous)
            {
                var index = fonts.IndexOf(current);
                if (index < 0)
                {
                    index = fonts.Count;
                    fonts.Add(current);
                }

                spans.Add(new(start, index));
                previous = current;
            }

            start += rune.Utf16SequenceLength;
        }

        faces = [.. fonts];
        var shaper = VelloNative.Shaper.ForRun();
        var styles = new VelloNative.ShapeFace[faces.Length];
        var axes = new List<VelloNative.ShapeAxis>();
        for (var i = 0; i < faces.Length; i++)
        {
            var face = faces[i];
            var spacing = (float)letterSpacing + (face.SyntheticBold ? face.Size / 31f : 0f);
            var firstAxis = axes.Count;
            foreach (var (tag, value) in face.Variations)
            {
                if (tag.Length == 4)
                {
                    axes.Add(new((uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]), value));
                }
            }

            styles[i] = new(shaper.Register(face.Data), face.Size, spacing, (nuint)(axes.Count - firstAxis));
        }

        var data = VelloNative.Shape(shaper, text, (nuint)text.Length, styles, (nuint)styles.Length,
            CollectionsMarshal.AsSpan(axes), (nuint)axes.Count, CollectionsMarshal.AsSpan(spans), (nuint)spans.Count,
            disableKerning ? (byte)1 : (byte)0, rightToLeft switch { true => 1, false => 0, null => -1 }, out var count);
        if (data == 0)
        {
            throw new InvalidOperationException("Parley could not shape the text.");
        }

        return new ReadOnlySpan<VelloNative.ShapeGlyph>((void*)data, checked((int)count));
    }

    int[] IBidiTextMeasurer.GetRightToLeftOrder(string[] fragments)
    {
        var text = string.Concat(fragments);
        var owners = new int[text.Length];
        var order = new int[fragments.Length];
        var firstGlyph = new int[fragments.Length];
        Array.Fill(firstGlyph, int.MaxValue);
        var start = 0;
        for (var i = 0; i < fragments.Length; i++)
        {
            order[i] = i;
            owners.AsSpan(start, fragments[i].Length).Fill(i);
            start += fragments[i].Length;
        }

        // The Unicode bidi algorithm uses the characters and paragraph direction.
        // Layout retains the widths measured with each fragment's CSS font.
        var glyphs = ShapeNative(text, GetFont(16, FontSpec.Default), false, 0, true, out _);
        for (var i = 0; i < glyphs.Length; i++)
        {
            var owner = owners[glyphs[i].Cluster];
            firstGlyph[owner] = Math.Min(firstGlyph[owner], i);
        }

        // The shaper can omit trailing spaces. They hang at the left of an RTL line.
        for (var i = fragments.Length - 1; i >= 0 && string.IsNullOrWhiteSpace(fragments[i]); i--)
        {
            if (firstGlyph[i] == int.MaxValue)
            {
                firstGlyph[i] = -i - 1;
            }
        }
        Array.Sort(firstGlyph, order);
        return order;
    }

    public double NormalLineHeight(double fontSize, FontSpec spec)
    {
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
        var metrics = GetFont((float)fontSize, spec);
        var os2 = metrics.Table("OS/2");
        var head = metrics.Table("head");
        if (os2.Length < 4 || head.Length < 44)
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
        var scale = fontSize / metrics.UnitsPerEm;
        return new CharWidths(average * scale, (xMax - xMin) * scale);
    }

    public double XHeight(double fontSize, FontSpec spec)
    {
        if (fontSize <= 0)
        {
            return 0;
        }

        // Chrome uses the OS/2 sxHeight, or for a font without one the height
        // of its 'x' glyph rounded out to whole pixels.
        var font = GetFont((float)fontSize, spec);
        if (font.XHeight > 0)
        {
            return font.XHeight * font.Size / font.UnitsPerEm;
        }

        var run = ShapeRun("x", font, false, 0);
        if (run.PaintGlyphs is [var glyph, ..])
        {
            var bounds = TextPathRenderer.Outline(run.Faces[glyph.Face], glyph.GlyphId).Bounds;
            if (bounds.Height > 0)
            {
                return Math.Ceiling(-bounds.Top);
            }
        }

        return fontSize * 0.5;
    }

    // Descender is signed (negative below baseline in OpenType) — abs it so
    // it composes additively with ascender. Each metric is rounded to whole
    // pixels on its own, as Chrome does, so a normal line box and its
    // baseline land on the same pixels as Chrome's.
    private static (double Ascent, double Descent, double Leading) ScaledMetrics(Font font)
    {
        var descentUnits = Math.Abs(font.Descender);
        if (font.LineGap == 0 && font.Ascender + descentUnits == font.UnitsPerEm)
        {
            // Match the glyph paths' 26.6 fixed-point grid. Whole-pixel
            // rounding moves the ink away from the edges of a full-em line.
            const double fontGrid = 64;
            var scaledAscent = (double)font.Ascender * font.Size / font.UnitsPerEm;
            var exactAscent = Math.Round(scaledAscent * fontGrid, MidpointRounding.AwayFromZero) / fontGrid;
            return (exactAscent, font.Size - exactAscent, 0);
        }

        var scale = font.Size / font.UnitsPerEm;
        var ascent = Math.Round(font.Ascender * scale, MidpointRounding.AwayFromZero);
        var descent = Math.Round(descentUnits * scale, MidpointRounding.AwayFromZero);
        var leading = Math.Round(font.LineGap * scale, MidpointRounding.AwayFromZero);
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
/// One glyph paint draws: the font's glyph id, the face in <see cref="VelloShapedRun.Faces"/>, and the
/// glyph origin on the baseline in CSS px from the run origin. <see cref="GlyphIndex"/> is the glyph's index
/// in <see cref="ShapedRun.Glyphs"/>.
/// </summary>
internal readonly record struct PaintGlyph(int GlyphIndex, ushort GlyphId, int Face, float X, float Y);

/// <summary>
/// Vello-backed shaped run that carries the positioned glyphs through
/// layout into paint.
/// </summary>
internal sealed class VelloShapedRun : ShapedRun
{
    private readonly bool _disableKerning;
    internal bool? RightToLeft { get; init; }

    public VelloShapedRun(string text, Font font, ShapedGlyph[] glyphs, double advance,
        Font[] faces, PaintGlyph[] paintGlyphs, float[] origins, bool disableKerning, double letterSpacing)
        : base(glyphs, advance)
    {
        Origins = origins;
        Text = text;
        Font = font;
        _disableKerning = disableKerning;
        LetterSpacing = letterSpacing;
        Faces = faces;
        PaintGlyphs = paintGlyphs;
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

    /// <summary>The font glyphs in drawing order, including glyphs without ink.</summary>
    public PaintGlyph[] PaintGlyphs { get; }

    public override ShapedRun WithLetterSpacing(string text, double spacing) => spacing == 0
        ? this
        : VelloTextMeasurer.ShapeRun(Text, Font, _disableKerning, LetterSpacing + spacing, RightToLeft);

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
    {
        var (glyphs, advance) = SliceGlyphs(Glyphs, Advance, startGlyph, endGlyph);
        var start = Math.Clamp(startGlyph, 0, Text.Length);
        var length = Math.Clamp(endGlyph - startGlyph, 0, Text.Length - start);
        var sliceText = Text.Substring(start, length);

        // A slice draws as its own text would: kerning against the glyph before it is dropped.
        var startX = startGlyph < Origins.Length ? Origins[startGlyph] : 0f;
        var origins = Origins.Length == 0
            ? []
            : Origins.AsSpan(Math.Clamp(startGlyph, 0, Origins.Length), Math.Clamp(endGlyph, 0, Origins.Length) - Math.Clamp(startGlyph, 0, Origins.Length)).ToArray();
        for (var i = 0; i < origins.Length; i++)
        {
            origins[i] -= startX;
        }

        var count = 0;
        foreach (var glyph in PaintGlyphs)
        {
            if (glyph.GlyphIndex >= startGlyph && glyph.GlyphIndex < endGlyph)
            {
                count++;
            }
        }

        var paintGlyphs = count == 0 ? [] : new PaintGlyph[count];
        var next = 0;
        foreach (var glyph in PaintGlyphs)
        {
            if (glyph.GlyphIndex >= startGlyph && glyph.GlyphIndex < endGlyph)
            {
                paintGlyphs[next++] = glyph with { GlyphIndex = glyph.GlyphIndex - startGlyph, X = glyph.X - startX };
            }
        }

        return new VelloShapedRun(sliceText, Font, glyphs, advance, Faces, paintGlyphs, origins, _disableKerning, LetterSpacing)
        {
            RightToLeft = RightToLeft,
            GlyphsInSourceOrder = GlyphsInSourceOrder,
        };
    }
}
