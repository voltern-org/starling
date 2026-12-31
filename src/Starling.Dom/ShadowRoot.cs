// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>DOM §4.8 <c>ShadowRootMode</c>.</summary>
public enum ShadowRootMode
{
    Open,
    Closed,
}

/// <summary>DOM §4.8 <c>SlotAssignmentMode</c>.</summary>
public enum SlotAssignmentMode
{
    Named,
    Manual,
}

/// <summary>The arguments of DOM §4.9 "attach a shadow root". The caller
/// applies the <c>ShadowRootInit</c> defaults.</summary>
public sealed record ShadowRootInit
{
    internal CustomElementRegistryMode RegistryMode { get; init; }

    public required ShadowRootMode Mode { get; init; }

    public required bool DelegatesFocus { get; init; }

    public required SlotAssignmentMode SlotAssignment { get; init; }

    public required bool Clonable { get; init; }

    public required bool Serializable { get; init; }
}

/// <summary>
/// DOM §4.8 shadow root: the root of a shadow tree. Its host holds it in
/// <see cref="Element.ShadowRoot"/>; it has no parent, so child and ancestor
/// walks stop at the boundary. Walks that must cross use
/// <see cref="Node.ShadowIncludingDescendants"/> or <see cref="FlatTree"/>.
/// </summary>
public sealed class ShadowRoot : DocumentFragment
{
    private SlotAssignments? _assignments;

    internal ShadowRoot(Element host, ShadowRootInit init)
    {
        Host = host;
        RegistryMode = init.RegistryMode;
        Mode = init.Mode;
        DelegatesFocus = init.DelegatesFocus;
        SlotAssignment = init.SlotAssignment;
        Clonable = init.Clonable;
        Serializable = init.Serializable;
        OwnerDocument = host.OwnerDocument;
        SetConnected(host.IsConnectedToDocument);
    }

    public Element Host { get; }

    internal CustomElementRegistryMode RegistryMode { get; set; }

    /// <summary>Counts the moves of the root to another document. A move between a document and the
    /// template contents inside it does not count. Each counted move empties <c>adoptedStyleSheets</c>.</summary>
    internal int DocumentMoves { get; set; }

    /// <summary>DOM "available to element internals": the root was attached
    /// while its host was precustomized or custom.</summary>
    public bool AvailableToElementInternals { get; internal init; }

    /// <summary>Closed mode hides the root from script-facing members only,
    /// such as <see cref="Element.OpenShadowRoot"/>. Engine code sees every
    /// root.</summary>
    public ShadowRootMode Mode { get; }

    public bool DelegatesFocus { get; }

    public SlotAssignmentMode SlotAssignment { get; }

    public bool Clonable { get; }

    public bool Serializable { get; }

    /// <summary>DOM "declarative": the HTML parser attached the root from a
    /// <c>template</c> with <c>shadowrootmode</c>, and no script has taken it
    /// over with <c>attachShadow()</c>.</summary>
    public bool IsDeclarative { get; internal set; }

    /// <summary>The nodes assigned to <paramref name="slot"/>, in tree order
    /// (DOM §4.2.2.3 "find slottables"). Empty when the slot is not the first
    /// slot of its name in this tree.</summary>
    internal IReadOnlyList<Node> AssignedNodes(Element slot) =>
        CurrentAssignments().BySlot.TryGetValue(slot, out var nodes) ? nodes : [];

    /// <summary>The slot <paramref name="slottable"/> is assigned to, or null
    /// (DOM §4.2.2.3 "find a slot").</summary>
    internal Element? AssignedSlot(Node slottable) =>
        CurrentAssignments().SlotOf.GetValueOrDefault(slottable);

    /// <summary>Drops the cached assignments, for a change that is seen before
    /// the document's mutation version advances.</summary>
    internal void ForgetSlotAssignments() => _assignments = null;

    /// <summary>Drops the cached assignments after <c>assign()</c>, which
    /// changes the flat tree without a tree mutation.</summary>
    internal void InvalidateSlotAssignments()
    {
        _assignments = null;
        if (OwnerDocument is { } document)
        {
            document.BumpMutationVersion();
            document.BumpLayoutInvalidationVersion();
            document.BumpRenderInvalidationVersion();
        }
    }

    // The document's mutation version is the dirty flag: every tree or
    // attribute change advances it. A tree without a document has no version,
    // so it is assigned on each read.
    private SlotAssignments CurrentAssignments()
    {
        var document = OwnerDocument;
        var current = _assignments;
        if (current is null
            || document is null
            || !ReferenceEquals(current.Document, document)
            || current.MutationVersion != document.MutationVersion)
        {
            current = Assign(document);

            // Published as one reference, so a concurrent reader sees a
            // complete snapshot.
            _assignments = current;
        }

        return current;
    }

    // DOM §4.2.2.4 "assign slottables for a tree".
    private SlotAssignments Assign(Document? document)
    {
        var bySlot = new Dictionary<Element, List<Node>>(ReferenceEqualityComparer.Instance);
        var slotOf = new Dictionary<Node, Element>(ReferenceEqualityComparer.Instance);

        if (SlotAssignment == SlotAssignmentMode.Manual && Host.FirstChild is not null)
        {
            // A node is in at most one slot's manually assigned nodes.
            foreach (var node in Descendants())
            {
                if (node is not Element slot || !FlatTree.IsSlotElement(slot))
                {
                    continue;
                }

                foreach (var slottable in SlotMembers.ManualAssignments(slot))
                {
                    if (!ReferenceEquals(slottable.ParentNode, Host))
                    {
                        continue;
                    }

                    if (!bySlot.TryGetValue(slot, out var assigned))
                    {
                        assigned = [];
                        bySlot.Add(slot, assigned);
                    }

                    assigned.Add(slottable);
                    slotOf.Add(slottable, slot);
                }
            }
        }
        else if (SlotAssignment == SlotAssignmentMode.Named && Host.FirstChild is not null)
        {
            Dictionary<string, Element>? firstSlotByName = null;
            foreach (var node in Descendants())
            {
                if (node is Element element && FlatTree.IsSlotElement(element))
                {
                    (firstSlotByName ??= new Dictionary<string, Element>(StringComparer.Ordinal))
                        .TryAdd(element.GetAttribute("name") ?? string.Empty, element);
                }
            }

            if (firstSlotByName is not null)
            {
                for (var child = Host.FirstChild; child is not null; child = child.NextSibling)
                {
                    var name = child switch
                    {
                        Element element => element.GetAttribute("slot") ?? string.Empty,
                        Text => string.Empty,
                        _ => null,
                    };
                    if (name is null || !firstSlotByName.TryGetValue(name, out var slot))
                    {
                        continue;
                    }

                    if (!bySlot.TryGetValue(slot, out var assigned))
                    {
                        assigned = [];
                        bySlot.Add(slot, assigned);
                    }

                    assigned.Add(child);
                    slotOf.Add(child, slot);
                }
            }
        }

        return new SlotAssignments(document, document?.MutationVersion ?? 0, bySlot, slotOf);
    }

    // An adopted tree keeps its assignments, so the stamp names the document
    // as well as its version.
    private sealed record SlotAssignments(
        Document? Document,
        int MutationVersion,
        Dictionary<Element, List<Node>> BySlot,
        Dictionary<Node, Element> SlotOf);
}
