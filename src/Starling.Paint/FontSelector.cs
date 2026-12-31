// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Text;
using Starling.Common.Text;
using Starling.Css.FontLoading;
using Starling.Layout.Text;

namespace Starling.Paint;

/// <summary>
/// Resolves a <see cref="FontSpec"/> to a <see cref="Font"/> with
/// the CSS Fonts 4 §5 font matching algorithm. Text measurement, the paint
/// backend and the canvas rasterizer share one selector per set of
/// registered <c>@font-face</c> faces, so layout and paint draw a run with
/// the same face, and its cache keeps one font per request and size.
/// </summary>
internal sealed class FontSelector
{
    // Canvas text can ask for any size; the cache starts again past this.
    private const int MaxCachedFonts = 4096;

    private static readonly FontSelector s_installedOnly = new(registry: null, new Dictionary<string, FontFaceHandle[]>());

    private readonly FontFaceRegistry? _registry;
    private readonly IReadOnlyDictionary<string, FontFaceHandle[]> _webFaces;
    private readonly ConcurrentDictionary<FontCacheKey, Font> _fonts = new();

    internal FontSelector(FontFaceRegistry? registry, IReadOnlyDictionary<string, FontFaceHandle[]> webFaces)
    {
        _registry = registry;
        _webFaces = webFaces;
    }

    /// <summary>The selector for the faces <paramref name="registry"/> holds
    /// now, or for installed fonts only when it is null.</summary>
    public static FontSelector For(FontFaceRegistry? registry) => registry?.Selector ?? s_installedOnly;

    private readonly record struct FontCacheKey(FontSpec Spec, float Size);

    /// <summary>The font for <paramref name="spec"/> at <paramref name="size"/>
    /// CSS px. Code points the font lacks fall back through the rest of the
    /// family list, then to an installed font that has them.</summary>
    public Font Resolve(FontSpec spec, float size)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var key = new FontCacheKey(spec, size);
        if (_fonts.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (_fonts.Count >= MaxCachedFonts)
        {
            _fonts.Clear();
        }

        _registry?.NoteRequested(spec);
        return _fonts.GetOrAdd(key, static (k, self) => self.Create(k.Spec, k.Size), this);
    }

    private Font Create(FontSpec spec, float size)
    {
        if (_registry is not null && _webFaces.Count == 0)
        {
            return s_installedOnly.Resolve(spec, size);
        }

        // The stack belongs to this font even if the caller later changes its list.
        var candidates = Candidates(_webFaces, [.. spec.Families], spec.Selection).ToList();
        // A unicode-range that excludes space still wins for its own characters.
        List<FontFaceHandle>? earlier = null;
        FontFaceHandle? primary = null;
        string? primaryFamily = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Face.Covers(' ') && candidate.Face.Data is not null)
            {
                primary = candidate.Face;
                primaryFamily = candidate.Family;
                break;
            }

