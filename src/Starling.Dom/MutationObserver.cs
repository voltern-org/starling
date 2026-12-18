// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Dom;

public enum ObservedValue
{
    Ignore, Changes, ChangesWithOldValue
}

public sealed class MutationObserverInit
{
    public bool ChildList
    {
        get;
    }
    public ObservedValue Attributes
    {
        get;
    }
    public ObservedValue CharacterData
    {
        get;
    }
    public bool Subtree
    {
        get;
    }
    internal IReadOnlyList<string>? AttributeFilter
    {
        get;
    }

    private MutationObserverInit(bool childList, ObservedValue attributes, ObservedValue characterData, bool subtree, IReadOnlyList<string>? filter)
    {
        ChildList = childList;
        Attributes = attributes;
        CharacterData = characterData;
        Subtree = subtree;
        AttributeFilter = attributes == ObservedValue.Ignore ? null : filter?.ToArray();
    }

    public static MutationObserverInit? Create(bool childList, ObservedValue attributes, ObservedValue characterData, bool subtree, IReadOnlyList<string>? filter) =>
        !childList && attributes == ObservedValue.Ignore && characterData == ObservedValue.Ignore ? null : new(childList, attributes, characterData, subtree, filter);
}

public sealed class MutationObserver(Action<MutationObserver> notify)
{
    private readonly List<MutationRecord> _pending = [];
    // DOM §4.3: a node's registered observer list holds its observers strongly, so an observer that script
    // no longer references keeps observing until it disconnects. A document holds the observers of its nodes.
    private static readonly ConditionalWeakTable<Document, Registrations> DocStates = new();
    private readonly List<Document> _documents = [];

    // Registrations change far less often than the DOM. Publish a new snapshot
    // on registration changes so a notification can safely reenter or disconnect.
    private sealed class Registrations
    {
        private volatile MutationObserver[] _observers = [];

        public void Add(Document doc, MutationObserver observer)
        {
            lock (this)
            {
                if (Array.IndexOf(_observers, observer) >= 0)
                {
                    return;
                }

                if (_observers.Length == 0)
                {
                    doc.AttributeMutated = OnAttributeChanged;
                    doc.ChildListMutated = OnChildListChanged;
                    doc.CharacterDataMutated = OnCharacterDataChanged;
                }

                _observers = [.. _observers, observer];
                observer._documents.Add(doc);
            }
        }

        public void Remove(Document doc, MutationObserver observer)
        {
            lock (this)
            {
                var observers = _observers;
                var index = Array.IndexOf(observers, observer);
                if (index < 0)
                {
                    return;
                }

                _observers = [.. observers.AsSpan(0, index), .. observers.AsSpan(index + 1)];
                if (_observers.Length == 0)
                {
                    if (doc.AttributeMutated?.Target == this)
                    {
                        doc.AttributeMutated = null;
                    }
                    if (doc.ChildListMutated?.Target == this)
                    {
                        doc.ChildListMutated = null;
                    }
                    if (doc.CharacterDataMutated?.Target == this)
                    {
                        doc.CharacterDataMutated = null;
                    }
                }
            }
        }

        private void OnAttributeChanged(Element el, string localName, string? @namespace, string? oldValue)
        {
            foreach (var observer in _observers)
            {
                observer.MaybeQueueAttribute(el, localName, @namespace, oldValue);
            }
        }

        private void OnChildListChanged(Node target, IReadOnlyList<Node>? added, IReadOnlyList<Node>? removed, Node? prev, Node? next)
        {
            foreach (var observer in _observers)
            {
                observer.MaybeQueueChildList(target, added, removed, prev, next);
            }
        }

        private void OnCharacterDataChanged(Node target, CharacterData.PreviousData oldValue)
        {
            foreach (var observer in _observers)
            {
                observer.MaybeQueueCharacterData(target, ref oldValue);
            }
        }
    }

    private readonly List<(Node Target, MutationObserverInit Options)> _observations = new();
    public void Observe(Node target, MutationObserverInit opts)
    {
        if ((target as Document ?? target.OwnerDocument) is { } doc)
        {
            DocStates.GetValue(doc, static _ => new Registrations()).Add(doc, this);
        }
        for (var i = 0; i < _observations.Count; i++)
        {
            if (ReferenceEquals(_observations[i].Target, target))
            {
                _observations[i] = (target, opts);
                return;
            }
        }
        _observations.Add((target, opts));
    }

    public void Disconnect()
    {
        _observations.Clear();
        _pending.Clear();
        foreach (var doc in _documents)
        {
            if (DocStates.TryGetValue(doc, out var registrations))
            {
                registrations.Remove(doc, this);
            }
        }

        _documents.Clear();
    }

    /// <summary>DOM §4.3.4 — queue an attribute MutationRecord on this observer
    /// when one of its observations matches the mutated element (target, or an
    /// ancestor with subtree) and its options select this attribute.</summary>
    private void MaybeQueueAttribute(Element el, string localName, string? @namespace, string? oldValue)
    {
        foreach (var (target, opts) in _observations)
        {
            if (opts.Attributes == ObservedValue.Ignore)
            {
                continue;
            }

            if (!Matches(target, el, opts.Subtree))
            {
                continue;
            }

            // DOM §4.3.2: attributeFilter names attributes in no namespace only.
            if (opts.AttributeFilter is { } f && (@namespace is not null || !f.Contains(localName)))
            {
                continue;
            }

            Enqueue(new MutationRecord.Attribute(el, localName, @namespace, opts.Attributes == ObservedValue.ChangesWithOldValue ? oldValue : null));
            return;
        }
    }

    private void MaybeQueueChildList(Node target, IReadOnlyList<Node>? added, IReadOnlyList<Node>? removed, Node? prev, Node? next)
    {
        foreach (var observation in _observations)
        {
            if (observation.Options.ChildList && Matches(observation.Target, target, observation.Options.Subtree))
            {
                Enqueue(new MutationRecord.Children(target, added ?? [], removed ?? [], prev, next));
                return;
            }
        }
    }

    private void MaybeQueueCharacterData(Node target, ref CharacterData.PreviousData oldValue)
    {
        foreach (var observation in _observations)
        {
            if (observation.Options.CharacterData != ObservedValue.Ignore && Matches(observation.Target, target, observation.Options.Subtree))
            {
                Enqueue(new MutationRecord.Data(target, observation.Options.CharacterData == ObservedValue.ChangesWithOldValue ? oldValue.GetValue() : null));
                return;
            }
        }
    }

    private static bool Matches(Node target, Node node, bool subtree) => ReferenceEquals(target, node) || (subtree && target.Contains(node));

    private void Enqueue(MutationRecord record)
    {
        _pending.Add(record);
        if (_pending.Count == 1)
        {
            notify(this);
        }
    }

    public IReadOnlyList<MutationRecord> TakeRecords()
    {
        var batch = _pending.ToArray();
        _pending.Clear();
        return batch;
    }
}

public abstract record MutationRecord
{
    private MutationRecord(Node target) => Target = target;
    public Node Target
    {
        get;
    }
    public sealed record Children(Node Parent, IReadOnlyList<Node> Added, IReadOnlyList<Node> Removed, Node? Previous, Node? Next) : MutationRecord(Parent);
    public sealed record Attribute(Element Element, string Name, string? Namespace, string? OldValue) : MutationRecord(Element);
    public sealed record Data(Node Node, string? OldValue) : MutationRecord(Node);
}
