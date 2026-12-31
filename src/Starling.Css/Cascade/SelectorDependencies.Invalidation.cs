// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Css.Selectors;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>The elements a change of a <c>:has()</c> anchor's match can restyle.</summary>
internal enum AnchorReach
{
    Unknown = 0,

    /// <summary>The anchor alone: the <c>:has()</c> is in a rule's subject compound.</summary>
    Self,

    /// <summary>The anchor and its descendants.</summary>
    Subtree,

    /// <summary>The anchor's parent's subtree, which holds its later siblings.</summary>
    ParentSubtree,
}

/// <summary>The kind of name a selector tests.</summary>
internal enum SelectorKeyKind
{
    Unknown = 0,
    Class,
    Id,
    Attribute,
    PseudoClass,
}

/// <summary>Where the selectors use one name: the compounds that test it on a
/// rule's subject, and the compounds that test it on an ancestor of the subject
/// with the subject compound of each.</summary>
internal sealed class KeyInvalidation
{
    public List<CompoundSelector> Self { get; } = [];

    /// <summary>Each compound that tests the name on an ancestor, with the
    /// compound its descendants must match to restyle, or null when any
    /// descendant may.</summary>
    public List<(CompoundSelector Key, CompoundSelector? Subject)> Descendants { get; } = [];
}

internal sealed partial class SelectorDependencies
{
    private static readonly FrozenSet<string> s_positionalPseudoClasses = FrozenSet.ToFrozenSet(
    [
        "first-child", "last-child", "only-child", "first-of-type", "last-of-type", "only-of-type",
        "nth-child", "nth-last-child", "nth-of-type", "nth-last-of-type",
    ], StringComparer.Ordinal);

    private readonly Dictionary<string, KeyInvalidation> _classKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeyInvalidation> _idKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeyInvalidation> _attributeKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeyInvalidation> _pseudoClassKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hasIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _siblingIds = new(StringComparer.OrdinalIgnoreCase);

    // Compounds whose match on an element reads its siblings: positional
    // pseudo-classes and the targets of sibling combinators. Self holds those
    // in a rule's subject; Descendants those whose match restyles descendants.
    private readonly List<CompoundSelector> _structuralSelf = [];
    private readonly List<CompoundSelector> _structuralDescendants = [];

    /// <summary>Whether inserting or removing a child can change the match of
    /// a selector on one of its siblings.</summary>
    public bool UsesStructure => _structuralSelf.Count != 0 || _structuralDescendants.Count != 0;

    /// <summary>How a sibling insertion or removal can restyle
    /// <paramref name="element"/>: <see cref="AnchorReach.Unknown"/> when it
    /// cannot.</summary>
    public AnchorReach StructuralReach(Element element)
    {
        foreach (var compound in _structuralDescendants)
        {
            if (MayMatchStatic(element, compound))
            {
                return AnchorReach.Subtree;
            }
        }

        foreach (var compound in _structuralSelf)
        {
            if (MayMatchStatic(element, compound))
            {
                return AnchorReach.Self;
            }
        }

        return AnchorReach.Unknown;
    }

    /// <summary>Whether a <c>:has()</c> sits inside another one's argument.</summary>
    public bool UsesNestedHas => _nestedHas;

    public bool UsesHas => _has.Count != 0;

    /// <summary>Whether a <c>:has()</c> argument reads the anchor's later
    /// siblings through <c>+</c> or <c>~</c>.</summary>
    public bool UsesHasSiblings => _hasSiblings;

    /// <summary>Whether a rule targets a pseudo-element, whose style can
    /// change while its originating element's style does not.</summary>
    public bool UsesPseudoElements => _pseudoElements != 0;

    public bool UsesFormValidity => _usesFormValidity;

    /// <summary>Whether any selector tests the pseudo-class <paramref name="name"/>.</summary>
    public bool UsesPseudoClass(string name)
        => _pseudoClassKeys.ContainsKey(name) || _hasPseudoClasses.Contains(name) || _siblingPseudoClasses.Contains(name);

    /// <summary>Whether a pseudo-class reads the attribute <paramref name="name"/>.</summary>
    public static bool IsPseudoClassAttribute(string name) => s_pseudoClassAttributes.Contains(name);

