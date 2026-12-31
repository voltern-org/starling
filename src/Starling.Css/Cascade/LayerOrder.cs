namespace Starling.Css.Cascade;

// CSS Cascade 5 §6.4.3. Dotted layer paths in normal cascade order.
// `null`/empty path means "unlayered" — represented by index `UnlayeredIndex`.
public sealed class LayerOrder
{
    public const int UnlayeredIndex = -1;
    private readonly Dictionary<string, int> _paths = new(StringComparer.Ordinal);
    private readonly List<string> _orderedPaths = [];

    internal void Clear()
    {
        _paths.Clear();
        _orderedPaths.Clear();
    }

    public int RegisterLayer(string? dottedPath)
    {
        if (string.IsNullOrEmpty(dottedPath))
        {
            return UnlayeredIndex;
        }

        if (_paths.TryGetValue(dottedPath, out var existing))
        {
            return existing;
        }

        // A new child follows its siblings but precedes its parent's direct
        // declarations. This keeps each subtree contiguous across sheets.
        var position = _orderedPaths.Count;
        for (var i = 0; i <= dottedPath.Length; i++)
        {
            // A serialized identifier can contain an escaped period.
            if (i < dottedPath.Length)
            {
                if (dottedPath[i] == '\\' && i + 1 < dottedPath.Length)
                {
                    i++;
                    continue;
                }

                if (dottedPath[i] != '.')
                {
                    continue;
                }
            }

            var path = dottedPath[..i];
            if (_paths.TryGetValue(path, out var parent))
            {
                position = parent;
                continue;
            }

            _orderedPaths.Insert(position, path);
        }
        for (var i = position; i < _orderedPaths.Count; i++)
        {
            _paths[_orderedPaths[i]] = i;
        }
        return position;
    }

    public int GetIndex(string? dottedPath)
    {
        if (string.IsNullOrEmpty(dottedPath))
        {
            return UnlayeredIndex;
        }

        return _paths.TryGetValue(dottedPath, out var idx) ? idx : UnlayeredIndex;
    }

    public IReadOnlyDictionary<string, int> AllLayers => _paths;

    // Comparator: returns negative if layer `a` is *weaker* (loses) than `b`,
    // positive if stronger, zero if equal. Unlayered is strongest among non-important;
    // for important the caller must invert.
    public static int Compare(string? aPath, int aIndex, string? bPath, int bIndex)
    {
        if (aIndex == bIndex)
        {
            return 0;
        }
        // Unlayered (-1) wins over any layered rule.
        if (aIndex == UnlayeredIndex)
        {
            return 1;
        }

        if (bIndex == UnlayeredIndex)
        {
            return -1;
        }
        return aIndex.CompareTo(bIndex);
    }
}
