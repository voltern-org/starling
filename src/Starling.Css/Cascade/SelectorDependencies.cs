// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Collections.Frozen;
using Starling.Css.Selectors;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>Which elements a DOM change can restyle.</summary>
public enum StyleChangeReach
{
    Unknown = 0,

    /// <summary>The changed element and its descendants.</summary>
    Subtree,

    /// <summary>The changed element's parent and the parent's descendants.</summary>
    ParentSubtree,

    /// <summary>No element.</summary>
    None,

    /// <summary>Any element.</summary>
    Document,
}

/// <summary>What the selectors of a set of style sheets read beyond each
/// element's own subtree: names under <c>:has()</c>, names in sibling and
/// <c>of S</c> selectors, and the compounds inside <c>:has()</c>.</summary>
internal sealed partial class SelectorDependencies
{
    // Pseudo-classes that match only through a SelectorMatchContext.
    private static readonly FrozenSet<string> s_statePseudoClasses = FrozenSet.ToFrozenSet(
    [
        "hover", "active", "target", "target-within",
    ], StringComparer.Ordinal);

    // Attributes that SelectorMatcher reads for pseudo-classes.
    private static readonly FrozenSet<string> s_pseudoClassAttributes = FrozenSet.ToFrozenSet(
    [
        "checked", "contenteditable", "dir", "disabled", "href", "indeterminate", "lang", "placeholder",
        "readonly", "required", "selected", "switch", "type", "value",
        // Constraint attributes: :valid and :invalid on a form or fieldset read its controls.
        "pattern", "min", "max", "minlength", "maxlength", "step", "multiple", "form",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] s_formValuePseudoClasses = ["in-range", "out-of-range", "placeholder-shown"];

    private static readonly FrozenSet<string> s_structuralPseudoClasses = FrozenSet.ToFrozenSet(
    [
        "empty", "first-child", "last-child", "only-child", "first-of-type", "last-of-type", "only-of-type",
        "nth-child", "nth-last-child", "nth-of-type", "nth-last-of-type",
    ], StringComparer.Ordinal);

    // Class names compare without case: quirks mode matches them that way.
    private readonly HashSet<string> _classNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _attributeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hasClassNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hasAttributeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _siblingClassNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _siblingAttributeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hasPseudoClasses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _siblingPseudoClasses = new(StringComparer.Ordinal);
    private readonly List<HasDependency> _has = [];
    private bool _usesFormValidity;
    private bool _usesFormValue;
    private bool _usesFocusWithin;
    private readonly List<ComplexSelector> _hoverPrefixes = [];
    private static readonly SelectorMatchContext s_staticContext = new();
    private bool _nestedHas;
    private bool _hasSiblings;
    private uint _pseudoElements;

    /// <summary>One <c>:has()</c> and the compound that holds it, which every
    /// anchor matches.</summary>
    private sealed class HasDependency(CompoundSelector anchor, AnchorReach reach)
    {
        public CompoundSelector Anchor { get; } = anchor;

        /// <summary>The elements a change of the anchor's match can restyle.</summary>
        public AnchorReach Reach { get; } = reach;

        public List<CompoundSelector> Compounds { get; } = [];

        /// <summary>The compounds of one-part <c>:has(&gt; X)</c> arguments,
        /// which make only an element's parent the anchor.</summary>
        public List<CompoundSelector> ChildCompounds { get; } = [];

        /// <summary>The compounds whose match on an element changes when a
        /// sibling or child of that element is inserted or removed, and whose
        /// element is not a sibling of the anchor.</summary>
        public List<CompoundSelector> StructuralCompounds { get; } = [];
    }

    public bool UsesEmpty { get; private set; }

    /// <summary>Whether a selector uses <c>::part()</c>.</summary>
    public bool UsesParts { get; private set; }

    public bool TargetsPseudoElement(PseudoElement pseudo) => (_pseudoElements & (1u << (int)pseudo)) != 0;

    /// <summary>Whether a selector uses <c>::slotted()</c>.</summary>
    public bool UsesSlotted { get; private set; }

    /// <summary>Whether a slot's match reads the state of assigned elements.</summary>
    public bool UsesHasSlottedFilter { get; private set; }

    // Pseudo-classes after ::part(), which test the part element itself.
    private readonly HashSet<string> _partPseudoClasses = new(StringComparer.Ordinal);

    /// <summary>Whether a pseudo-class after <c>::part()</c> tests <paramref name="name"/>.</summary>
    public bool TestsPartState(string name) => _partPseudoClasses.Contains(name);

    /// <summary>Adds the <c>&lt;scope-start&gt;</c> or <c>&lt;scope-end&gt;</c>
    /// selectors of an <c>@scope</c>, whose matches decide the scope of
    /// themselves and their descendants.</summary>
    public void AddScopeBound(SelectorList selectors)
        => Walk(selectors, has: null, hasArgument: false, siblingContext: false, subjectContext: false, sameElementTests: []);

    public void AddRule(SelectorList selectors)
    {
        foreach (var complex in selectors.Selectors)
        {
            if (complex.TargetPseudoElement is { } pseudo)
            {
                _pseudoElements |= 1u << (int)pseudo;
                if (complex.FinalPseudoElement is { } target)
                {
                    _pseudoElements |= 1u << (int)target;
                }
            }
        }

        Walk(selectors, has: null, hasArgument: false, siblingContext: false, subjectContext: true, sameElementTests: []);
    }

    public void UnionWith(SelectorDependencies other)
    {
        _classNames.UnionWith(other._classNames);
        _attributeNames.UnionWith(other._attributeNames);
        _hasClassNames.UnionWith(other._hasClassNames);
        _hasAttributeNames.UnionWith(other._hasAttributeNames);
        _siblingClassNames.UnionWith(other._siblingClassNames);
        _siblingAttributeNames.UnionWith(other._siblingAttributeNames);
        _hasPseudoClasses.UnionWith(other._hasPseudoClasses);
        _siblingPseudoClasses.UnionWith(other._siblingPseudoClasses);
        _hasIds.UnionWith(other._hasIds);
        _siblingIds.UnionWith(other._siblingIds);
        UnionKeys(other);
        _has.AddRange(other._has);
        _hoverPrefixes.AddRange(other._hoverPrefixes);
        _nestedHas |= other._nestedHas;
        _hasSiblings |= other._hasSiblings;
        _pseudoElements |= other._pseudoElements;
        UsesEmpty |= other.UsesEmpty;
        UsesParts |= other.UsesParts;
        UsesSlotted |= other.UsesSlotted;
        UsesHasSlottedFilter |= other.UsesHasSlottedFilter;
        _partPseudoClasses.UnionWith(other._partPseudoClasses);
        _usesFormValidity |= other._usesFormValidity;
        _usesFormValue |= other._usesFormValue;
        _usesFocusWithin |= other._usesFocusWithin;
    }

    public Element? HoverStyleTarget(Element target)
    {
        if (_hoverPrefixes.Count != 0)
        {
            // Above the first match, every remaining hovered ancestor is shared
            // by all pointer targets with this same match.
            for (Element? element = target; element is not null; element = element.ParentElement)
            {
                foreach (var prefix in _hoverPrefixes)
                {
                    if (SelectorMatcher.Matches(prefix, element, s_staticContext))
                    {
                        return element;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>The elements whose style can change when the attribute
    /// <paramref name="name"/> of <paramref name="element"/> changes from
    /// <paramref name="oldValue"/> to its current value.</summary>
    public StyleChangeReach AttributeChangeReach(Element element, string name, string? oldValue)
    {
        if (s_pseudoClassAttributes.Contains(name))
        {
            return StyleChangeReach.Document;
        }

        if (string.Equals(name, "id", StringComparison.Ordinal))
        {
            return IdChangeReach(element, oldValue);
        }

        // :open reads the open attribute of details and dialog.
        if (string.Equals(name, "open", StringComparison.Ordinal))
        {
            return Reach(_hasAttributeNames.Contains(name) || _hasPseudoClasses.Contains(name),
                _siblingAttributeNames.Contains(name) || _siblingPseudoClasses.Contains(name));
        }

        if (name is "headingoffset" or "headingreset")
        {
            return Reach(_hasAttributeNames.Contains(name) || _hasPseudoClasses.Contains("heading"),
                _siblingAttributeNames.Contains(name) || _siblingPseudoClasses.Contains("heading"));
        }

        if (!string.Equals(name, "class", StringComparison.Ordinal))
        {
            return Reach(_hasAttributeNames.Contains(name), _siblingAttributeNames.Contains(name));
        }

        var inHas = _hasAttributeNames.Contains(name);
        var inSibling = _siblingAttributeNames.Contains(name);
        var named = _attributeNames.Contains(name);
        var previous = oldValue.AsSpan();
        var current = element.GetAttribute("class").AsSpan();
        if (_classNames.Count != 0 && !inHas)
        {
            // Tokens in a common prefix are present on both sides. Include
            // that prefix in membership checks for duplicates farther on.
            int common = previous.CommonPrefixLength(current);
            bool boundary = (common == previous.Length || s_whitespace.Contains(previous[common]))
                && (common == current.Length || s_whitespace.Contains(current[common]));
            int start = boundary ? common : previous[..common].LastIndexOfAny(s_whitespace) + 1;
            CheckClassChanges(previous[start..], current, ref named, ref inHas, ref inSibling);
            if (!inHas)
            {
                CheckClassChanges(current[start..], previous, ref named, ref inHas, ref inSibling);
            }
        }

        // A class token no selector names matches nothing.
        return named ? Reach(inHas, inSibling) : StyleChangeReach.None;
    }

    private StyleChangeReach IdChangeReach(Element element, string? oldValue)
    {
        // A form's id decides which controls name it in their form attribute.
        if (_usesFormValidity && element is { LocalName: "form", Namespace: Element.HtmlNamespace })
        {
            return StyleChangeReach.Document;
        }

        var inHas = _hasAttributeNames.Contains("id");
        var inSibling = _siblingAttributeNames.Contains("id");
        var named = _attributeNames.Contains("id");
        foreach (var id in (ReadOnlySpan<string?>)[oldValue, element.GetAttributeNS(null, "id")])
        {
            if (!string.IsNullOrEmpty(id))
            {
                named |= _idKeys.ContainsKey(id);
                inHas |= _hasIds.Contains(id);
                inSibling |= _siblingIds.Contains(id);
            }
        }

        // An id no selector names matches nothing.
        return named || inHas || inSibling ? Reach(inHas, inSibling) : StyleChangeReach.None;
    }

    /// <summary>The elements whose style can change through <c>:has()</c>
    /// when <paramref name="child"/> is inserted under or removed from
    /// <paramref name="parent"/>: <see cref="StyleChangeReach.Subtree"/> when
    /// no <c>:has()</c> match changes, <see cref="StyleChangeReach.ParentSubtree"/>
    /// when only the parent's can. <paramref name="child"/>'s subtree must be as
    /// it was at the change. <paramref name="interactive"/> tells whether state
    /// pseudo-classes such as <c>:focus</c> can match.</summary>
    public StyleChangeReach ChildListChangeReach(Node parent, Node child, bool interactive)
    {
        // A form or fieldset is valid only while the controls it holds are.
        if (_usesFormValidity && child is Element inserted && HoldsSubmittable(inserted))
        {
            return StyleChangeReach.Document;
        }

        if (_has.Count == 0)
        {
            return StyleChangeReach.Subtree;
        }

        if (_nestedHas)
        {
            return StyleChangeReach.Document;
        }

        var anchorMatches = AnchorMatches(parent, interactive);
        var reach = StyleChangeReach.Subtree;
        for (var i = 0; i < _has.Count; i++)
        {
            var has = _has[i];
            if (!anchorMatches[i])
            {
                continue;
            }

            if (child is Element element && SubtreeMayMatch(element, has.Compounds, interactive))
            {
                return StyleChangeReach.Document;
            }

            if (parent is Element parentElement && MayMatchAny(parentElement, has.StructuralCompounds, interactive, exactEmpty: false))
            {
                return StyleChangeReach.Document;
            }

            for (var sibling = parent.FirstChild; sibling is not null; sibling = sibling.NextSibling)
            {
                if (sibling is Element siblingElement && MayMatchAny(siblingElement, has.StructuralCompounds, interactive, exactEmpty: false))
                {
                    return StyleChangeReach.Document;
                }
            }

            if (child is Element root
                && parent is Element anchor
                && MayMatch(anchor, has.Anchor, interactive, exactEmpty: false)
                && MayMatchAny(root, has.ChildCompounds, interactive, exactEmpty: true))
            {
                reach = StyleChangeReach.ParentSubtree;
            }
        }

        return reach;
    }

    private static Element? PreviousElement(Element element)
    {
        for (var n = element.PreviousSibling; n is not null; n = n.PreviousSibling)
        {
            if (n is Element e)
            {
                return e;
            }
        }

        return null;
    }

    // Which :has() anchors an element may match, while its document keeps
    // the version below. A batch of changes asks about the same elements.
    private readonly Dictionary<Element, bool[]> _anchorMatches = new(ReferenceEqualityComparer.Instance);
    private (Document? Document, int Version, bool Interactive) _anchorMatchesKey;

    // The caller restyles the parent's subtree. A :has() match outside it
    // that the change can flip belongs to an inclusive ancestor of the
    // parent or to an earlier sibling of one. Element i tells whether one of
    // them may match the anchor of _has[i].
    private bool[] AnchorMatches(Node parent, bool interactive)
    {
        var document = parent as Document ?? parent.OwnerDocument;
        var key = (document, document?.MutationVersion ?? 0, interactive);
        if (document is null || key != _anchorMatchesKey)
        {
            _anchorMatches.Clear();
            _anchorMatchesKey = key;
        }

        var any = new bool[_has.Count];
        for (Node? n = parent; n is not null; n = n.ParentNode ?? (n as ShadowRoot)?.Host)
        {
            for (var e = n as Element; e is not null; e = PreviousElement(e))
            {
                if (!_anchorMatches.TryGetValue(e, out var matches))
                {
                    matches = new bool[_has.Count];
                    for (var i = 0; i < matches.Length; i++)
                    {
                        matches[i] = MayMatch(e, _has[i].Anchor, interactive, exactEmpty: false);
                    }

                    if (document is not null)
                    {
                        _anchorMatches.Add(e, matches);
                    }
                }

                for (var i = 0; i < any.Length; i++)
                {
                    any[i] |= matches[i];
                }
            }
        }

        return any;
    }

    /// <summary>The elements whose style can change when an element starts or
    /// stops matching the pseudo-class <paramref name="name"/>.</summary>
    public StyleChangeReach PseudoClassChangeReach(string name)
        => Reach(_hasPseudoClasses.Contains(name), _siblingPseudoClasses.Contains(name));

    /// <summary>True when a selector matches on a control's value, so a value
    /// change can restyle some element.</summary>
    public bool ReadsFormValue => _usesFormValidity || _usesFormValue;

    /// <summary>The elements whose style can change when a control's value
    /// changes. A form or fieldset ancestor can change while any selector reads
    /// validity.</summary>
    public StyleChangeReach FormValueChangeReach()
    {
        if (_usesFormValidity)
        {
            return StyleChangeReach.Document;
        }

        var reach = StyleChangeReach.Subtree;
        foreach (var name in s_formValuePseudoClasses)
        {
            switch (PseudoClassChangeReach(name))
            {
                case StyleChangeReach.Document:
                    return StyleChangeReach.Document;
                case StyleChangeReach.ParentSubtree:
                    reach = StyleChangeReach.ParentSubtree;
                    break;
            }
        }

        return reach;
    }

    /// <summary>The elements whose style can change when an element starts or
    /// stops matching <c>:valid</c>, <c>:invalid</c> or their user forms. The
    /// writer notes the form and fieldsets whose validity follows a control.</summary>
    public StyleChangeReach ValidityChangeReach()
    {
        var reach = StyleChangeReach.Subtree;
        foreach (var name in (ReadOnlySpan<string>)["valid", "invalid", "user-valid", "user-invalid"])
        {
            switch (PseudoClassChangeReach(name))
            {
                case StyleChangeReach.Document:
                    return StyleChangeReach.Document;
                case StyleChangeReach.ParentSubtree:
                    reach = StyleChangeReach.ParentSubtree;
                    break;
            }
        }

        return reach;
    }

    /// <summary>The elements whose style can change when an element gains or
    /// loses focus. <c>:focus-within</c> reaches its ancestors, so any use of it
    /// can restyle any element.</summary>
    public StyleChangeReach FocusChangeReach()
    {
        if (_usesFocusWithin)
        {
            return StyleChangeReach.Document;
        }

        var focus = PseudoClassChangeReach("focus");
        var visible = PseudoClassChangeReach("focus-visible");
        return focus == StyleChangeReach.Document || visible == StyleChangeReach.Document ? StyleChangeReach.Document
            : focus == StyleChangeReach.ParentSubtree || visible == StyleChangeReach.ParentSubtree ? StyleChangeReach.ParentSubtree
            : StyleChangeReach.Subtree;
    }

    private static bool HoldsSubmittable(Element root)
    {
        if (HtmlFormControls.IsSubmittable(root))
        {
            return true;
        }

        foreach (var element in root.DescendantElements())
        {
            if (HtmlFormControls.IsSubmittable(element))
            {
                return true;
            }
        }

        return false;
    }

    private static StyleChangeReach Reach(bool inHas, bool inSibling)
        => inHas ? StyleChangeReach.Document
            : inSibling ? StyleChangeReach.ParentSubtree
            : StyleChangeReach.Subtree;

    private static readonly SearchValues<char> s_whitespace = SearchValues.Create(" \t\n\f\r");

    // Compare the attribute tokens ordinally, even when the selector index
    // ignores case. Only a name used by a selector can increase the reach.
    private void CheckClassChanges(ReadOnlySpan<char> tokens, ReadOnlySpan<char> other,
        ref bool named, ref bool inHas, ref bool inSibling)
    {
        var classes = _classNames.GetAlternateLookup<ReadOnlySpan<char>>();
        HashSet<string>? index = null;
        var checks = 0;
        foreach (var range in tokens.SplitAny(s_whitespace))
        {
            var token = tokens[range];
            if (token.IsEmpty || !classes.TryGetValue(token, out var name))
            {
                continue;
            }

            // Bound repeated scans for long, selector-dense attributes.
            if (other.Length > 256 && ++checks == 8)
            {
                index = new HashSet<string>(StringComparer.Ordinal);
                var lookup = index.GetAlternateLookup<ReadOnlySpan<char>>();
                foreach (var part in other.SplitAny(s_whitespace))
                {
                    lookup.Add(other[part]);
                }
            }
            if (index is null ? HasToken(other, token) : index.GetAlternateLookup<ReadOnlySpan<char>>().Contains(token))
            {
                continue;
            }

            named = true;
            if (_hasClassNames.Contains(name))
            {
                inHas = true;
                return;
            }

            inSibling |= _siblingClassNames.Contains(name);
        }
    }

    private static bool HasToken(ReadOnlySpan<char> text, ReadOnlySpan<char> token)
    {
        int start = 0;
        int offset;
        while ((offset = text[start..].IndexOf(token)) >= 0)
        {
            start += offset;
            int end = start + token.Length;
            if ((start == 0 || s_whitespace.Contains(text[start - 1]))
                && (end == text.Length || s_whitespace.Contains(text[end])))
            {
                return true;
            }
            // A token has no whitespace, so a match cannot start inside it.
            start = end;
        }
        return false;
    }

    // The subtree is inserted or removed whole, so its :empty states are
    // the ones before the removal or after the insertion.
    private static bool SubtreeMayMatch(Element root, List<CompoundSelector> compounds, bool interactive)
    {
        if (MayMatchAny(root, compounds, interactive, exactEmpty: true))
        {
            return true;
        }

        for (var child = root.FirstChild; child is not null; child = child.NextSibling)
        {
            if (child is Element element && SubtreeMayMatch(element, compounds, interactive))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>False only when each of <paramref name="compounds"/> has a
    /// type, id, class or attribute presence test that
    /// <paramref name="element"/> fails.</summary>
    public static bool MayMatchAnyStatic(Element element, List<CompoundSelector> compounds)
        => MayMatchAny(element, compounds, interactive: true, exactEmpty: false);

    private static bool MayMatchAny(Element element, List<CompoundSelector> compounds, bool interactive, bool exactEmpty)
    {
        foreach (var compound in compounds)
        {
            if (MayMatch(element, compound, interactive, exactEmpty))
            {
                return true;
            }
        }

        return false;
    }

    // False only when a type, id, class or attribute presence test of the
    // compound fails, a state pseudo-class cannot match, or, with
    // exactEmpty, :empty fails. Position and other pseudo-classes may match.
    private static bool MayMatch(Element element, CompoundSelector compound, bool interactive, bool exactEmpty)
    {
        foreach (var simple in compound.SimpleSelectors)
        {
            var fails = simple switch
            {
                TypeSelector type => !element.LocalName.Equals(type.LocalName, StringComparison.OrdinalIgnoreCase),
                IdSelector id => !string.Equals(element.Id, id.Id, StringComparison.OrdinalIgnoreCase),
                ClassSelector c => !HasClassIgnoringCase(element, c.ClassName),
                AttributeSelector attribute => !SelectorMatcher.MatchesAttribute(attribute, element, presenceOnly: true),
                PseudoClassSelector { Name: "empty" } => exactEmpty && !IsEmpty(element),
                PseudoClassSelector pseudo => !interactive && s_statePseudoClasses.Contains(pseudo.Name),
                _ => false,
            };
            if (fails)
            {
                return false;
            }
        }

        return true;
    }

    // The definition SelectorMatcher uses.
    private static bool IsEmpty(Element element)
    {
        for (var child = element.FirstChild; child is not null; child = child.NextSibling)
        {
            var content = child switch
            {
                Element => true,
                Text text => text.Data.Length != 0,
                _ => false,
            };
            if (content)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasClassIgnoringCase(Element element, string className)
    {
        var rest = element.GetAttribute("class").AsSpan();
        while (!rest.IsEmpty)
        {
            var start = rest.IndexOfAnyExcept(s_whitespace);
            if (start < 0)
            {
                return false;
            }

            rest = rest[start..];
            var end = rest.IndexOfAny(s_whitespace);
            var token = end < 0 ? rest : rest[..end];
            if (token.Equals(className, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            rest = end < 0 ? [] : rest[end..];
        }

        return false;
    }

    // hasArgument: the list is the relative selector list of a :has().
    // subjectContext: the list's subjects are the rule's subject.
    // sameElementTests: the type, id, class and attribute tests of the
    // compounds that hold the list in :is(), :where() or :not(). The element
    // a subject of the list tests must pass them for the rule to read the result.
    private void Walk(SelectorList list, HasDependency? has, bool hasArgument, bool siblingContext, bool subjectContext,
        SimpleSelector[] sameElementTests)
    {
        foreach (var complex in list.Selectors)
        {
            var sibling = siblingContext;
            for (var i = 0; i < complex.Parts.Count; i++)
            {
                if (complex.Parts[i].CombinatorFromPrevious is SelectorCombinator.NextSibling or SelectorCombinator.SubsequentSibling)
                {
                    sibling = true;
                    _hasSiblings |= has is not null;
                    NoteStructure(complex, i, has, subjectContext);
                }
            }

            // Within a relative :has() argument, the leading parts reached only
            // through sibling combinators are siblings of the anchor.
            var anchorSiblings = has is not null;
            for (var i = 0; i < complex.Parts.Count; i++)
            {
                var part = complex.Parts[i];
                var compound = i == complex.Parts.Count - 1 && sameElementTests.Length != 0
                    ? new CompoundSelector([.. sameElementTests, .. part.Compound.SimpleSelectors])
                    : part.Compound;
                anchorSiblings &= part.CombinatorFromPrevious is SelectorCombinator.NextSibling or SelectorCombinator.SubsequentSibling;
                if (has is not null && hasArgument && complex.Parts.Count == 1 && part.CombinatorFromPrevious == SelectorCombinator.Child)
                {
                    has.ChildCompounds.Add(compound);
                    if (IsStructural(compound))
                    {
                        has.StructuralCompounds.Add(compound);
                    }
                }
                else if (has is not null)
                {
                    has.Compounds.Add(compound);
                    var adjacent = part.CombinatorFromPrevious == SelectorCombinator.NextSibling
                        || (i + 1 < complex.Parts.Count && complex.Parts[i + 1].CombinatorFromPrevious == SelectorCombinator.NextSibling);
                    if (!anchorSiblings && (adjacent || IsStructural(compound)))
                    {
                        has.StructuralCompounds.Add(compound);
                    }
                }

                WalkCompound(complex, i, compound, has, sibling, subjectContext);
            }
        }
    }

    // narrowed: the compound of the part, with the tests of the compounds
    // that hold it in :is(), :where() or :not().
    private void WalkCompound(ComplexSelector complex, int partIndex, CompoundSelector narrowed, HasDependency? has, bool sibling,
        bool subjectContext)
    {
        var subject = subjectContext && partIndex == complex.Parts.Count - 1;
        var afterPart = false;
        foreach (var simple in complex.Parts[partIndex].Compound.SimpleSelectors)
        {
            if (afterPart && simple is PseudoClassSelector { Name: var partState })
            {
                _partPseudoClasses.Add(partState);
            }

            switch (simple)
            {
                case PartSelector:
                    UsesParts = true;
                    afterPart = true;
                    break;
                case SlottedSelector slotted:
                    // The argument tests the slotted element, which is the subject.
                    UsesSlotted = true;
                    Walk(new SelectorList([new ComplexSelector([new(slotted.Argument, SelectorCombinator.None)])]),
                        has, hasArgument: false, sibling, subject, sameElementTests: []);
                    break;
                case ClassSelector c:
                    _classNames.Add(c.ClassName);
                    Add(c.ClassName, has is not null, sibling, _hasClassNames, _siblingClassNames);
                    IndexKey(_classKeys, c.ClassName, complex, partIndex, has, subjectContext);
                    break;
                case ClassPrefixSelector:
                    // A class prefix can match many tokens. A write to
                    // class must invalidate even after the last one goes.
                    _attributeNames.Add("class");
                    Add("class", has is not null, sibling, _hasAttributeNames, _siblingAttributeNames);
                    IndexKey(_attributeKeys, "class", complex, partIndex, has, subjectContext);
                    break;
                case IdSelector id:
                    Add(id.Id, has is not null, sibling, _hasIds, _siblingIds);
                    IndexKey(_idKeys, id.Id, complex, partIndex, has, subjectContext);
                    break;
                case AttributeSelector attribute:
                    _attributeNames.Add(attribute.Name);
                    Add(attribute.Name, has is not null, sibling, _hasAttributeNames, _siblingAttributeNames);
                    IndexKey(_attributeKeys, attribute.Name, complex, partIndex, has, subjectContext);
                    break;
                case PseudoClassSelector pseudo:
                    IndexKey(_pseudoClassKeys, pseudo.Name, complex, partIndex, has, subjectContext);
                    if (s_positionalPseudoClasses.Contains(pseudo.Name))
                    {
                        NoteStructure(complex, partIndex, has, subjectContext);
                    }

                    UsesEmpty |= pseudo.Name == "empty";
                    _usesFormValidity |= pseudo.Name is "valid" or "invalid" or "user-valid" or "user-invalid";
                    _usesFormValue |= s_formValuePseudoClasses.Contains(pseudo.Name);
                    _usesFocusWithin |= pseudo.Name == "focus-within";
                    if (pseudo.Name == "hover")
                    {
                        _hoverPrefixes.Add(HoverPrefix(complex, partIndex));
                    }
                    Add(pseudo.Name, has is not null, sibling, _hasPseudoClasses, _siblingPseudoClasses);
                    switch (pseudo.Argument)
                    {
                        case SelectorList nested when pseudo.Name == "has-slotted":
                            UsesHasSlottedFilter = true;
                            Walk(nested, has, hasArgument: false, sibling, subjectContext: false, sameElementTests: []);
                            break;
                        case SelectorList nested when pseudo.Name == "has":
                            _nestedHas |= has is not null;
                            var dependency = new HasDependency(narrowed, AnchorReachOf(complex, partIndex, subjectContext, sibling));
                            _has.Add(dependency);
                            Walk(nested, dependency, hasArgument: true, sibling, subjectContext: false, sameElementTests: []);
                            break;
                        // An ancestor of the host can make :host-context() match.
                        case SelectorList nested when pseudo.Name == "host-context":
                            Walk(nested, has, hasArgument: false, sibling, subjectContext: false, sameElementTests: []);
                            break;
                        case SelectorList nested when pseudo.Name is "is" or "where" or "matches" or "not":
                            Walk(nested, has, hasArgument: false, sibling, subject, ElementTests(narrowed));
                            break;
                        case SelectorList nested:
                            Walk(nested, has, hasArgument: false, sibling, subject, sameElementTests: []);
                            break;
                        // The selector also tests the element's siblings, which do not pass the compound's tests.
                        case NthArgument { OfSelector: { } of }:
                            Walk(of, has, hasArgument: false, siblingContext: true, subject, sameElementTests: []);
                            break;
                    }

                    break;
            }
        }
    }

    // None for a compound with a pseudo-element: the pseudo-classes after
    // ::part() and ::slotted() test another element than the tests before it.
    private static SimpleSelector[] ElementTests(CompoundSelector compound)
        => compound.SimpleSelectors.Any(static simple => simple is PseudoElementSelector)
            ? []
            : [.. compound.SimpleSelectors.Where(static simple => simple is TypeSelector or IdSelector or ClassSelector or AttributeSelector)];

    // For `.menu a:hover + span`, only a hovered `.menu a` can change the match.
    // Ignore other pseudos, including scope-dependent ones such as :host. A
    // shorter prefix can cause extra layout, but cannot hide a hover change.
    private static ComplexSelector HoverPrefix(ComplexSelector selector, int index)
    {
        static bool IsStatic(SimpleSelector simple) => simple is not (PseudoClassSelector or PseudoElementSelector);

        var start = index;
        while (start > 0 && selector.Parts[start - 1].Compound.SimpleSelectors.All(IsStatic))
        {
            start--;
        }

        var parts = selector.Parts.Skip(start).Take(index - start + 1).ToArray();
        var subject = parts[^1];
        parts[^1] = subject with { Compound = new CompoundSelector(subject.Compound.SimpleSelectors.Where(IsStatic).ToArray()) };
        return new ComplexSelector(parts);
    }

    private static void Add(string name, bool inHas, bool sibling, HashSet<string> hasNames, HashSet<string> siblingNames)
    {
        if (inHas)
        {
            hasNames.Add(name);
        }

        if (sibling)
        {
            siblingNames.Add(name);
        }
    }

    private static bool IsStructural(CompoundSelector compound)
    {
        foreach (var simple in compound.SimpleSelectors)
        {
            if (simple is not PseudoClassSelector pseudo)
            {
                continue;
            }

            if (s_structuralPseudoClasses.Contains(pseudo.Name))
            {
                return true;
            }

            var nested = pseudo.Argument switch
            {
                SelectorList list => list,
                NthArgument { OfSelector: { } of } => of,
                _ => null,
            };
            if (nested is null)
            {
                continue;
            }

            foreach (var complex in nested.Selectors)
            {
                foreach (var part in complex.Parts)
                {
                    if (part.CombinatorFromPrevious == SelectorCombinator.NextSibling || IsStructural(part.Compound))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
