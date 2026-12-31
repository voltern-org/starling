// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>
/// Marks the retained styles of a <see cref="CascadeCache"/> that one batch of
/// changes can alter, from what the selectors of the attached sheets test. A
/// marked element matches its selectors again at its next cascade. An element
/// whose parent style changed restyles through inheritance without a mark.
/// </summary>
/// <remarks>
/// Where the index cannot place a change precisely, the invalidator marks the
/// smallest safe superset, a subtree or the document, and counts it.
/// </remarks>
internal sealed class StyleInvalidator(SelectorDependencies dependencies, CascadeCache cache, StyleWorkCounter counter)
{
    private static readonly string[] s_formValuePseudoClasses =
        ["valid", "invalid", "user-valid", "user-invalid", "in-range", "out-of-range", "placeholder-shown"];

    // Pseudo-classes whose match follows another element's attributes or state.
    private static readonly string[] s_crossElementFormPseudoClasses =
        ["valid", "invalid", "user-valid", "user-invalid", "default", "checked", "indeterminate"];

    private static readonly string[] s_linkPseudoClasses = ["link", "any-link", "local-link", "visited"];

    // Subtree, Descendants and Evict walk with _walk and only mark; the
    // anchor walk can start subtree walks, so it has its own stack.
    private readonly Stack<Node> _walk = new();
    private readonly Stack<Node> _anchorWalk = new();
    private HashSet<Element>? _slotHosts;
    private HashSet<Element>? _automaticDirections;
    private bool _document;

    /// <summary>Whether a selector or style reads attributes through <c>attr()</c>.</summary>
    public bool UsesAttr { get; init; }

    /// <summary>Whether a selector reads the <c>style</c> attribute.</summary>
    public bool ReadsStyleAttribute { get; init; }

    public void Apply(StyleChange change)
    {
        if (_document)
        {
            return;
        }

        switch (change)
        {
            case InlineStyleChange write:
                Mark(write.Element);
                if (ReadsStyleAttribute)
                {
                    Key(write.Element, SelectorKeyKind.Attribute, "style");
                }

                break;
            case AttributeChange write:
                Attribute(write.Element, write.Name, write.OldValue);
                break;
            case CustomElementStateChange state:
                Key(state.Element, SelectorKeyKind.PseudoClass, "defined");
                break;
            case StatePseudoClassChange pseudo:
                StatePseudoClass(pseudo.Element, pseudo.PseudoClass);
                break;
            case ChildInsertedChange inserted:
                Evict(inserted.Child);
                ChildList(inserted.Parent);
                CarriedState(inserted.Child, inserted.Parent);
                break;
            case ChildRemovedChange removed:
                Evict(removed.Child);
                ChildList(removed.Parent);
                CarriedState(removed.Child, removed.Parent);
                break;
            case TextChange { Text: var text, WasEmpty: var wasEmpty }:
                DirectionFromText(text.ParentNode);
                if (text.ParentNode is Element holder && dependencies.UsesEmpty && wasEmpty != (text.Data.Length == 0))
                {
                    Key(holder, SelectorKeyKind.PseudoClass, "empty");
                }

                break;
            case FlatTreeChange flat:
                Subtree(flat.Host);
                break;
            default:
                Document();
                break;
        }
    }

    /// <summary>Marks the elements whose pseudo-class matches can differ
    /// between <paramref name="before"/> and <paramref name="after"/>.
    /// <paramref name="document"/> supplies the focus a state without its own
    /// focused element falls back to.</summary>
    public void Interaction(InteractionState before, InteractionState after, Document? document)
    {
        if (!ReferenceEquals(before.Hovered, after.Hovered))
        {
            Flips(ParentChain(before.Hovered), ParentChain(after.Hovered), "hover");
        }

        if (!ReferenceEquals(before.Active, after.Active))
        {
            Flips(ActiveSet(before.Active), ActiveSet(after.Active), "active");
        }

        if (!ReferenceEquals(before.Focused, after.Focused) || before.FocusVisible != after.FocusVisible)
        {
            var fallback = document?.FocusedElement;
            foreach (var focused in (ReadOnlySpan<Element?>)[before.Focused, after.Focused, fallback])
            {
                if (focused is not null)
                {
                    Focus(focused);
                }
            }
        }

        if (!ReferenceEquals(before.Target, after.Target))
        {
            foreach (var target in (ReadOnlySpan<Element?>)[before.Target, after.Target])
            {
                if (target is null)
                {
                    continue;
                }

                Key(target, SelectorKeyKind.PseudoClass, "target");
                foreach (var element in ParentChain(target))
                {
                    Key(element, SelectorKeyKind.PseudoClass, "target-within");
                }
            }
        }
    }

