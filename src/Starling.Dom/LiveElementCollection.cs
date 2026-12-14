using System.Collections;

namespace Starling.Dom;

internal sealed class LiveElementCollection : IReadOnlyList<Element>
{
    private readonly Document _document;
    private readonly Func<Element, bool> _predicate;
    private int _version = -1;
    private List<Element>? _snapshot;

    public LiveElementCollection(Document document, Func<Element, bool> predicate)
    {
        _document = document;
        _predicate = predicate;
    }

    public int Count => Snapshot().Count;

    public Element this[int index] => Snapshot()[index];

    // A mutation replaces the list. A caller can keep a read-only view of
    // the current items without copying or observing subsequent refreshes.
    internal IReadOnlyList<Element> ReadOnlySnapshot() => Snapshot().AsReadOnly();

    public List<Element>.Enumerator GetEnumerator() => Snapshot().GetEnumerator();

    IEnumerator<Element> IEnumerable<Element>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private List<Element> Snapshot()
    {
        if (_snapshot is not null && _version == _document.MutationVersion)
        {
            return _snapshot;
        }

        var snapshot = new List<Element>();
        for (var node = _document.FirstChild; node is not null; node = node.NextInSubtree(_document))
        {
            if (node is Element element && _predicate(element))
            {
                snapshot.Add(element);
            }
        }

        _snapshot = snapshot;
        _version = _document.MutationVersion;
        return snapshot;
    }
}
