// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.FontLoading;

namespace Starling.Paint;

internal static class SystemFontFallback
{
    public static FontFaceHandle? Find(int codePoint, FontSelection selection)
    {
        var matches = new List<FontFaceHandle>();
        foreach (var family in InstalledFonts.FallbackFamilies)
        {
            matches.Clear();
            foreach (var face in family)
            {
                if (face.MayContain(codePoint))
                {
                    matches.Add(face);
                }
            }

            FontMatcher.Narrow(matches, selection);
            foreach (var face in matches)
            {
                if (face.HasGlyph(codePoint))
                {
                    return face;
                }
            }
        }

        return null;
    }
}
