using Starling.Dom;
using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

/// <summary>
/// The list of active formatting elements per
/// [HTML §13.2.4.3](https://html.spec.whatwg.org/multipage/parsing.html#the-list-of-active-formatting-elements).
/// Entries are either elements or "markers". The list drives the reconstruction
/// of formatting elements and the adoption agency algorithm.
/// </summary>
internal sealed class ActiveFormattingElements
{
    // Scripts and sanitizers can change the element's attributes. HTML uses the
    // original token for reconstruction and adoption. A null entry is a marker.
    private readonly record struct Entry(Element Element, StartTagToken Token);

    private readonly List<Entry?> _items = [];

    public int Count => _items.Count;
    public Element? this[int i] => _items[i]?.Element;
    public StartTagToken TokenAt(int index) => _items[index]!.Value.Token;

    public void AddMarker() => _items.Add(null);

    /// <summary>§13.2.4.3 "push onto the list of active formatting elements",
    /// including the Noah's Ark clause that caps identical entries at three.
    /// The clause compares the attributes of the tokens, not of the elements.</summary>
    public void Add(Element element, StartTagToken token)
    {
        // Noah's Ark: count entries equal to this one back to the last marker (or
        // the start of the list). If there are already 3, drop the earliest.
        var matchCount = 0;
        var earliestMatch = -1;
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i] is not { } existing)
            {
                break; // marker
            }

            if (string.Equals(existing.Token.Name, token.Name, StringComparison.Ordinal)
                && string.Equals(existing.Element.Namespace, element.Namespace, StringComparison.Ordinal)
                && SameAttributes(existing.Token.Attributes, token.Attributes))
            {
                matchCount++;
                earliestMatch = i;
            }
        }
        if (matchCount >= 3 && earliestMatch >= 0)
        {
            _items.RemoveAt(earliestMatch);
        }

        _items.Add(new Entry(element, token));
    }

    public void Insert(int index, Element element, StartTagToken token) =>
        _items.Insert(index, new Entry(element, token));

    /// <summary>Replaces the element of an entry with a new element for the same token.</summary>
    public void ReplaceAt(int index, Element element) => _items[index] = _items[index]!.Value with { Element = element };

    public void RemoveAt(int index) => _items.RemoveAt(index);

    public bool Remove(Element element)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i]?.Element == element)
            {
                _items.RemoveAt(i);
                return true;
            }
        }
        return false;
    }

    public bool Contains(Element element)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i]?.Element == element)
            {
                return true;
            }
        }

        return false;
    }

    public int IndexOf(Element element)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i]?.Element == element)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>§13.2.4.3 "clear the list of active formatting elements up to the
    /// last marker" — pop entries (including the marker) off the end.</summary>
    public void ClearToLastMarker()
    {
        while (_items.Count > 0)
        {
            var last = _items[^1];
            _items.RemoveAt(_items.Count - 1);
            if (last is null)
            {
                return;
            }
        }
    }

    /// <summary>The last element with the given local name, scanning back no
    /// further than the most recent marker. Used by formatting end tags and the
    /// adoption agency.</summary>
    public Element? LastBeforeMarker(string localName)
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var el = _items[i]?.Element;
            if (el is null)
            {
                return null; // marker
            }

            if (string.Equals(el.LocalName, localName, StringComparison.Ordinal))
            {
                return el;
            }
        }
        return null;
    }

    // The tokenizer drops a duplicate attribute, so equal counts and one-way inclusion mean equal sets.
    private static bool SameAttributes(IReadOnlyList<HtmlAttribute> a, IReadOnlyList<HtmlAttribute> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var attribute in a)
        {
            var found = false;
            foreach (var other in b)
            {
                if (string.Equals(other.Name, attribute.Name, StringComparison.Ordinal))
                {
                    found = string.Equals(other.Value, attribute.Value, StringComparison.Ordinal);
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }
}
