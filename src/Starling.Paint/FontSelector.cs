// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Collections.Frozen;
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

    private static readonly FontSelector s_installedOnly = new(registry: null, FrozenDictionary<string, FontFaceHandle[]>.Empty, SystemFontFallback.Default);

    private readonly FontFaceRegistry? _registry;
    private readonly Lazy<SystemFontFallback> _system;
    private readonly IReadOnlyDictionary<string, FontFaceHandle[]> _webFaces;
    private readonly ConcurrentDictionary<FontCacheKey, Font> _fonts = new();

    internal FontSelector(FontFaceRegistry? registry, IReadOnlyDictionary<string, FontFaceHandle[]> webFaces, Lazy<SystemFontFallback> system)
    {
        _registry = registry;
        _system = system;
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
        // The stack belongs to this font even if the caller later changes its list.
        var candidates = Candidates(_webFaces, [.. spec.Families], spec.Selection);
        // CSS Fonts 4 §5.2: the primary face must cover the space character.
        var earlier = new List<FontFaceHandle>();
        foreach (var candidate in candidates)
        {
            if (candidate.HasGlyph(' '))
            {
                var chain = new FaceChainFallback(earlier, candidate, candidates.Skip(earlier.Count + 1), spec, size, _system);
                return Instantiate(candidate, spec, size, chain.Resolve);
            }

            earlier.Add(candidate);
        }

        var primary = LastResort(spec.Selection);
        return Instantiate(primary, spec, size, new FaceChainFallback(earlier, primary, [], spec, size, _system).Resolve);
    }

    // Each family contributes its matching web faces in reverse rule order
    // or one matching installed face. Stop resolving families at the primary.
    private static IEnumerable<FontFaceHandle> Candidates(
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
                    yield return scratch[i];
                }

                continue;
            }

            if (InstalledMatch(name, selection, scratch) is { } installed)
            {
                yield return installed;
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

        foreach (var substitute in FontLookup.ExpandGeneric(name))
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

            if (scratch[0].Source is not null)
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
            if (face.Source is not null)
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
    private static Font Instantiate(FontFaceHandle face, FontSpec spec, float size, Func<int, Font?>? fallback)
    {
        var source = face.Source!;
        var axes = source.Description.Axes;
        IReadOnlyDictionary<string, float> variations = axes.Length == 0 ? FrozenDictionary<string, float>.Empty : Variations(face, spec, axes);
        return new Font(source, size, variations)
        {
            SyntheticBold = spec.Synthesis.HasFlag(FontSynthesis.Weight) && FontMatcher.NeedsSyntheticBold(face.Traits, spec.Selection),
            SyntheticOblique = spec.Synthesis.HasFlag(FontSynthesis.Style) && FontMatcher.NeedsSyntheticOblique(face.Traits, spec.Selection)
                && !variations.ContainsKey("ital"),
            Fallback = fallback,
        };
    }

    private static Dictionary<string, float> Variations(FontFaceHandle face, FontSpec spec, SfntFaces.Axis[] axes)
    {
        var selection = spec.Selection;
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

        foreach (var variation in spec.Variations)
        {
            values[variation.Tag] = variation.Value;
        }

        var settings = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var axis in axes)
        {
            if (values.TryGetValue(axis.Tag, out var value))
            {
                settings[axis.Tag] = axis.Range.Clamp(value);
            }
        }

        return settings;
    }

    /// <summary>
    /// Per-code-point fallback through all faces in CSS order, then
    /// to an installed font. A face is used for a code point in its
    /// <c>unicode-range</c> whose glyph it has.
    /// </summary>
    private sealed class FaceChainFallback(List<FontFaceHandle> earlier, FontFaceHandle primary,
        IEnumerable<FontFaceHandle> later, FontSpec spec, float size, Lazy<SystemFontFallback> system)
    {
        private readonly Lazy<FontFaceHandle[]> _later = new(() => later.ToArray());
        private readonly ConcurrentDictionary<int, Font?> _resolved = new(concurrencyLevel: 1, capacity: 31);
        private readonly ConcurrentDictionary<FontFaceHandle, Font> _instances = new(concurrencyLevel: 1, capacity: 3);

        public Font? Resolve(int codePoint) => _resolved.GetOrAdd(codePoint, static (cp, self) => self.Find(cp), this);

        private Font? Find(int codePoint)
        {
            foreach (var face in earlier)
            {
                if (face.HasGlyph(codePoint))
                {
                    return Instance(face);
                }
            }

            if (primary.HasGlyph(codePoint))
            {
                return null;
            }

            foreach (var face in _later.Value)
            {
                if (face.HasGlyph(codePoint))
                {
                    return Instance(face);
                }
            }

            return system.Value.Resolve(codePoint, spec.Selection) is { } match ? Instance(match) : null;
        }

        private Font Instance(FontFaceHandle face) => _instances.GetOrAdd(face,
            static (handle, state) => Instantiate(handle, state.spec, state.size, null), (spec, size));
    }
}