            (earlier ??= []).Add(candidate.Face);
        }

        primary ??= LastResort(spec.Selection);

        // Resolving an installed family can read every face in a system font
        // collection. A primary face with all requested glyphs needs none of
        // those later families. Materialize the fallback list on its first use.
        var cssSize = spec.SizeScale > 0 ? (float)(size / spec.SizeScale) : size;
        var chain = new Lazy<FaceChainFallback>(() => new FaceChainFallback([.. candidates], spec, size, cssSize));
        return CreateFace(primary, primaryFamily, spec, size, cp => chain.Value.Resolve(cp), earlier, cssSize, adjust: false);
    }

    // Each family contributes its matching web faces in reverse rule order
    // or one matching installed face. Stop resolving families at the primary.
    private static IEnumerable<(FontFaceHandle Face, string Family)> Candidates(
        IReadOnlyDictionary<string, FontFaceHandle[]> webFamilies, string[] families, FontSelection selection)
    {
        var scratch = new List<FontFaceHandle>();
        foreach (var family in families)
        {
            var name = FontFamilyKey.Normalize(family);
            if (webFamilies.TryGetValue(name, out var webFaces))
            {
                // A family with a registered @font-face face never matches an
                // installed family of the same name.
                scratch.Clear();
                scratch.AddRange(webFaces);
                FontMatcher.Narrow(scratch, selection);
                for (var i = scratch.Count - 1; i >= 0; i--)
                {
                    yield return (scratch[i], name);
                }

                continue;
            }

            if (InstalledMatch(name, selection, scratch) is { } installed)
            {
                yield return (installed, name);
            }
        }
    }

    /// <summary>The face font matching picks for <paramref name="selection"/>
    /// from the installed family <paramref name="name"/>, or from the first
    /// installed family a generic name stands for; null when none is
    /// installed.</summary>
    internal static FontFaceHandle? InstalledMatch(string name, FontSelection selection, List<FontFaceHandle> scratch)
    {
        if (InstalledFace(name, selection, scratch) is { } installed)
        {
            return installed;
        }

        foreach (var substitute in FontResolver.ExpandGeneric(name))
        {
            if (InstalledFace(substitute, selection, scratch) is { } generic)
            {
                return generic;
            }
        }

        return null;
    }

    private static FontFaceHandle? InstalledFace(string name, FontSelection selection, List<FontFaceHandle> scratch)
    {
        if (!InstalledFonts.TryGetFaces(name, out var faces))
        {
            return null;
        }

        // Only the matched face is read; a face that cannot be read is
        // treated as not installed and matching runs again without it.
        List<FontFaceHandle>? unreadable = null;
        while (true)
        {
            scratch.Clear();
            foreach (var face in faces)
            {
                if (unreadable is null || !unreadable.Contains(face))
                {
                    scratch.Add(face);
                }
            }

            FontMatcher.Narrow(scratch, selection);
            if (scratch.Count == 0)
            {
                return null;
            }

            if (scratch[0].Data is not null)
            {
                return scratch[0];
            }

            (unreadable ??= []).Add(scratch[0]);
        }
    }

    private static FontFaceHandle LastResort(FontSelection selection)
    {
        var scratch = new List<FontFaceHandle>();
        if (InstalledFace(InstalledFonts.LastResortFamily, selection, scratch) is { } openSans)
        {
            return openSans;
        }

        foreach (var face in InstalledFonts.AnyFaces())
        {
            if (face.Data is not null)
            {
                return face;
            }
        }

        throw new InvalidOperationException(
            "No fonts available. Starling.Paint.dll must embed at least one TTF/OTF resource.");
    }

    /// <summary>
    /// Creates <paramref name="face"/> at <paramref name="size"/>, with
    /// synthetic bold or slant where the match calls for it (CSS Fonts 4
    /// §2.8), and a variable face moved to the requested axis values. The
    /// requested weight, width and slant are clamped to the face's declared
    /// ranges, then the author's <c>font-variation-settings</c> apply, and
    /// every value is clamped to the font's axis range.
    /// </summary>
    private static Font CreateFace(FontFaceHandle face, string? family, FontSpec spec, float size, Func<int, Font?> fallback,
        List<FontFaceHandle>? earlier, float cssSize, bool adjust)
    {
        var faceSpec = new FontFaceDefaults(face.Settings).Apply(spec);
        if (!faceSpec.NamedAlternates.IsEmpty && family is not null)
        {
            faceSpec = FontFeatures.ApplyAlternates(faceSpec, family);
        }

        var features = faceSpec.Features;
        if (!features.IsEmpty)
        {
            face = OpenTypeAlternates.Select(face, features);
        }

        var fontSize = adjust ? cssSize : size;
        if (face.Settings.Metrics is { SizeAdjust: not 1 } metrics
            && fontSize * metrics.SizeAdjust is >= 0 and <= float.MaxValue and var adjusted)
        {
            fontSize = (float)adjusted;
        }

        var settings = new uint[features.Length * 2];
        for (var i = 0; i < features.Length; i++)
        {
            settings[i * 2] = features[i].Tag;
            settings[i * 2 + 1] = features[i].Index;
        }

        var language = faceSpec.LanguageOverride?.Name ?? string.Empty;
        var font = new Font(face, fontSize, fallback, earlier)
        {
            SyntheticBold = faceSpec.Synthesis.HasFlag(FontSynthesis.Weight) && FontMatcher.NeedsSyntheticBold(face.Traits, faceSpec.Selection),
            SyntheticItalic = faceSpec.Synthesis.HasFlag(FontSynthesis.Style) && FontMatcher.NeedsSyntheticOblique(face.Traits, faceSpec.Selection),
            Variations = Variations(face, faceSpec, fontSize),
            DescriptorMetrics = face.Settings.Metrics,
            FeatureSettings = settings,
            LanguageName = language,
            LanguageBytes = language.Length == 0 ? [] : Encoding.UTF8.GetBytes(language),
            RequestedSize = size,
        };
        return adjust ? Adjust(font, faceSpec, cssSize) : font;
    }

    private static Font Adjust(Font font, FontSpec spec, float cssSize)
    {
        if (spec.SizeAdjustment is not { } adjustment || font.Size <= 0 || cssSize <= 0)
        {
            return font;
        }

        var measure = adjustment.Metric switch
        {
            "ch-width" => ImageSharpTextMeasurer.ShapeRun("0", font, spec.DisableKerning, 0).Advance,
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
        return size is (> 0 and <= float.MaxValue) && (float)size != font.Size ? font.WithSize((float)size) : font;
    }

    private static (uint Tag, float Value)[] Variations(FontFaceHandle face, FontSpec spec, float size)
    {
        var axes = face.Source.Axes;
        if (axes.Length == 0)
        {
            return [];
        }

        var selection = spec.Selection;
        var values = new Dictionary<uint, float>()
        {
            [Tag("wght")] = face.Traits.Weight.Clamp(selection.Weight),
            [Tag("wdth")] = face.Traits.Width.Clamp(selection.Width),
        };
        if (face.Traits.Slope.Kind == FontStyleKind.Oblique && selection.Style.Kind != FontStyleKind.Normal)
        {
            var angle = selection.Style.Kind == FontStyleKind.Oblique ? selection.Style.ObliqueAngle : FontStyleRequest.DefaultObliqueAngle;
            values[Tag("slnt")] = -face.Traits.Slope.Angles.Clamp(angle);
        }

        if (selection.Style.Kind == FontStyleKind.Italic)
        {
            values[Tag("ital")] = 1f;
        }

        if (spec.AutomaticOpticalSize)
        {
            values[Tag("opsz")] = size;
        }

        var defaults = new Dictionary<string, float>(StringComparer.Ordinal);
        new FontFaceDefaults(face.Settings).ApplyVariations(defaults);
        foreach (var (name, value) in defaults)
        {
            if (name.Length == 4)
            {
                values[Tag(name)] = value;
            }
        }

        foreach (var variation in spec.Variations)
        {
            if ((!spec.AutomaticOpticalSize || variation.Tag != "opsz") && variation.Tag is { Length: 4 } tag)
            {
                values[Tag(tag)] = variation.Value;
            }
        }

        var settings = new List<(uint, float)>(axes.Length);
        foreach (var axis in axes)
        {
            if (values.TryGetValue(axis.Tag, out var value))
            {
                settings.Add((axis.Tag, Math.Clamp(value, axis.Min, axis.Max)));
            }
        }

        return [.. settings];

        static uint Tag(string tag) => ((uint)tag[0] << 24) | ((uint)tag[1] << 16) | ((uint)tag[2] << 8) | tag[3];
    }

    /// <summary>
    /// Per-code-point fallback through the faces after the primary one, then
    /// to an installed font. A face is used for a code point in its
    /// <c>unicode-range</c> whose glyph it has.
    /// </summary>
    private sealed class FaceChainFallback((FontFaceHandle Face, string Family)[] faces, FontSpec spec, float size, float cssSize)
    {
        private readonly ConcurrentDictionary<(FontFaceHandle Face, string Family), Font> _fonts = new();
        private readonly ConcurrentDictionary<int, Font?> _resolved = new();

        public Font? Resolve(int codePoint) => _resolved.GetOrAdd(codePoint, static (cp, self) => self.Find(cp), this);

        private Font? Find(int codePoint)
        {
            foreach (var (face, family) in faces)
            {
                if (face.HasGlyph(codePoint))
                {
                    return _fonts.GetOrAdd((face, family), CreateFont);
                }
            }

            return SystemFontFallback.Find(codePoint, spec.Selection) is { } system
                ? _fonts.GetOrAdd((system, string.Empty), CreateFont)
                : null;
        }

        private Font CreateFont((FontFaceHandle Face, string Family) key) =>
            CreateFace(key.Face, key.Family.Length == 0 ? null : key.Family, spec, size, Resolve, earlier: null, cssSize,
                adjust: spec.SizeAdjustment is not null);
    }
}
