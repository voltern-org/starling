using Starling.Dom;

namespace Starling.Css.Selectors;

public sealed class SelectorIndex<T>
{
    // Include the candidates needed in quirks mode. The matcher checks
    // the document mode and limits case folding to ASCII.
    private readonly Dictionary<string, List<SelectorIndexEntry<T>>> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<SelectorIndexEntry<T>>> _classes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<SelectorIndexEntry<T>>> _attributes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<SelectorIndexEntry<T>>> _tags = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SelectorIndexEntry<T>> _universal = [];
    // Selectors whose rightmost compound is keyed only by :root, which matches
    // only the document element.
    private readonly List<SelectorIndexEntry<T>> _root = [];
    private int _sequence;

    public void Add(SelectorList selectorList, T value)
    {
        ArgumentNullException.ThrowIfNull(selectorList);
        var selectors = selectorList.Selectors;
        for (var i = 0; i < selectors.Count; i++)
        {
            Add(selectors[i], value);
        }
    }

    public void Add(ComplexSelector selector, T value)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var pseudo = selector.TargetPseudoElement;
        var entry = new SelectorIndexEntry<T>(selector, value, _sequence++, pseudo);

        var compound = selector.RightmostCompound;
        var direct = DirectBucket(compound);
        if (direct.Kind != BucketKind.Universal)
        {
            AddToBucket(direct, entry);
            return;
        }

        var buckets = new List<Bucket>();
        if (!TryAddFunctionalPseudoBuckets(compound, buckets))
        {
            _universal.Add(entry);
            return;
        }