    /// <summary>Marks <paramref name="root"/> and its shadow-including descendants.</summary>
    public void Subtree(Element root)
    {
        _walk.Push(root);
        while (_walk.TryPop(out var node))
        {
            if (node is Element element)
            {
                cache.MarkDirty(element);
                if (element.ShadowRoot is { } shadow)
                {
                    _walk.Push(shadow);
                }

                if (dependencies.UsesSlotted)
                {
                    AssignedElements(element);
                }
            }

            for (var child = node.FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is Element)
                {
                    _walk.Push(child);
                }
            }
        }
    }

    public void Document()
    {
        if (!_document)
        {
            _document = true;
            counter.DocumentFallback();
            cache.MarkAllDirty();
        }
    }

    private void Mark(Element element) => cache.MarkDirty(element);

    // The elements whose style a change of the named key on element can alter.
    private void Key(Element element, SelectorKeyKind kind, string name)
    {
        if (_document)
        {
            return;
        }

        if (dependencies.UsesHasSlottedFilter)
        {
            SlotQueries(element.ParentNode);
        }

        if (kind == SelectorKeyKind.PseudoClass && dependencies.TestsPartState(name) && element.HasAttribute("part"))
        {
            Mark(element);
        }

        if (dependencies.InHas(kind, name))
        {
            HasAnchors(element, includeSubtree: true);
        }

        if (dependencies.InSibling(kind, name))
        {
            counter.SubtreeFallback();
            ParentSubtree(element);
            return;
        }

        if (dependencies.Key(kind, name) is not { } key)
        {
            return;
        }

        foreach (var compound in key.Self)
        {
            if (SelectorDependencies.MayMatchExcept(element, compound, kind, name))
            {
                Mark(element);
                ShadowPseudoElementSubjects(element, compound);
            }
        }

        List<Selectors.CompoundSelector>? subjects = null;
        foreach (var (compound, subject) in key.Descendants)
        {
            if (!SelectorDependencies.MayMatchExcept(element, compound, kind, name))
            {
                continue;
            }

            if (subject is null)
            {
                counter.SubtreeFallback();
                Subtree(element);
                return;
            }

            subjects ??= [];
            if (!subjects.Contains(subject))
            {
                subjects.Add(subject);
            }
        }

        if (subjects is not null)
        {
            Descendants(element, subjects);
        }
    }

    // Marks the shadow-including descendants of root that may match a subject.
    private void Descendants(Element root, List<Selectors.CompoundSelector> subjects)
    {
        PushChildren(_walk, root);
        while (_walk.TryPop(out var node))
        {
            if (node is Element element)
            {
                foreach (var subject in subjects)
                {
                    if (SelectorDependencies.MayMatchStatic(element, subject))
                    {
                        Mark(element);
                        ShadowPseudoElementSubjects(element, subject);
                    }
                }

                PushChildren(_walk, element);
            }
        }
    }

    // A ::slotted() or ::part() compound that matches element styles the
    // elements assigned to it as a slot, or the parts of its shadow tree.
    private void ShadowPseudoElementSubjects(Element element, Selectors.CompoundSelector compound)
    {
        foreach (var simple in compound.SimpleSelectors)
        {
            switch (simple)
            {
                case Selectors.SlottedSelector:
                    AssignedElements(element);
                    return;
                case Selectors.PartSelector when element.ShadowRoot is { } shadow:
                    Parts(shadow);
                    return;
            }
        }
    }

    private void AssignedElements(Element slot)
    {
        if (!FlatTree.IsSlotElement(slot) || slot.GetRootNode(default) is not ShadowRoot root)
        {
            return;
        }

        foreach (var node in root.AssignedNodes(slot))
        {
            switch (node)
            {
                case Element assigned when FlatTree.IsSlotElement(assigned):
                    Mark(assigned);
                    AssignedElements(assigned);
                    break;
                case Element assigned:
                    Mark(assigned);
                    break;
            }
        }
    }

    // Marks the elements of a shadow tree, and of the shadow trees inside
    // it, that carry a part name.
    private void Parts(ShadowRoot shadow)
    {
        var stack = new Stack<Node>();
        stack.Push(shadow);
        while (stack.TryPop(out var node))
        {
            if (node is Element element)
            {
                if (element.HasAttribute("part"))
                {
                    Mark(element);
                }

                if (element.ShadowRoot is { } inner)
                {
                    stack.Push(inner);
                }
            }

            for (var child = node.FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is Element)
                {
                    stack.Push(child);
                }
            }
        }
    }

    private static void PushChildren(Stack<Node> stack, Element element)
    {
        if (element.ShadowRoot is { } shadow)
        {
            for (var child = shadow.FirstChild; child is not null; child = child.NextSibling)
            {
                stack.Push(child);
            }
        }

        for (var child = element.FirstChild; child is not null; child = child.NextSibling)
        {
            stack.Push(child);
        }
    }

    private void ParentSubtree(Element element)
    {
        switch (element.ParentNode)
        {
            case Element parent:
                Subtree(parent);
                break;
            case ShadowRoot shadow:
                Subtree(shadow.Host);
                break;
            default:
                Subtree(element);
                break;
        }
    }

    // A :has() anchor reads its descendants and, through + or ~, its later
    // siblings and their descendants. So an anchor whose match a change at
    // element can flip is an inclusive ancestor of element, an earlier sibling
    // of one when an argument reads siblings, or, when the change can reach
    // element's descendants, inside element's subtree.
    private void HasAnchors(Node node, bool includeSubtree)
    {
        if (dependencies.UsesNestedHas)
        {
            Document();
            return;
        }

        var siblings = dependencies.UsesHasSiblings;
        for (Node? n = node; n is not null; n = n.ParentNode ?? (n as ShadowRoot)?.Host)
        {
            for (var sibling = n; sibling is not null; sibling = siblings ? sibling.PreviousSibling : null)
            {
                if (sibling is Element candidate)
                {
                    Anchor(candidate);
                }
            }
        }

        if (includeSubtree && node is Element root)
        {
            PushChildren(_anchorWalk, root);
            while (_anchorWalk.TryPop(out var descendant))
            {
                if (descendant is Element element)
                {
                    Anchor(element);
                    PushChildren(_anchorWalk, element);
                }
            }
        }
    }

    private void Anchor(Element element)
    {
        switch (dependencies.AnchorReachFor(element))
        {
            case AnchorReach.Self:
                Mark(element);
                break;
            case AnchorReach.Subtree:
                Subtree(element);
                break;
            case AnchorReach.ParentSubtree:
                ParentSubtree(element);
                break;
        }
    }

    private void Attribute(Element element, string name, string? oldValue)
    {
        // attr() reads any attribute of its own element, and the cascade reads
        // a presentation attribute as a declaration.
        if (UsesAttr || StyleEngine.IsPresentationAttribute(element, name)
            || Cssom.InlineStyleDeclaration.ReadsAttributes(element))
        {
            Mark(element);
        }
        if (UsesAttr && dependencies.UsesParts && element.ShadowRoot is { } shadow)
        {
            Parts(shadow);
        }

        var (self, descendants) = PresentationalHints.Reach(element, name);
        if (descendants)
        {
            Subtree(element);
        }
        else if (self)
        {
            Mark(element);
        }

        switch (name)
        {
            case "class":
                ClassTokens(element, oldValue);
                break;
            case "id":
                if (oldValue is not null)
                {
                    Key(element, SelectorKeyKind.Id, oldValue);
                }

                if (element.GetAttributeNS(null, "id") is { } id)
                {
                    Key(element, SelectorKeyKind.Id, id);
                }

                // A form's id decides which controls name it in their form attribute.
                if (element is { LocalName: "form", Namespace: Element.HtmlNamespace })
                {
                    FormAttribute(element);
                }

                break;
            case "href":
                foreach (var pseudo in s_linkPseudoClasses)
                {
                    Key(element, SelectorKeyKind.PseudoClass, pseudo);
                }

                break;
            case "open":
                Key(element, SelectorKeyKind.PseudoClass, "open");
                break;
            case "part" when dependencies.UsesParts:
                Mark(element);
                break;
            case "exportparts" when dependencies.UsesParts && element.ShadowRoot is { } exporting:
                Parts(exporting);
                break;
            case "dir":
                // Setting or removing dir also changes whether this text
                // contributes to an ancestor's automatic direction.
                DirectionFromText(element.ParentNode);
                InheritedState(element, ["dir"]);
                break;
            case "lang":
                InheritedState(element, [name]);
                break;
            case "contenteditable":
                InheritedState(element, ["read-only", "read-write"]);
                break;
            case "headingoffset" or "headingreset":
                InheritedState(element, ["heading"]);
                break;
            default:
                if (name is "type" or "value" && element is { Namespace: Element.HtmlNamespace, LocalName: "input" }
                    && (name == "type" || HtmlDirectionality.UsesAutomatic(element)))
                {
                    InheritedState(element, ["dir"]);
                }
                if (SelectorDependencies.IsPseudoClassAttribute(name))
                {
                    FormAttribute(element);
                }

                break;
        }

        Key(element, SelectorKeyKind.Attribute, name);
    }

    // The nearest independent direction boundary consumes the text.
    // A light subtree can also contribute to a slot with dir=auto.
    private void DirectionFromText(Node? parent)
    {
        if (!dependencies.UsesPseudoClass("dir"))
        {
            return;
        }
        for (var element = parent as Element; element is not null; element = element.ParentNode as Element)
        {
            if (element.ShadowRoot is not null && (_slotHosts ??= []).Add(element))
            {
                counter.SubtreeFallback();
                Subtree(element);
            }
            if (HtmlDirectionality.UsesAutomatic(element))
            {
                if ((_automaticDirections ??= []).Add(element))
                {
                    InheritedState(element, ["dir"]);
                }
                break;
            }
            if (HtmlDirectionality.ExcludesText(element))
            {
                break;
            }
        }
    }

    private void InheritedState(Element element, ReadOnlySpan<string> names)
    {
        var used = false;
        var anchors = false;
        var siblings = false;
        foreach (var name in names)
        {
            used |= dependencies.UsesPseudoClass(name);
            anchors |= dependencies.InHas(SelectorKeyKind.PseudoClass, name);
            siblings |= dependencies.InSibling(SelectorKeyKind.PseudoClass, name);
        }
        if (!used)
        {
            return;
        }

        // The subtree already includes descendant anchors and their siblings.
        // Ancestors and siblings of the changed element can lie outside it.
        if (anchors)
        {
            HasAnchors(element, includeSubtree: false);
        }
        counter.SubtreeFallback();
        if (siblings)
        {
            ParentSubtree(element);
        }
        else
        {
            Subtree(element);
        }
    }

    // A form control attribute can change the control's own pseudo-classes,
    // those of a fieldset's descendants, and those of its form and radio group.
    private void FormAttribute(Element element)
    {
        foreach (var pseudo in s_crossElementFormPseudoClasses)
        {
            if (dependencies.UsesPseudoClass(pseudo))
            {
                Document();
                return;
            }
        }

        counter.SubtreeFallback();
        Subtree(element);
    }

    private void ClassTokens(Element element, string? oldValue)
    {
        var now = element.GetAttribute("class").AsSpan();
        var before = oldValue.AsSpan();
        foreach (var range in before.SplitAny(" \t\n\f\r"))
        {
            var token = before[range];
            if (!token.IsEmpty && !ContainsToken(now, token))
            {
                Key(element, SelectorKeyKind.Class, token.ToString());
            }
        }

        foreach (var range in now.SplitAny(" \t\n\f\r"))
        {
            var token = now[range];
            if (!token.IsEmpty && !ContainsToken(before, token))
            {
                Key(element, SelectorKeyKind.Class, token.ToString());
            }
        }
    }

    private static bool ContainsToken(ReadOnlySpan<char> list, ReadOnlySpan<char> token)
    {
        foreach (var range in list.SplitAny(" \t\n\f\r"))
        {
            if (list[range].SequenceEqual(token))
            {
                return true;
            }
        }

        return false;
    }

    private void StatePseudoClass(Element element, ElementStatePseudoClass pseudoClass)
    {
        switch (pseudoClass)
        {
            case ElementStatePseudoClass.State:
                Key(element, SelectorKeyKind.PseudoClass, "state");
                break;
            case ElementStatePseudoClass.PopoverOpen:
                Key(element, SelectorKeyKind.PseudoClass, "popover-open");
                break;
            case ElementStatePseudoClass.Modal:
                Key(element, SelectorKeyKind.PseudoClass, "modal");
                break;
            case ElementStatePseudoClass.Fullscreen:
                Key(element, SelectorKeyKind.PseudoClass, "fullscreen");
                break;
            case ElementStatePseudoClass.Checked:
                Key(element, SelectorKeyKind.PseudoClass, "checked");
                break;
            case ElementStatePseudoClass.Open:
                Key(element, SelectorKeyKind.PseudoClass, "open");
                break;
            case ElementStatePseudoClass.Indeterminate:
                Key(element, SelectorKeyKind.PseudoClass, "indeterminate");
                break;
            case ElementStatePseudoClass.Validity:
                foreach (var pseudo in (ReadOnlySpan<string>)["valid", "invalid", "user-valid", "user-invalid"])
                {
                    Key(element, SelectorKeyKind.PseudoClass, pseudo);
                }

                break;
            case ElementStatePseudoClass.Focus:
                // A focused element that already left the tree no longer names
                // the ancestors that matched :focus-within through it.
                if (!element.IsConnected && dependencies.UsesPseudoClass("focus-within"))
                {
                    Document();
                }

                Focus(element);
                break;
            case ElementStatePseudoClass.Target:
                Key(element, SelectorKeyKind.PseudoClass, "target");
                for (Node? n = element; n is not null; n = n.ParentNode ?? (n as ShadowRoot)?.Host)
                {
                    if (n is Element ancestor)
                    {
                        Key(ancestor, SelectorKeyKind.PseudoClass, "target-within");
                    }
                }

                break;
            case ElementStatePseudoClass.FormValue:
                // A form or fieldset is valid only while the controls it holds are.
                if (dependencies.UsesFormValidity)
                {
                    Document();
                    return;
                }

                foreach (var pseudo in s_formValuePseudoClasses)
                {
                    Key(element, SelectorKeyKind.PseudoClass, pseudo);
                }
                if (HtmlDirectionality.UsesAutomatic(element))
                {
                    InheritedState(element, ["dir"]);
                }

                break;
            default:
                Document();
                break;
        }
    }

    // :focus matches the focused element and the host of each shadow tree
    // around it; :focus-within matches its flat-tree ancestors, which include
    // the slots it is assigned to, and its shadow-including ancestors.
    private void Focus(Element element)
    {
        Key(element, SelectorKeyKind.PseudoClass, "focus-visible");
        for (Element? host = element; host is not null; host = (host.GetRootNode(default) as ShadowRoot)?.Host)
        {
            Key(host, SelectorKeyKind.PseudoClass, "focus");
        }

        for (Node? n = element; n is not null; n = n.ParentNode ?? (n as ShadowRoot)?.Host)
        {
            if (n is Element ancestor)
            {
                Key(ancestor, SelectorKeyKind.PseudoClass, "focus-within");
            }
        }

        for (var ancestor = FlatTree.InheritanceParent(element); ancestor is not null; ancestor = FlatTree.InheritanceParent(ancestor))
        {
            Key(ancestor, SelectorKeyKind.PseudoClass, "focus-within");
        }
    }

    // Assigned elements and their siblings live outside the slot's tree.
    // A change can reach several slots through flattening, including the
    // fallback of a nested slot. Visit each affected host only once per batch.
    private void SlotQueries(Node? changed)
    {
        for (var node = changed; node is not null; node = node.ParentNode)
        {
            if (node is Element { ShadowRoot: not null } host && (_slotHosts ??= []).Add(host))
            {
                counter.SubtreeFallback();
                Subtree(host);
            }
        }
    }

    // A child list change can flip :empty on the parent, the position of every
    // sibling, and :has() matches of the parent, its ancestors, and, when a
    // :has() argument reads siblings, the earlier siblings of any of them.
    private void ChildList(Node parent)
    {
        DirectionFromText(parent);
        if (dependencies.UsesPseudoClass("has-slotted"))
        {
            SlotQueries(parent);
        }

        if (dependencies.UsesHas)
        {
            HasAnchors(parent, includeSubtree: false);
        }

        if (dependencies.UsesHasSiblings)
        {
            for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is Element sibling)
                {
                    Anchor(sibling);
                }
            }
        }

        var treeCounting = Values.TreeCounting.Observed(parent);
        if (dependencies.UsesStructure || treeCounting)
        {
            for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is not Element sibling)
                {
                    continue;
                }

                if (treeCounting)
                {
                    Mark(sibling);
                }

                switch (dependencies.StructuralReach(sibling))
                {
                    case AnchorReach.Self:
                        Mark(sibling);
                        break;
                    case AnchorReach.Subtree:
                        Subtree(sibling);
                        break;
                }
            }
        }

        if (parent is Element element && dependencies.UsesEmpty)
        {
            Key(element, SelectorKeyKind.PseudoClass, "empty");
        }
    }

    // A subtree that holds the hovered, active, focused or target element takes
    // that state's ancestor pseudo-classes with it when it enters or leaves
    // under parent.
    private void CarriedState(Node child, Node parent)
    {
        if (cache.Interaction is not { } state || HostOrSelf(parent) is not { } holder)
        {
            return;
        }

        if (Holds(child, state.Hovered))
        {
            Each(ParentChain(holder), "hover");
        }

        if (Holds(child, state.Active))
        {
            Each(ActiveSet(holder), "active");
        }

        if (Holds(child, state.Focused ?? holder.OwnerDocument?.FocusedElement))
        {
            Each(ParentChain(holder), "focus-within");
        }

        if (Holds(child, state.Target))
        {
            Each(ParentChain(holder), "target-within");
        }
    }

    private void Each(List<Element> elements, string pseudoClass)
    {
        foreach (var element in elements)
        {
            Key(element, SelectorKeyKind.PseudoClass, pseudoClass);
        }
    }

    private static Element? HostOrSelf(Node node) => node switch
    {
        Element element => element,
        ShadowRoot root => root.Host,
        _ => null,
    };

    // Whether element is node or one of its shadow-including descendants.
    private static bool Holds(Node node, Element? element)
    {
        for (Node? current = element; current is not null; current = current.ParentNode ?? (current as ShadowRoot)?.Host)
        {
            if (ReferenceEquals(current, node))
            {
                return true;
            }
        }

        return false;
    }

    // The node left or entered at a new place: its subtree's styles start over.
    private void Evict(Node node)
    {
        if (node is not Element root)
        {
            return;
        }

        _walk.Push(root);
        while (_walk.TryPop(out var current))
        {
            if (current is Element element)
            {
                cache.Remove(element);
                PushChildren(_walk, element);
            }
        }
    }

    private void Flips(List<Element> before, List<Element> after, string pseudoClass)
    {
        foreach (var element in before)
        {
            if (!after.Contains(element))
            {
                Key(element, SelectorKeyKind.PseudoClass, pseudoClass);
            }
        }

        foreach (var element in after)
        {
            if (!before.Contains(element))
            {
                Key(element, SelectorKeyKind.PseudoClass, pseudoClass);
            }
        }
    }

    // The elements :hover and :target-within match for an innermost element.
    private static List<Element> ParentChain(Element? element)
    {
        var chain = new List<Element>();
        for (var current = element; current is not null; current = current.ParentNode as Element)
        {
            chain.Add(current);
        }

        return chain;
    }

    // The elements :active matches for an activated element: it, its flat-tree
    // ancestors, and the labeled control of each label among them.
    private static List<Element> ActiveSet(Element? active)
    {
        var set = new List<Element>();
        for (Node? node = active; node is not null; node = node.ParentNode is ShadowRoot root ? root.Host : node.ParentNode)
        {
            if (node is not Element element)
            {
                continue;
            }

            set.Add(element);
            if (element is { LocalName: "label" } && element.Namespace == Element.HtmlNamespace
                && HtmlFormControls.LabeledControl(element) is { } control)
            {
                set.Add(control);
            }
        }

        return set;
    }
}

