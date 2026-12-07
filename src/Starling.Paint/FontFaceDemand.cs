// SPDX-License-Identifier: Apache-2.0
using SixLabors.Fonts.Unicode;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Layout.Text;

namespace Starling.Paint;

/// <summary>
/// Text that draws with <see cref="Spec"/>. <see cref="CodePoints"/> holds
/// the code points the text uses, or is null when they are not known.
/// </summary>
public sealed record FontUse(FontSpec Spec, IReadOnlySet<int>? CodePoints);

/// <summary>
/// Decides which web font faces text needs, with the same family walk and
/// matching <see cref="FontSelector"/> draws with (CSS Fonts 4 §5.2), so a
/// page that uses weights 400 and 700 does not download its 300 face.
/// </summary>
public static class FontFaceDemand
{
    /// <summary>
    /// For each face in <paramref name="faces"/>, true when text in
    /// <paramref name="uses"/> would draw with it. A face is needed when the
    /// matcher picks it for a family that a use reaches and its
    /// <c>unicode-range</c> holds a code point the earlier families left
    /// uncovered; an installed family covers the code points its matched face
    /// has glyphs for. When a use's code points are unknown, the walk stops
    /// at the first family that covers everything: an installed family or a
    /// face with no <c>unicode-range</c>.
    /// </summary>
    public static bool[] Needed<T>(
        IReadOnlyList<T> faces,
        Func<T, string> family,
        Func<T, UnicodeRangeSet?> unicodeRange,
        IEnumerable<FontUse> uses)
        where T : IFontFaceCandidate
    {
        ArgumentNullException.ThrowIfNull(faces);
        ArgumentNullException.ThrowIfNull(family);
        ArgumentNullException.ThrowIfNull(unicodeRange);
        ArgumentNullException.ThrowIfNull(uses);

        var needed = new bool[faces.Count];
        var byFamily = new Dictionary<string, List<IndexedFace>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < faces.Count; i++)
        {
            var name = FontFamilyKey.Normalize(family(faces[i]));
            if (!byFamily.TryGetValue(name, out var list))
            {
                list = [];
                byFamily[name] = list;
            }

            list.Add(new IndexedFace(i, faces[i].Traits));
        }

        if (byFamily.Count == 0)
        {
            return needed;
        }

        var scratch = new List<IndexedFace>();
        var installedScratch = new List<FontFaceHandle>();
        foreach (var use in uses)
        {
            // An installed family matters only when it can cover text ahead of a web face.
            var families = use.Spec.Families;
            var lastWebFamily = families.Count - 1;
            while (lastWebFamily >= 0 && !byFamily.ContainsKey(FontFamilyKey.Normalize(families[lastWebFamily])))
            {
                lastWebFamily--;
            }

            if (lastWebFamily < 0)
            {
                continue;
            }

            HashSet<int>? uncovered = use.CodePoints is null ? null : [.. use.CodePoints];
            for (var familyIndex = 0; familyIndex <= lastWebFamily; familyIndex++)
            {
                var key = FontFamilyKey.Normalize(families[familyIndex]);
                if (!byFamily.TryGetValue(key, out var candidates))
                {
                    if (FontSelector.InstalledMatch(key, use.Spec.Selection, installedScratch) is not { } installed)
                    {
                        continue;
                    }

                    if (uncovered is null || !installed.TryGetFamily(out var installedFamily, out var style))
                    {
                        break;
                    }

                    var font = installedFamily.CreateFont(16f, style);
                    uncovered.RemoveWhere(cp => font.TryGetGlyphId(new CodePoint(cp), out _));
                    if (uncovered.Count == 0)
                    {
                        break;
                    }

                    continue;
                }

                scratch.Clear();
                scratch.AddRange(candidates);
                FontMatcher.Narrow(scratch, use.Spec.Selection);
                var coversAll = false;
                foreach (var match in scratch)
                {
                    var range = unicodeRange(faces[match.Index]);
                    if (uncovered is null)
                    {
                        needed[match.Index] = true;
                        coversAll |= range is null;
                        continue;
                    }

                    if (range is null)
                    {
                        needed[match.Index] |= uncovered.Count > 0;
                        uncovered.Clear();
                        continue;
                    }

                    var removed = uncovered.RemoveWhere(range.Contains);
                    needed[match.Index] |= removed > 0;
                }

                if (coversAll || uncovered is { Count: 0 })
                {
                    break;
                }
            }
        }

        return needed;
    }

    private readonly record struct IndexedFace(int Index, FontFaceTraits Traits) : IFontFaceCandidate;
}