        foreach (var bucket in buckets)
        {
            AddToBucket(bucket, entry);
        }
    }

    public IReadOnlyList<SelectorIndexEntry<T>> GetCandidates(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var results = new List<SelectorIndexEntry<T>>();
        var seen = new HashSet<int>();
        GetCandidates(element, results, seen);
        return results;
    }

    public void GetCandidates(
        Element element,
        List<SelectorIndexEntry<T>> results,
        HashSet<int> seenSequences,
        bool filterPseudoElement = false,
        PseudoElement? pseudoElement = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(seenSequences);

        results.Clear();
        seenSequences.Clear();
        if (_sequence == 0)
        {
            return;
        }

        if (_ids.Count != 0 && element.Id is { Length: > 0 } id && _ids.TryGetValue(id, out var idEntries))
        {
            AddEntries(results, seenSequences, idEntries, filterPseudoElement, pseudoElement);
        }

        if (_classes.Count != 0 && element.ClassesForMatching is { } classes)
        {
            foreach (var className in classes)
            {
                if (_classes.TryGetValue(className, out var classEntries))
                {
                    AddEntries(results, seenSequences, classEntries, filterPseudoElement, pseudoElement);
                }
            }
        }

        if (_attributes.Count != 0 && element.HasAttributes())
        {
            var attributes = element.Attributes;
            for (var i = 0; i < attributes.Count; i++)
            {
                if (_attributes.TryGetValue(attributes[i].LocalName, out var attributeEntries))
                {
                    AddEntries(results, seenSequences, attributeEntries, filterPseudoElement, pseudoElement);
                }
            }
        }

        if (_tags.TryGetValue(element.LocalName, out var tagEntries))
        {
            AddEntries(results, seenSequences, tagEntries, filterPseudoElement, pseudoElement);
        }

        if (_root.Count > 0 && element.OwnerDocument?.DocumentElement == element)
        {
            AddEntries(results, seenSequences, _root, filterPseudoElement, pseudoElement);
        }

        AddEntries(results, seenSequences, _universal, filterPseudoElement, pseudoElement);
        // Each bucket is already in source order.
        for (var i = 1; i < results.Count; i++)
        {
            if (results[i - 1].Sequence > results[i].Sequence)
            {
                results.Sort(static (left, right) => left.Sequence.CompareTo(right.Sequence));
                break;
            }
        }
    }

    private static void AddTo(
        Dictionary<string, List<SelectorIndexEntry<T>>> dictionary,
        string key,
        SelectorIndexEntry<T> entry)
    {
        if (!dictionary.TryGetValue(key, out var entries))
        {
            entries = [];
            dictionary[key] = entries;
        }

        entries.Add(entry);
    }

    private void AddToBucket(Bucket bucket, SelectorIndexEntry<T> entry)
    {
        switch (bucket.Kind)
        {
            case BucketKind.Id:
                AddTo(_ids, bucket.Value!, entry);
                break;
            case BucketKind.Class:
                AddTo(_classes, bucket.Value!, entry);
                break;
            case BucketKind.Attribute:
                AddTo(_attributes, bucket.Value!, entry);
                break;
            case BucketKind.Tag:
                AddTo(_tags, bucket.Value!, entry);
                break;
            case BucketKind.Universal:
                _universal.Add(entry);
                break;
            case BucketKind.Root:
                _root.Add(entry);
                break;
        }
    }

    // Choose the first key of the most selective kind in one pass.
    private static Bucket DirectBucket(CompoundSelector compound)
    {
        var best = Bucket.Universal;
        var simples = compound.SimpleSelectors;
        for (var i = 0; i < simples.Count; i++)
        {
            switch (simples[i])
            {
                case IdSelector id:
                    return new Bucket(BucketKind.Id, id.Id);
                case ClassSelector cls when best.Kind > BucketKind.Class:
                    best = new Bucket(BucketKind.Class, cls.ClassName);
                    break;
                case ClassPrefixSelector when best.Kind > BucketKind.Attribute:
                    best = new Bucket(BucketKind.Attribute, "class");
                    break;
                case AttributeSelector attr when best.Kind > BucketKind.Attribute:
                    best = new Bucket(BucketKind.Attribute, attr.Name);
                    break;
                case TypeSelector type when best.Kind > BucketKind.Tag:
                    best = new Bucket(BucketKind.Tag, type.LocalName);
                    break;
                case PseudoClassSelector { Name: "root" } when best.Kind > BucketKind.Root:
                    best = new Bucket(BucketKind.Root, null);
                    break;
            }
        }
        return best;
    }

    private static bool TryAddFunctionalPseudoBuckets(CompoundSelector compound, List<Bucket> buckets)
    {
        var found = false;
        var simples = compound.SimpleSelectors;
        for (var i = 0; i < simples.Count; i++)
        {
            if (simples[i] is PseudoClassSelector { Name: "is" or "where" or "matches", Argument: SelectorList list })
            {
                found |= TryAddSelectorListBuckets(list, buckets);
            }
            else if (simples[i] is PseudoClassSelector { Name: "heading" })
            {
                // An offset can give any heading a computed level up to nine.
                // Keep the default rules out of the universal bucket.
                foreach (var tag in (ReadOnlySpan<string>)["h1", "h2", "h3", "h4", "h5", "h6"])
                {
                    var bucket = new Bucket(BucketKind.Tag, tag);
                    if (!buckets.Contains(bucket))
                    {
                        buckets.Add(bucket);
                    }
                }
                found = true;
            }
        }
        return found;
    }

    private static bool TryAddSelectorListBuckets(SelectorList list, List<Bucket> buckets)
    {
        var start = buckets.Count;
        var selectors = list.Selectors;
        for (var i = 0; i < selectors.Count; i++)
        {
            var compound = selectors[i].RightmostCompound;
            var bucket = DirectBucket(compound);
            if (bucket.Kind != BucketKind.Universal)
            {
                if (!buckets.Contains(bucket))
                {
                    buckets.Add(bucket);
                }
            }
            else if (!TryAddFunctionalPseudoBuckets(compound, buckets))
            {
                // Every alternative needs a key. Keep keys from earlier pseudos.
                buckets.RemoveRange(start, buckets.Count - start);
                return false;
            }
        }

        return selectors.Count != 0;
    }

    private static void AddEntries(
        List<SelectorIndexEntry<T>> target,
        HashSet<int> seenSequences,
        List<SelectorIndexEntry<T>> entries,
        bool filterPseudoElement,
        PseudoElement? pseudoElement)
    {
        foreach (var entry in entries)
        {
            if (filterPseudoElement && entry.PseudoElementTarget != pseudoElement)
            {
                continue;
            }

            if (seenSequences.Add(entry.Sequence))
            {
                target.Add(entry);
            }
        }
    }

    private enum BucketKind
    {
        Id,
        Class,
        Attribute,
        Tag,
        Root,
        Universal,
    }

    private readonly record struct Bucket(BucketKind Kind, string? Value)
    {
        public static Bucket Universal => new(BucketKind.Universal, null);
    }
}

public sealed record SelectorIndexEntry<T>(
    ComplexSelector Selector,
    T Value,
    int Sequence,
    PseudoElement? PseudoElementTarget = null);