/// <summary>Counts of the cascade work a <see cref="StyleEngine"/> has done
/// since it was built.</summary>
/// <param name="Cascaded">Element styles computed from their matched declarations.</param>
/// <param name="Shared">Element styles taken from an element that matched the same
/// declarations under the same parent style.</param>
/// <param name="SubtreeFallbacks">Invalidations that marked a whole subtree
/// because the selectors could not place a change more precisely.</param>
/// <param name="DocumentFallbacks">Invalidations that marked every element.</param>
public readonly record struct StyleWorkCounts(long Cascaded, long Shared, long SubtreeFallbacks, long DocumentFallbacks);

internal sealed class StyleWorkCounter
{
    private long _cascaded;
    private long _shared;
    private long _subtreeFallbacks;
    private long _documentFallbacks;

    public StyleWorkCounts Snapshot => new(
        Interlocked.Read(ref _cascaded),
        Interlocked.Read(ref _shared),
        Interlocked.Read(ref _subtreeFallbacks),
        Interlocked.Read(ref _documentFallbacks));

    public void Cascaded() => Interlocked.Increment(ref _cascaded);

    public void Shared() => Interlocked.Increment(ref _shared);

    public void SubtreeFallback() => Interlocked.Increment(ref _subtreeFallbacks);

    public void DocumentFallback() => Interlocked.Increment(ref _documentFallbacks);
}