    public KeyInvalidation? Key(SelectorKeyKind kind, string name)
    {
        var keys = kind switch
        {
            SelectorKeyKind.Class => _classKeys,
            SelectorKeyKind.Id => _idKeys,
            SelectorKeyKind.Attribute => _attributeKeys,
            SelectorKeyKind.PseudoClass => _pseudoClassKeys,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return keys.GetValueOrDefault(name);
    }

    /// <summary>Whether a <c>:has()</c> argument tests the name.</summary>
    public bool InHas(SelectorKeyKind kind, string name) => kind switch
    {
        SelectorKeyKind.Class => _hasClassNames.Contains(name),
        SelectorKeyKind.Id => _hasIds.Contains(name),
        SelectorKeyKind.Attribute => _hasAttributeNames.Contains(name),
        SelectorKeyKind.PseudoClass => _hasPseudoClasses.Contains(name),
        _ => true,
    };

    /// <summary>Whether a selector with a sibling relation tests the name.</summary>
    public bool InSibling(SelectorKeyKind kind, string name) => kind switch
    {
        SelectorKeyKind.Class => _siblingClassNames.Contains(name),
        SelectorKeyKind.Id => _siblingIds.Contains(name),
        SelectorKeyKind.Attribute => _siblingAttributeNames.Contains(name),
        SelectorKeyKind.PseudoClass => _siblingPseudoClasses.Contains(name),
        _ => true,
    };

    /// <summary>The <c>:has()</c> anchors <paramref name="element"/> may match,
    /// as reaches; <see cref="AnchorReach.Unknown"/> when it matches none.</summary>
    public AnchorReach AnchorReachFor(Element element)
    {
        var reach = AnchorReach.Unknown;
        foreach (var has in _has)
        {
            if (has.Reach > reach && MayMatch(element, has.Anchor, interactive: true, exactEmpty: false))
            {
                reach = has.Reach;
            }
        }

        return reach;
    }

    /// <summary>False only when a type, id, class or attribute presence test of
    /// <paramref name="compound"/> other than one for <paramref name="kind"/>
    /// <paramref name="name"/> fails on <paramref name="element"/>.</summary>
    public static bool MayMatchExcept(Element element, CompoundSelector compound, SelectorKeyKind kind, string name)
    {
        foreach (var simple in compound.SimpleSelectors)
        {
            var fails = simple switch
            {
                TypeSelector type => !element.LocalName.Equals(type.LocalName, StringComparison.OrdinalIgnoreCase),
                IdSelector id => !(kind == SelectorKeyKind.Id && id.Id.Equals(name, StringComparison.OrdinalIgnoreCase))
                    && !string.Equals(element.Id, id.Id, StringComparison.OrdinalIgnoreCase),
                ClassSelector c => !(kind == SelectorKeyKind.Class && c.ClassName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    && !HasClassIgnoringCase(element, c.ClassName),
                AttributeSelector attribute => !(kind == SelectorKeyKind.Attribute && attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    && !SelectorMatcher.MatchesAttribute(attribute, element, presenceOnly: true),
                _ => false,
            };
            if (fails)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>False only when a type, id, class or attribute presence test of
    /// <paramref name="compound"/> fails on <paramref name="element"/>.</summary>
    public static bool MayMatchStatic(Element element, CompoundSelector compound)
        => MayMatch(element, compound, interactive: true, exactEmpty: false);

    private void IndexKey(Dictionary<string, KeyInvalidation> keys, string name, ComplexSelector complex, int partIndex,
        HasDependency? has, bool subjectContext)
    {
        // A :has() argument restyles through its anchors.
        if (has is not null)
        {
            return;
        }

        if (!keys.TryGetValue(name, out var key))
        {
            key = new KeyInvalidation();
            keys.Add(name, key);
        }

        var compound = complex.Parts[partIndex].Compound;
        if (subjectContext && partIndex == complex.Parts.Count - 1)
        {
            key.Self.Add(compound);
            return;
        }

        // Inside the argument of a pseudo-class on an ancestor, the subject is
        // a descendant this selector does not name.
        key.Descendants.Add((compound, subjectContext ? complex.Parts[^1].Compound : null));
    }

    private void NoteStructure(ComplexSelector complex, int partIndex, HasDependency? has, bool subjectContext)
    {
        // A :has() argument restyles through its anchors.
        if (has is not null)
        {
            return;
        }

        var compound = complex.Parts[partIndex].Compound;
        var list = subjectContext && partIndex == complex.Parts.Count - 1 ? _structuralSelf : _structuralDescendants;
        if (!list.Contains(compound))
        {
            list.Add(compound);
        }
    }

    private static AnchorReach AnchorReachOf(ComplexSelector complex, int partIndex, bool subjectContext, bool sibling)
        => subjectContext && partIndex == complex.Parts.Count - 1 ? AnchorReach.Self
            : subjectContext && !sibling ? AnchorReach.Subtree
            : AnchorReach.ParentSubtree;

    private void UnionKeys(SelectorDependencies other)
    {
        UnionKeys(_classKeys, other._classKeys);
        UnionKeys(_idKeys, other._idKeys);
        UnionKeys(_attributeKeys, other._attributeKeys);
        UnionKeys(_pseudoClassKeys, other._pseudoClassKeys);
        _structuralSelf.AddRange(other._structuralSelf);
        _structuralDescendants.AddRange(other._structuralDescendants);
    }

    private static void UnionKeys(Dictionary<string, KeyInvalidation> into, Dictionary<string, KeyInvalidation> from)
    {
        foreach (var (name, key) in from)
        {
            if (!into.TryGetValue(name, out var merged))
            {
                merged = new KeyInvalidation();
                into.Add(name, merged);
            }

            merged.Self.AddRange(key.Self);
            merged.Descendants.AddRange(key.Descendants);
        }
    }
}
