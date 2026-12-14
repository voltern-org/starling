// SPDX-License-Identifier: Apache-2.0
using SixLabors.Fonts;

namespace Starling.Paint;

internal static class UIKitFonts
{
    // Use the system font files when the platform matcher cannot resolve fallback glyphs.
    // Adding files by path reads their names. Glyph data loads on first use.
    public static FontFamily[] LoadFallbackFamilies()
    {
        const string directory = "/System/Library/Fonts";
        var fonts = new FontCollection();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var path in Directory.EnumerateFiles(directory, "*", options))
        {
            // Apple's last-resort font maps whole scripts to identical placeholder glyphs.
            if (Path.GetFileName(path).Equals("LastResort.otf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var extension = Path.GetExtension(path);
            try
            {
                if (extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otc", StringComparison.OrdinalIgnoreCase))
                {
                    fonts.AddCollection(path);
                }
                else if (extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                {
                    fonts.Add(path);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Other installed families can still supply the glyph.
            }
        }

        // Prefer system text faces over decorative fonts that cover the same characters.
        return [.. fonts.Families.OrderBy(family => family.Name switch
        {
            ".SF Arabic" or "Hiragino Sans GB" => 0,
            "Geeza Pro" => 1,
            _ => 2,
        })];
    }
}
