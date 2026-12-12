using System.Collections.Frozen;

namespace Starling.Paint;

/// <summary>
/// Identifies the font environment shared by layout and paint.
/// </summary>
public sealed class FontResolver : IDisposable
{
    public static readonly FontResolver Default = new();

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
    }

    /// <summary>
    /// Iterates the candidate families for the given CSS font-family list,
    /// expanding generic keywords (<c>serif</c>, <c>sans-serif</c>,
    /// <c>monospace</c>, etc.) into ordered platform fallbacks.
    /// </summary>
    internal static IEnumerable<string> ExpandFamilies(IReadOnlyList<string> families)
    {
        foreach (var family in families)
        {
            yield return family;
            foreach (var sub in FontLookup.ExpandGeneric(family))
            {
                yield return sub;
            }
        }
    }

}

internal static class FontLookup
{
    private static readonly FrozenDictionary<string, string[]> s_generics = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["serif"] = ["Times New Roman", "Times", "Georgia", "Liberation Serif", "DejaVu Serif", "Noto Serif"],
        ["sans-serif"] = ["Helvetica Neue", "Helvetica", "Arial", "Inter", "Liberation Sans", "DejaVu Sans", "Segoe UI", "Noto Sans", "Verdana"],
        ["monospace"] = ["Menlo", "Monaco", "SF Mono", "Courier New", "Courier", "Liberation Mono", "DejaVu Sans Mono", "Consolas", "Noto Sans Mono"],
        ["cursive"] = ["Snell Roundhand", "Apple Chancery", "Comic Sans MS", "Brush Script MT"],
        ["fantasy"] = ["Papyrus", "Impact", "Herculanum"],
        ["system-ui"] = ["-apple-system", "system-ui", "SF Pro Text", "Helvetica Neue", "Segoe UI", "Roboto"],
        ["ui-serif"] = ["-apple-system", "Times New Roman", "Times"],
        ["ui-monospace"] = ["Menlo", "SF Mono", "Consolas"],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static string[] ExpandGeneric(string family) => s_generics.TryGetValue(
        family.Equals("ui-sans-serif", StringComparison.OrdinalIgnoreCase) ? "system-ui" : family, out var names) ? names : [];
}
