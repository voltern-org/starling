// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.FontLoading;

namespace Starling.Paint;

internal sealed class SystemFontFallback
{
    private readonly FontFaceHandle[][] _families;
    private readonly Lock _gate = new();
    private readonly List<FontFaceHandle[]> _hits = [];

    public static Lazy<SystemFontFallback> Default { get; } = new(() => new(InstalledFonts.SystemFaces));

    public SystemFontFallback(IEnumerable<InstalledFonts.Entry> entries)
    {
        // Prefer text faces over decorative fonts that cover the same characters.
        _families = InstalledFonts.Group(entries).OrderBy(static pair => pair.Key switch
        {
            ".SF Arabic" or "Hiragino Sans GB" or "Segoe UI" or "Noto Sans" or "DejaVu Sans" => 0,
            "Geeza Pro" or "Noto Sans CJK SC" => 1,
            _ => 2,
        }).ThenBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => pair.Value).ToArray();
    }

    public FontFaceHandle? Resolve(int codePoint, FontSelection selection)
    {
        var scratch = new List<FontFaceHandle>();
        lock (_gate)
        {
            foreach (var family in _hits)
            {
                if (Match(family, codePoint, selection, scratch) is { } hit)
                {
                    return hit;
                }
            }
        }

        foreach (var family in _families)
        {
            if (Match(family, codePoint, selection, scratch) is { } match)
            {
                lock (_gate)
                {
                    if (!_hits.Contains(family))
                    {
                        _hits.Add(family);
                    }
                }

                return match;
            }
        }

        return null;
    }

    private static FontFaceHandle? Match(FontFaceHandle[] family, int codePoint, FontSelection selection, List<FontFaceHandle> scratch)
    {
        scratch.Clear();
        scratch.AddRange(family);
        FontMatcher.Narrow(scratch, selection);
        foreach (var face in scratch)
        {
            if (face.HasGlyph(codePoint))
            {
                return face;
            }
        }

        return null;
    }
}
