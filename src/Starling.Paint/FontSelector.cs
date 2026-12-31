// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Globalization;
using SixLabors.Fonts;
using SixLabors.Fonts.Unicode;
using Starling.Common.Text;
using Starling.Css.FontLoading;
using Starling.Layout.Text;

namespace Starling.Paint;

/// <summary>
/// Resolves a <see cref="FontSpec"/> to a SixLabors <see cref="Font"/> with
/// the CSS Fonts 4 §5 font matching algorithm. Text measurement, the paint
/// backend and the canvas rasterizer share one selector per set of
/// registered <c>@font-face</c> faces, so layout and paint draw a run with
/// the same face, and its cache keeps one font per request and size.
/// </summary>
internal sealed partial class FontSelector
{
    // The outline strength SixLabors.Fonts gives synthetic bold: one 31st of
    // the em (FontGlyphMetrics.SyntheticBoldEmScale, which is internal).
    private const float SyntheticBoldStrokeEm = 1f / 31f;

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
        var candidates = Candidates(_webFaces, [.. spec.Families], spec.Selection);
        // CSS Fonts 4 §5.2: the primary face must cover the space character.
        var earlier = false;
        FontFaceHandle? matched = null;
        string? family = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Face.Covers(' ') && candidate.Face.TryGetFamily(out _, out _))
            {
                (matched, family) = candidate;
                break;
            }
            earlier = true;
        }

        var primary = matched ?? LastResort(spec.Selection);
        var request = spec;
        if (!spec.NamedAlternates.IsEmpty && family is not null)
        {
            spec = FontFeatures.ApplyAlternates(spec, family);
        }
        spec = primary.Defaults?.Apply(spec) ?? spec;
        var font = Instantiate(primary, spec, size);

        // Resolving an installed family can read every face in a system font
        // collection. A primary face with all requested glyphs needs none of
        // those later families. Materialize the fallback list on its first use.
        var fallback = new FaceChainFallback(() =>
        {
            var faces = new List<FontFaceHandle>();
            foreach (var candidate in candidates)
            {
                if (!ReferenceEquals(candidate.Face, primary))
                {
                    faces.Add(candidate.Face);
                }
            }
            return faces;
        });
        var runs = request.SizeScale > 0 && NeedsRuns(request) ? new FontRuns(font, primary, earlier, candidates, fallback, request,
            (float)(size / request.SizeScale)) : null;
        ImageSharpFontLookup.SetShaping(font, spec, fallback, primary.Defaults?.Metrics, runs, size);
        return font;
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

        foreach (var substitute in ImageSharpFontLookup.ExpandGeneric(name))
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

            if (scratch[0].TryGetFamily(out _, out _))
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
            if (face.TryGetFamily(out _, out _))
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
    internal static Font Instantiate(FontFaceHandle face, FontSpec spec, float size)
    {
        if (face.Defaults?.Metrics is { SizeAdjust: not 1 } metrics && size * metrics.SizeAdjust is >= 0 and <= float.MaxValue and var adjusted)
        {
            size = (float)adjusted;
        }

        face.TryGetFamily(out var family, out var ownStyle);
        if (!spec.Features.IsEmpty)
        {
            family = OpenTypeAlternates.Select(face, family, ownStyle, spec.Features);
        }
        var selection = spec.Selection;
        var style = ownStyle;
        var syntheticBold = spec.Synthesis.HasFlag(FontSynthesis.Weight) && FontMatcher.NeedsSyntheticBold(face.Traits, selection);
        if (syntheticBold)
        {
            style |= FontStyle.Bold;
        }

        if (spec.Synthesis.HasFlag(FontSynthesis.Style) && FontMatcher.NeedsSyntheticOblique(face.Traits, selection))
        {
            style |= FontStyle.Italic;
        }

        // SixLabors.Fonts draws a style the family lacks from its face with
        // synthesized bold or oblique.
        var font = family.CreateFont(size, style);
        if (!font.FontMetrics.TryGetVariationAxes(out var axes) || axes.Length == 0)
        {
            if (syntheticBold)
            {
                // The emboldening stroke widens each glyph; the advance grows
                // with it, so layout leaves room for the ink paint draws.
                ImageSharpFontLookup.SetSyntheticBoldTracking(font, SyntheticBoldStrokeEm);
            }

            return font;
        }

        var values = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["wght"] = face.Traits.Weight.Clamp(selection.Weight),
            ["wdth"] = face.Traits.Width.Clamp(selection.Width),
        };
        if (face.Traits.Slope.Kind == FontStyleKind.Oblique && selection.Style.Kind != FontStyleKind.Normal)
        {
            var angle = selection.Style.Kind == FontStyleKind.Oblique ? selection.Style.ObliqueAngle : FontStyleRequest.DefaultObliqueAngle;
            values["slnt"] = -face.Traits.Slope.Angles.Clamp(angle);
        }

        if (selection.Style.Kind == FontStyleKind.Italic)
        {
            values["ital"] = 1f;
        }

        if (spec.AutomaticOpticalSize)
        {
            values["opsz"] = size;
        }
        face.Defaults?.ApplyVariations(values);
        foreach (var variation in spec.Variations)
        {
            if (!spec.AutomaticOpticalSize || variation.Tag != "opsz")
            {
                values[variation.Tag] = variation.Value;
            }
        }

        List<SixLabors.Fonts.FontVariation>? settings = null;
        foreach (var axis in axes.Span)
        {
            var tag = axis.Tag.ToString();
            if (values.TryGetValue(tag, out var value))
            {
                (settings ??= []).Add(new SixLabors.Fonts.FontVariation(tag, Math.Clamp(value, axis.Min, axis.Max)));
            }
        }

        return settings is null ? font : new Font(font, [.. settings]);
    }

    /// <summary>
    /// Per-code-point fallback through the faces after the primary one, then
    /// to an installed font. A face is used for a code point in its
    /// <c>unicode-range</c> whose glyph it has.
    /// </summary>
    private sealed class FaceChainFallback(Func<List<FontFaceHandle>> resolveFaces) : IFontFallbackResolver
    {
        private readonly Lazy<List<FontFaceHandle>> _chain = new(resolveFaces);
        private readonly ConcurrentDictionary<int, FontFamily?> _resolved = new();

        public bool TryResolve(CodePoint codePoint, FontFamily requestedFamily, FontStyle style, CultureInfo? culture, out FontFamily family)
        {
            var chain = _chain.Value;
            if (chain.Count > 0
                && _resolved.GetOrAdd(codePoint.Value, static (cp, faces) => Find(faces, cp), chain) is { } found)
            {
                family = found;
                return true;
            }

            if (ImageSharpFontLookup.SystemFallback is { } system)
            {
                return system.TryResolve(codePoint, requestedFamily, style, culture, out family);
            }

            family = default;
            return false;
        }

        private static FontFamily? Find(List<FontFaceHandle> faces, int codePoint)
        {
            foreach (var face in faces)
            {
                if (face.Covers(codePoint)
                    && face.TryGetFamily(out var family, out var own)
                    && family.CreateFont(16f, own).TryGetGlyphId(new CodePoint(codePoint), out _))
                {
                    return family;
                }
            }

            return null;
        }
    }
}
