// SPDX-License-Identifier: Apache-2.0
namespace Starling.Paint;

internal static class MacCatalystFonts
{
    public static IEnumerable<string> Files()
    {
        const string DirectoryName = "/System/Library/Fonts";
        if (!Directory.Exists(DirectoryName))
        {
            return [];
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        return Directory.EnumerateFiles(DirectoryName, "*", options).Where(static path =>
            path.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".otc", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase));
    }
}
