// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>
/// Maps each name to the elements of a document tree that a named-property
/// lookup on the document's Window or on the document can return: HTML
/// elements by ID, and HTML <c>embed</c>, <c>form</c>, <c>frame</c>,
/// <c>iframe</c>, <c>img</c> and <c>object</c> elements by <c>name</c>. A name
/// with no entry matches nothing, so a lookup of it never walks the tree.
/// </summary>
/// <remarks>Each entry holds one element directly, or a count per element when
/// several elements or contributions share the name (an <c>img</c> can carry
/// the name as both its ID and its <c>name</c>).</remarks>
internal sealed class DocumentNamedElements
{
    private readonly Dictionary<string, object> _entries = new(StringComparer.Ordinal);

    public static DocumentNamedElements Build(Document document)
    {
        var index = new DocumentNamedElements();
        foreach (var node in document.Descendants())
        {
            if (node is Element element)
            {
                index.AddElement(element);
            }
        }

        return index;
    }

    public bool MayContain(string name) => _entries.ContainsKey(name);

    /// <summary>Grows each time a name gains its first element, so a name
    /// absent before stays absent while this is unchanged.</summary>
    public int AddedNames { get; private set; }

    /// <summary>The indexed elements for <paramref name="name"/>, in no
    /// particular order. Callers check each element's attributes, because an
    /// attribute change reported without its old value leaves a stale entry.</summary>
    public void CollectCandidates(string name, List<Element> into)
    {
        if (!_entries.TryGetValue(name, out var entry))
        {
            return;
        }

        if (entry is Element single)
        {
            into.Add(single);
            return;
        }

        into.AddRange(((Dictionary<Element, int>)entry).Keys);
    }

    /// <summary>The only element indexed for <paramref name="name"/>, or null
    /// when there is none or more than one. The caller checks its attributes,
    /// as for <see cref="CollectCandidates"/>.</summary>
    public Element? SingleCandidate(string name) =>
        _entries.TryGetValue(name, out var entry) ? entry as Element : null;

    /// <summary>Indexes <paramref name="root"/> and its descendants. Shadow
    /// trees are not part of the document tree, so they are skipped.</summary>
    public void AddSubtree(Node root)
    {
        if (root is Element element)
        {
            AddElement(element);
        }

        foreach (var node in root.Descendants())
        {
            if (node is Element descendant)
            {
                AddElement(descendant);
            }
        }
    }

    public void RemoveSubtree(Node root)
    {
        if (root is Element element)
        {
            RemoveElement(element);
        }

        foreach (var node in root.Descendants())
        {
            if (node is Element descendant)
            {
                RemoveElement(descendant);
            }
        }
    }

    public void AttributeChanged(Element element, string localName, string? oldValue, string? newValue)
    {
        if (!Counts(element, localName))
        {
            return;
        }

        Remove(oldValue, element);
        Add(newValue, element);
    }

    /// <summary>Whether <paramref name="root"/> or a descendant would be indexed.</summary>
    public static bool CarriesName(Node root)
    {
        if (root is Element element && CarriesName(element))
        {
            return true;
        }

        foreach (var node in root.Descendants())
        {
            if (node is Element descendant && CarriesName(descendant))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CarriesName(Element element) =>
        element.Namespace == Element.HtmlNamespace
        && (!string.IsNullOrEmpty(element.GetAttributeNS(null, "id"))
            || (Counts(element, "name") && !string.IsNullOrEmpty(element.GetAttributeNS(null, "name"))));

    /// <summary>Whether the <paramref name="attributeLocalName"/> attribute of
    /// <paramref name="element"/> names it for a named-property lookup.</summary>
    public static bool Counts(Element element, string attributeLocalName) =>
        element.Namespace == Element.HtmlNamespace
        && (attributeLocalName == "id"
            || (attributeLocalName == "name" && element.LocalName is "embed" or "form" or "frame" or "iframe" or "img" or "object"));

    private void AddElement(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return;
        }

        Add(element.GetAttributeNS(null, "id"), element);
        if (Counts(element, "name"))
        {
            Add(element.GetAttributeNS(null, "name"), element);
        }
    }

    private void RemoveElement(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return;
        }

        Remove(element.GetAttributeNS(null, "id"), element);
        if (Counts(element, "name"))
        {
            Remove(element.GetAttributeNS(null, "name"), element);
        }
    }

    private void Add(string? name, Element element)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        if (!_entries.TryGetValue(name, out var entry))
        {
            _entries[name] = element;
            AddedNames++;
            return;
        }

        if (entry is Element single)
        {
            var counts = new Dictionary<Element, int>(ReferenceEqualityComparer.Instance) { [single] = 1 };
            counts[element] = counts.GetValueOrDefault(element) + 1;
            _entries[name] = counts;
            return;
        }

        var many = (Dictionary<Element, int>)entry;
        many[element] = many.GetValueOrDefault(element) + 1;
    }

    private void Remove(string? name, Element element)
    {
        if (string.IsNullOrEmpty(name) || !_entries.TryGetValue(name, out var entry))
        {
            return;
        }

        if (entry is Element single)
        {
            if (ReferenceEquals(single, element))
            {
                _entries.Remove(name);
            }

            return;
        }

        var many = (Dictionary<Element, int>)entry;
        if (!many.TryGetValue(element, out var count))
        {
            return;
        }

        if (count > 1)
        {
            many[element] = count - 1;
        }
        else
        {
            many.Remove(element);
        }

        if (many.Count == 0)
        {
            _entries.Remove(name);
        }
        else if (many.Count == 1 && many.First() is { Value: 1 } last)
        {
            _entries[name] = last.Key;
        }
    }
}
