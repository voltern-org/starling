// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Text;
using SixLabors.Fonts;
using SixLabors.Fonts.Unicode;
using Starling.Common.Text;
using Starling.Layout.Text;

namespace Starling.Paint;

internal sealed partial class FontSelector
{
    private bool NeedsRuns(FontSpec request)
    {
        if (request.SizeAdjustment is not null || !request.NamedAlternates.IsEmpty)
        {
            return true;
        }
        if (_webFaces.Count == 0)
        {
            return false;
        }

        foreach (var name in request.Families)
        {
            if (_webFaces.TryGetValue(FontFamilyKey.Normalize(name), out var faces))
            {
                foreach (var face in faces)
                {
                    if (face.Defaults is not null || face.UnicodeRange is { Ranges: not [(0, 0x10FFFF)] })
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    // The fallback API can change a family, but it cannot supply a size
    // or limit coverage of a primary face. Apply those choices as runs
    // before shaping so the measured advances and the painted ink agree.
    internal sealed class FontRuns(
        Font primaryFont,
        FontFaceHandle primary,
        bool earlier,
        IEnumerable<(FontFaceHandle Face, string Family)> candidates,
        IFontFallbackResolver fallback,
        FontSpec request,
        float cssSize)
    {
        private readonly ConcurrentDictionary<int, Font> _glyphs = new();
        private readonly ConcurrentDictionary<FontFaceHandle, Font> _faces = new();
        private readonly ConcurrentDictionary<FontFamily, Font> _system = new();
        private FontStyle SystemStyle => (primaryFont.IsBold ? FontStyle.Bold : FontStyle.Regular)
            | (primaryFont.IsItalic ? FontStyle.Italic : FontStyle.Regular);

        internal void Apply(TextOptions options, string text, bool spaced)
        {
            var current = primaryFont;
            List<TextRun>? runs = null;
            int start = 0, index = 0;
            for (var offset = 0; offset < text.Length; offset = GraphemeBreaks.Next(text, offset), index++)
            {
                var code = Rune.TryGetRuneAt(text, offset, out var rune) ? rune.Value : Rune.ReplacementChar.Value;
                var font = !earlier && primary.Covers(code) && primaryFont.TryGetGlyphId(new CodePoint(code), out _)
                    ? primaryFont : _glyphs.GetOrAdd(code, static (cp, self) => self.Resolve(cp), this);
                if (!ReferenceEquals(font, current))
                {
                    runs ??= [];
                    if (index > start)
                    {
                        runs.Add(ImageSharpFontLookup.Run(current, start, index, spaced));
                    }
                    current = font;
                    start = index;
                }
            }

            if (runs is not null)
            {
                runs.Add(ImageSharpFontLookup.Run(current, start, index, spaced));
                options.TextRuns = runs;
            }
        }

        private Font Resolve(int code)
        {
            var point = new CodePoint(code);
            foreach (var (face, name) in candidates)
            {
                if (!face.Covers(code) || !face.TryGetFamily(out var family, out var style))
                {
                    continue;
                }

                if (ReferenceEquals(face, primary))
                {
                    if (primaryFont.TryGetGlyphId(point, out _))
                    {
                        return primaryFont;
                    }
                    continue;
                }

                if (family.CreateFont(16f, style).TryGetGlyphId(point, out _))
                {
                    return _faces.GetOrAdd(face, static (item, state) => state.Self.Create(item, state.Name), (Self: this, Name: name));
                }
            }

            if (ImageSharpFontLookup.SystemFallback is { } system
                && system.TryResolve(point, primaryFont.Family, SystemStyle, null, out var resolved))
            {
                return _system.GetOrAdd(resolved, static (family, self) => self.SystemFont(family), this);
            }

            var last = LastResort(request.Selection);
            return _faces.GetOrAdd(last, static (face, self) => self.Create(face, string.Empty), this);
        }

        private Font Create(FontFaceHandle face, string family)
        {
            var spec = request.NamedAlternates.IsEmpty ? request : FontFeatures.ApplyAlternates(request, family);
            spec = face.Defaults?.Apply(spec) ?? spec;
            var font = Adjust(Instantiate(face, spec, cssSize));
            ImageSharpFontLookup.SetShaping(font, spec, fallback, face.Defaults?.Metrics);
            return font;
        }

        private Font SystemFont(FontFamily family)
        {
            var font = Adjust(family.CreateFont(cssSize, SystemStyle));
            ImageSharpFontLookup.SetShaping(font, request, fallback);
            return font;
        }

        private Font Adjust(Font font)
        {
            if (request.SizeAdjustment is not { } adjustment || font.Size <= 0 || cssSize <= 0)
            {
                return font;
            }

            var measure = adjustment.Metric switch
            {
                "ch-width" => TextMeasurer.MeasureAdvance("0", new TextOptions(font)).Width,
                "cap-height" => ImageSharpTextMeasurer.FontUnitMetrics(font).Cap,
                "ic-width" => ImageSharpTextMeasurer.FontUnitMetrics(font).IcWidth,
                "ic-height" => ImageSharpTextMeasurer.FontUnitMetrics(font).IcHeight,
                _ => ImageSharpTextMeasurer.XHeight(font),
            };
            var scale = measure > 0 ? adjustment.Ratio / (measure / cssSize) : 1;
#if STARLING_BLOOD_ENGINE
            Span<double> values = [cssSize, measure, adjustment.Ratio];
            if (Starling.Codecs.BloodNative.TryCssFontAdjust(values, 0))
            {
                scale = values[1];
            }
#endif
            var size = font.Size * scale;
            if (size is not (> 0 and <= float.MaxValue) || (float)size == font.Size)
            {
                return font;
            }

            var adjusted = new Font(font, (float)size);
            if (ImageSharpFontLookup.SyntheticBoldTracking(font) is > 0 and var tracking)
            {
                ImageSharpFontLookup.SetSyntheticBoldTracking(adjusted, tracking);
            }
            return adjusted;
        }
    }
}
