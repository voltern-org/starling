using System.Collections.Concurrent;
using Starling.Common.Text;
using Starling.Dom;

namespace Starling.Css.Selectors;

public sealed class SelectorMatchContext
{
    public static SelectorMatchContext Default => new();

    // Standalone matches have no pass in which to reuse an element or a result.
    internal static SelectorMatchContext Empty { get; } = new();

    // :has() results, which hold only while the tree is unchanged. A cascade
    // pass takes a fresh memo through ForPass and may match on several threads.
    private ConcurrentDictionary<HasMatchCacheKey, bool>? _hasMatchCache;

    public Element? HoveredElement { get; init; }
    public Element? ActiveElement { get; init; }
    public Element? FocusedElement { get; init; }

    /// <summary>True when <see cref="FocusedElement"/> matches <c>:focus-visible</c>.</summary>
    public bool FocusVisible { get; init; }
    public Element? TargetElement { get; init; }
    /// <summary>The :scope reference element (Selectors 4 §13.4). If null, the document element acts as scope.</summary>
    public Element? ScopeElement { get; init; }
    // An ownerless sheet adopted by a document has a non-element root.
    // It can anchor combinators without matching the document element.
    internal Document? ScopeDocument { get; init; }
    internal Node? ScopeNode => (Node?)ScopeElement ?? ScopeDocument;
    /// <summary>Target pseudo-element being matched against, or null for the originating element.</summary>
    public PseudoElement? PseudoElement { get; init; }
    /// <summary>The decoded name of a highlight, picker or view transition.</summary>
    public string? PseudoElementArgument { get; init; }
    /// <summary>The classes of a named view transition.</summary>
    public IReadOnlyList<string>? PseudoElementClasses { get; init; }
    /// <summary>Whether the view transition pseudo-element is its parent's only child.</summary>
    public bool PseudoElementIsOnlyChild { get; init; }
    /// <summary>Whether the search result is the current match.</summary>
    public bool PseudoElementIsCurrent { get; init; }
    /// <summary>Document URL for :local-link resolution.</summary>
    public Uri? DocumentUrl { get; init; }
    /// <summary>Set of href strings considered visited. Default privacy stance: empty/null.</summary>
    public IReadOnlySet<string>? VisitedHrefs { get; init; }

    /// <summary>The shadow host when the selector is matched in the context
    /// of a shadow tree (CSS Shadow 1 §3.2.1), else null. The host stands in
    /// for the shadow root and is featureless: only <c>:host</c> matches it.</summary>
    internal Element? ShadowHost { get; init; }

    internal int HasDepth { get; init; }

    internal SelectorMatchContext WithShadowHost(Element? shadowHost) => ReferenceEquals(ShadowHost, shadowHost)
        ? this
        : new()
        {
            HoveredElement = HoveredElement,
            ActiveElement = ActiveElement,
            FocusedElement = FocusedElement,
            FocusVisible = FocusVisible,
            TargetElement = TargetElement,
            ScopeElement = ScopeElement,
            ScopeDocument = ScopeDocument,
            PseudoElement = PseudoElement,
            PseudoElementArgument = PseudoElementArgument,
            PseudoElementClasses = PseudoElementClasses,
            PseudoElementIsOnlyChild = PseudoElementIsOnlyChild,
            PseudoElementIsCurrent = PseudoElementIsCurrent,
            DocumentUrl = DocumentUrl,
            VisitedHrefs = VisitedHrefs,
            ShadowHost = shadowHost,
            HasDepth = HasDepth,
        };

    internal SelectorMatchContext WithScope(Node? scope, bool enterHas = false) => new()
    {
        HoveredElement = HoveredElement,
        ActiveElement = ActiveElement,
        FocusedElement = FocusedElement,
        FocusVisible = FocusVisible,
        TargetElement = TargetElement,
        ScopeElement = scope as Element,
        ScopeDocument = scope as Document,
        PseudoElement = PseudoElement,
        PseudoElementArgument = PseudoElementArgument,
        PseudoElementClasses = PseudoElementClasses,
        PseudoElementIsOnlyChild = PseudoElementIsOnlyChild,
        PseudoElementIsCurrent = PseudoElementIsCurrent,
        DocumentUrl = DocumentUrl,
        VisitedHrefs = VisitedHrefs,
        ShadowHost = ShadowHost,
        HasDepth = enterHas ? HasDepth + 1 : HasDepth,
        _hasMatchCache = ReferenceEquals(scope, ScopeNode) ? _hasMatchCache : null,
    };

    /// <summary>A copy that matches elements, for a selector whose pseudo-element target already matched.</summary>
    internal SelectorMatchContext ForOriginatingElement() => new()
    {
        HoveredElement = HoveredElement,
        ActiveElement = ActiveElement,
        FocusedElement = FocusedElement,
        FocusVisible = FocusVisible,
        TargetElement = TargetElement,
        ScopeElement = ScopeElement,
        ScopeDocument = ScopeDocument,
        PseudoElementIsOnlyChild = PseudoElementIsOnlyChild,
        PseudoElementIsCurrent = PseudoElementIsCurrent,
        DocumentUrl = DocumentUrl,
        VisitedHrefs = VisitedHrefs,
        ShadowHost = ShadowHost,
        HasDepth = HasDepth,
        _hasMatchCache = _hasMatchCache,
    };

    /// <summary>A copy for one pass over an unchanged tree, with its own
    /// <c>:has()</c> memo.</summary>
    internal SelectorMatchContext ForPass() => new()
    {
        HoveredElement = HoveredElement,
        ActiveElement = ActiveElement,
        FocusedElement = FocusedElement,
        FocusVisible = FocusVisible,
        TargetElement = TargetElement,
        ScopeElement = ScopeElement,
        ScopeDocument = ScopeDocument,
        PseudoElement = PseudoElement,
        PseudoElementArgument = PseudoElementArgument,
        PseudoElementClasses = PseudoElementClasses,
        PseudoElementIsOnlyChild = PseudoElementIsOnlyChild,
        PseudoElementIsCurrent = PseudoElementIsCurrent,
        DocumentUrl = DocumentUrl,
        VisitedHrefs = VisitedHrefs,
        ShadowHost = ShadowHost,
        HasDepth = HasDepth,
        _hasMatchCache = new(),
    };

    internal bool TryGetHasMatch(Element scope, SelectorList list, out bool matched)
    {
        if (_hasMatchCache is not null &&
            _hasMatchCache.TryGetValue(new HasMatchCacheKey(scope, list, HasDepth), out matched))
        {
            return true;
        }

        matched = false;
        return false;
    }

    internal void SetHasMatch(Element scope, SelectorList list, bool matched)
    {
        if (ReferenceEquals(this, Empty))
        {
            return;
        }

        var memo = _hasMatchCache ?? Interlocked.CompareExchange(ref _hasMatchCache, new(), null) ?? _hasMatchCache;
        memo[new HasMatchCacheKey(scope, list, HasDepth)] = matched;
    }

    private readonly struct HasMatchCacheKey(Element scope, SelectorList list, int hasDepth) : IEquatable<HasMatchCacheKey>
    {
        private readonly Element _scope = scope;
        private readonly SelectorList _list = list;
        private readonly int _hasDepth = hasDepth;

        public bool Equals(HasMatchCacheKey other)
            => ReferenceEquals(_scope, other._scope)
            && ReferenceEquals(_list, other._list)
            && _hasDepth == other._hasDepth;

        public override bool Equals(object? obj) => obj is HasMatchCacheKey other && Equals(other);

        public override int GetHashCode()
        {
            var h = new HashCode();
            h.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_scope));
            h.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_list));
            h.Add(_hasDepth);
            return h.ToHashCode();
        }
    }
}

public readonly record struct SelectorMatchResult(bool Matched, PseudoElement? Pseudo)
{
    public static SelectorMatchResult NoMatch => new(false, null);
    public static SelectorMatchResult Element => new(true, null);
    public static SelectorMatchResult ForPseudo(PseudoElement? pseudo) => new(true, pseudo);
}

public static class SelectorMatcher
{
    private const int MaxHasDepth = 16;

    private static readonly System.Collections.Frozen.FrozenSet<string> s_htmlCaseInsensitiveAttributes =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(
        [
            "accept", "accept-charset", "align", "alink", "axis", "bgcolor", "charset", "checked", "clear",
            "codetype", "color", "compact", "declare", "defer", "dir", "direction", "disabled", "enctype", "face",
            "frame", "hreflang", "http-equiv", "lang", "language", "link", "media", "method", "multiple", "nohref",
            "noresize", "noshade", "nowrap", "readonly", "rel", "rev", "rules", "scope", "scrolling", "selected",
            "shape", "target", "text", "type", "valign", "valuetype", "vlink",
        ], StringComparer.Ordinal);

    public static bool Matches(SelectorList selectorList, Element element, SelectorMatchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(selectorList);
        ArgumentNullException.ThrowIfNull(element);
        context ??= SelectorMatchContext.Empty;
        var selectors = selectorList.Selectors;
        for (var i = 0; i < selectors.Count; i++)
        {
            if (Matches(selectors[i], element, context))
            {
                return true;
            }
        }
        return false;
    }

    public static bool Matches(ComplexSelector selector, Element element, SelectorMatchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(element);
        context ??= SelectorMatchContext.Empty;
        return MatchWithResult(selector, element, context).Matched;
    }

    /// <summary>Match and return the targeted pseudo-element (if any) for cascade plumbing.</summary>
    public static SelectorMatchResult MatchWithResult(
        ComplexSelector selector,
        Element element,
        SelectorMatchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(element);
        context ??= SelectorMatchContext.Empty;
        if (selector.Parts.Count == 0)
        {
            return SelectorMatchResult.NoMatch;
        }

        // Caller filters by pseudo-element kind: if the caller supplied a PseudoElement filter,
        // the selector must target the same one (or null = originating-element-only rules).
        var target = selector.TargetPseudoElement;
        if (context.PseudoElement is { } requested)
        {
            if (target != requested || selector.FinalPseudoElement != requested
                || !MatchesPseudoElementName(selector.RightmostCompound, context))
            {
                return SelectorMatchResult.NoMatch;
            }

            // [CSS Pseudo 4] 2: past the pseudo-element itself, every compound and every functional argument such as
            // :is(), :not() or :has() selects elements, the originating element and its relatives.
            context = context.ForOriginatingElement();
        }
        else
        {
            if (target is not null)
            {
                return SelectorMatchResult.NoMatch;
            }
        }

        return MatchesFrom(selector, selector.Parts.Count - 1, element, context)
            ? SelectorMatchResult.ForPseudo(target)
            : SelectorMatchResult.NoMatch;
    }

    private static bool MatchesPseudoElementName(CompoundSelector compound, SelectorMatchContext context)
    {
        var selectors = compound.SimpleSelectors;
        for (var i = selectors.Count - 1; i >= 0; i--)
        {
            if (selectors[i] is not PseudoElementSelector pseudo)
            {
                continue;
            }
            if (pseudo is not NamedPseudoElementSelector named)
            {
                return true;
            }
            if (context.PseudoElementArgument is not { } argument)
            {
                return false;
            }
            if (named.Kind == PseudoElement.Picker)
            {
                return AsciiCase.EqualsIgnoreCase(argument, named.Argument);
            }
            if (named.Argument is not null && argument != named.Argument)
            {
                return false;
            }
            return named.Classes.Count == 0 || (context.PseudoElementClasses is { } classes && ContainsAll(classes, named.Classes));
        }
        return true;
    }

    private static bool MatchesFrom(
        ComplexSelector selector,
        int partIndex,
        Element element,
        SelectorMatchContext context)
    {
        var part = selector.Parts[partIndex];
        if (!MatchesCompound(part.Compound, element, context))
        {
            return false;
        }

        return MatchesLeftOf(selector, partIndex, element, context);
    }

    /// <summary>CSS Shadow 1 §3.2.4, §5.4: whether <paramref name="selector"/>,
    /// whose subject is a <c>::slotted()</c> or <c>::part()</c> pseudo-element,
    /// selects <paramref name="subject"/> from <paramref name="originating"/>:
    /// the slot it is assigned to, or the host whose shadow tree maps it to
    /// <paramref name="partNames"/>. The selector's own tree context is
    /// <paramref name="context"/>.</summary>
    internal static bool MatchesShadowPseudoElement(
        ComplexSelector selector,
        Element originating,
        Element subject,
        IReadOnlyCollection<string>? partNames,
        SelectorMatchContext context)
    {
        var target = selector.FinalPseudoElement;
        if (target is PseudoElement.Part or PseudoElement.Slotted)
        {
            target = null;
        }
        if (context.PseudoElement != target)
        {
            return false;
        }
        if (target is not null)
        {
            if (!MatchesPseudoElementName(selector.RightmostCompound, context))
            {
                return false;
            }
            context = context.ForOriginatingElement();
        }

        var compound = selector.RightmostCompound.SimpleSelectors;
        var subjectContext = context.WithShadowHost(null);
        if (ReferenceEquals(originating, context.ShadowHost) && !AllowsShadowHost(compound))
        {
            return false;
        }
        PseudoElementSelector? pseudo = null;
        for (var i = 0; i < compound.Count; i++)
        {
            var simple = compound[i];
            if (pseudo is not null)
            {
                // Pseudo-classes after the pseudo-element test its subject.
                if (simple is PseudoElementSelector following)
                {
                    pseudo = following;
                }
                else if (simple is not PseudoClassSelector state || !MatchesPseudoState(pseudo.Kind, state, subject, subjectContext))
                {
                    return false;
                }

                continue;
            }

            if (simple is PseudoElementSelector element)
            {
                pseudo = element;
                var matched = element switch
                {
                    SlottedSelector slotted => MatchesCompound(slotted.Argument, subject, subjectContext),
                    PartSelector part => partNames is not null && ContainsAll(partNames, part.Names),
                    _ => false,
                };
                if (!matched)
                {
                    return false;
                }

                continue;
            }

            if (!MatchesSimple(simple, originating, context))
            {
                return false;
            }
        }

        return pseudo is not null && MatchesLeftOf(selector, selector.Parts.Count - 1, originating, context);
    }

    private static bool ContainsAll(IReadOnlyCollection<string> names, IReadOnlyList<string> required)
    {
        for (var i = 0; i < required.Count; i++)
        {
            if (!names.Contains(required[i]))
            {
                return false;
            }
        }

        return true;
    }

    // The combinators left of the part at partIndex, whose compound matched element.
    private static bool MatchesLeftOf(
        ComplexSelector selector,
        int partIndex,
        Element element,
        SelectorMatchContext context)
    {
        var part = selector.Parts[partIndex];
        if (partIndex == 0)
        {
            return true;
        }

        // The host replaces the shadow root of its tree, so it has no parent
        // and no siblings there.
        if (ReferenceEquals(element, context.ShadowHost))
        {
            return false;
        }

        // Explicit pointer walks (nearest-first, same order as the old Ancestors()/
        // PreviousElementSiblings() iterators): the LINQ Any + iterator pair here was a
        // dominant per-match allocation source in page-load GC profiles.
        switch (part.CombinatorFromPrevious)
        {
            case SelectorCombinator.Child:
                return ParentInTree(element, context) is { } parent
                    ? MatchesFrom(selector, partIndex - 1, parent, context)
                    : MatchesScopeDocument(element, selector, partIndex, context);
            case SelectorCombinator.Descendant:
                var top = element;
                while (!ReferenceEquals(top, context.ShadowHost) && ParentInTree(top, context) is { } ancestor)
                {
                    if (MatchesFrom(selector, partIndex - 1, ancestor, context))
                    {
                        return true;
                    }
                    top = ancestor;
                }
                return MatchesScopeDocument(top, selector, partIndex, context);
            case SelectorCombinator.NextSibling:
                return PreviousElementSibling(element) is { } sibling &&
                    MatchesFrom(selector, partIndex - 1, sibling, context);
            case SelectorCombinator.SubsequentSibling:
                for (var prior = PreviousElementSibling(element); prior is not null; prior = PreviousElementSibling(prior))
                {
                    if (MatchesFrom(selector, partIndex - 1, prior, context))
                    {
                        return true;
                    }
                }
                return false;
            case SelectorCombinator.Column: // column combinator '||' is not implemented yet
            default:
                return false;
        }
    }

    private static bool MatchesScopeDocument(Element top, ComplexSelector selector, int partIndex, SelectorMatchContext context)
        => context.ScopeDocument is { } document && ReferenceEquals(top.ParentNode, document) && partIndex == 1
            && NamesScopeDocument(selector.Parts[0].Compound);

    // A virtual root has no element features. Only a reference to the
    // scoping root, optionally through a logical selector, can name it.
    private static bool NamesScopeDocument(CompoundSelector compound)
    {
        foreach (var simple in compound.SimpleSelectors)
        {
            if (simple is NestingSelector or PseudoClassSelector { Name: "scope" })
            {
                continue;
            }
            if (simple is PseudoClassSelector { Name: "is" or "where" or "matches", Argument: SelectorList list }
                && list.Selectors.Any(static item => item.Parts.Count == 1 && NamesScopeDocument(item.RightmostCompound)))
            {
                continue;
            }
            return false;
        }
        return compound.SimpleSelectors.Count != 0;
    }

    public static bool Matches(CompoundSelector selector, Element element, SelectorMatchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(element);
        context ??= SelectorMatchContext.Empty;
        return MatchesCompound(selector, element, context);
    }

    // Selectors 4 §3.2. A featureless host can match a logical combination
    // only if some argument can target it. In particular, negating an
    // ineligible selector cannot turn it into an eligible one.
    private static bool AllowsShadowHost(IReadOnlyList<SimpleSelector> simples)
    {
        var namesHost = false;
        for (var i = 0; i < simples.Count; i++)
        {
            switch (simples[i])
            {
                case PseudoElementSelector:
                    return namesHost;
                case NestingSelector or PseudoClassSelector { Name: "host" or "host-context" or "scope" }:
                    namesHost = true;
                    break;
                case PseudoClassSelector { Name: "has" }:
                    // Only alongside another selector allowed to match the host.
                    break;
                case PseudoClassSelector { Name: "is" or "where" or "matches" or "not", Argument: SelectorList list }
                    when AllowsShadowHost(list):
                    namesHost = true;
                    break;
                default:
                    return false;
            }
        }
        return namesHost;
    }

    private static bool AllowsShadowHost(SelectorList list)
    {
        for (var i = 0; i < list.Selectors.Count; i++)
        {
            if (list.Selectors[i] is { Parts.Count: > 0 } argument && AllowsShadowHost(argument.RightmostCompound.SimpleSelectors))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesCompound(CompoundSelector selector, Element element, SelectorMatchContext context)
    {
        // Indexed loop: SimpleSelectors is interface-typed, so foreach boxes a List enumerator
        // per compound check — measured as a top allocator during page-load selector matching.
        var simples = selector.SimpleSelectors;

        if (ReferenceEquals(element, context.ShadowHost) && !AllowsShadowHost(simples))
        {
            return false;
        }
        PseudoElementSelector? target = null;
        for (var i = 0; i < simples.Count; i++)
        {
            var simple = simples[i];
            // Pseudo-element selectors are filtered at the ComplexSelector level via MatchWithResult.
            // They don't add a per-element constraint, so they pass here as long as they're terminal.
            if (simple is PseudoElementSelector pseudo)
            {
                target = pseudo;
                continue;
            }
            if (target is not null && simple is PseudoClassSelector after)
            {
                if (!MatchesPseudoState(target.Kind, after, element, context))
                {
                    return false;
                }
                continue;
            }

            if (!MatchesSimple(simple, element, context))
            {
                return false;
            }
        }

        return true;
    }

    // Transition and search pseudo-classes describe the generated subject,
    // independent of the originating element's siblings and state.
    private static bool MatchesPseudoState(PseudoElement target, PseudoClassSelector pseudo, Element element,
        SelectorMatchContext context) => target switch
    {
        PseudoElement.SearchText => context.PseudoElementIsCurrent == (pseudo.Name == "current"),
        _ when target.IsNamedViewTransition() => context.PseudoElementIsOnlyChild,
        _ => MatchesPseudoClass(pseudo, element, context),
    };

    private static bool MatchesSimple(SimpleSelector selector, Element element, SelectorMatchContext context)
        => selector switch
        {
            TypeSelector type => MatchesType(type, element),
            UniversalSelector universal => MatchesUniversal(universal, element),
            NestingSelector => ReferenceEquals(ScopeElement(context, element), element),
            IdSelector id => element.OwnerDocument?.Mode == QuirksMode.Quirks
                ? AsciiCase.EqualsIgnoreCase(element.Id, id.Id)
                : element.Id.Equals(id.Id, StringComparison.Ordinal),
            ClassSelector @class => MatchesClass(element, @class.ClassName),
            ClassPrefixSelector prefix => MatchesClassPrefix(element.ClassName, prefix.Prefix,
                element.OwnerDocument?.Mode == QuirksMode.Quirks),
            AttributeSelector attribute => MatchesAttribute(attribute, element),
            PseudoClassSelector pseudo => MatchesPseudoClass(pseudo, element, context),
            PseudoElementSelector => true, // handled at complex-selector level
            _ => false,
        };

    private static bool MatchesClass(Element element, string name)
    {
        if (element.ClassesForMatching is not { } classes)
        {
            return false;
        }

        if (element.OwnerDocument?.Mode != QuirksMode.Quirks)
        {
            // HasToken permits an escaped space in the selector. It
            // simply matches no class token.
            return classes.HasToken(name);
        }

        foreach (var token in classes)
        {
            if (AsciiCase.EqualsIgnoreCase(token, name))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesClassPrefix(ReadOnlySpan<char> classes, ReadOnlySpan<char> prefix, bool quirks)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.ClassPrefix(classes, prefix, quirks) is { } matches)
        {
            return matches;
        }
#endif
        foreach (var range in classes.SplitAny(" \t\n\f\r"))
        {
            var token = classes[range];
            if (token.Length > prefix.Length && token[prefix.Length] != '-'
                && (quirks ? AsciiCase.StartsWithIgnoreCase(token, prefix) : token.StartsWith(prefix)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesType(TypeSelector selector, Element element)
    {
        // HTML §4.16.2 folds the selector, never the element's local name.
        var html = element.Namespace == Element.HtmlNamespace && element.OwnerDocument?.IsHtml != false;
        return element.LocalName == (html ? selector.HtmlLocalName : selector.LocalName)
            && MatchesNamespace(selector.NamespaceUri, element);
    }

    private static bool MatchesUniversal(UniversalSelector selector, Element element)
        => MatchesNamespace(selector.NamespaceUri, element);

    // CSS Namespaces 3 §5: null matches any namespace, empty only no namespace.
    private static bool MatchesNamespace(string? uri, Element element)
        => uri is null || string.Equals(element.Namespace ?? string.Empty, uri, StringComparison.Ordinal);

    internal static bool MatchesAttribute(AttributeSelector selector, Element element, bool presenceOnly = false)
    {
        if (!element.HasAttributes())
        {
            return false;
        }

        // Selectors 4 §6.1: the name is ASCII case-insensitive only for an HTML
        // element in an HTML document.
        var html = element.Namespace == Element.HtmlNamespace && (element.OwnerDocument?.IsHtml ?? true);
        var name = html ? selector.Name : selector.WrittenName;

        // HTML §4.16.2: these attributes of HTML elements compare without case
        // unless the selector says otherwise.
        var htmlDefaultInsensitive = html && s_htmlCaseInsensitiveAttributes.Contains(selector.Name);
        var attributes = element.Attributes;
        for (var i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            if ((selector.NamespaceUri is null || (attribute.Namespace ?? string.Empty) == selector.NamespaceUri) &&
                attribute.LocalName.Equals(name, StringComparison.Ordinal) &&
                (presenceOnly || MatchesAttributeValue(selector, attribute.Value, htmlDefaultInsensitive && attribute.Namespace is null)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAttributeValue(AttributeSelector selector, string actual, bool htmlDefaultInsensitive)
    {
        if (selector.Operator == AttributeOperator.Exists)
        {
            return true;
        }

        var expected = selector.Value ?? string.Empty;

        // Selectors 4 §6.2: an empty value makes ^=, $= and *= match nothing.
        if (expected.Length == 0 && selector.Operator is AttributeOperator.Prefix or AttributeOperator.Suffix or AttributeOperator.Substring)
        {
            return false;
        }

        var ignoreCase = selector.Case switch
        {
            AttributeValueCase.Insensitive => true,
            AttributeValueCase.Sensitive => false,
            _ => htmlDefaultInsensitive,
        };
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.AttributeValue(actual, expected, (int)selector.Operator, ignoreCase) is { } matches)
        {
            return matches;
        }
#endif
        // Selectors 4 §6.3: `i` and the HTML default compare ASCII case-insensitively.
        if (ignoreCase)
        {
            return selector.Operator switch
            {
                AttributeOperator.Equals => AsciiCase.EqualsIgnoreCase(actual, expected),
                AttributeOperator.Includes => ContainsAttributeWord(actual, expected, ignoreCase: true),
                AttributeOperator.DashMatch => AsciiCase.StartsWithIgnoreCase(actual, expected) &&
                    (actual.Length == expected.Length || actual[expected.Length] == '-'),
                AttributeOperator.Prefix => AsciiCase.StartsWithIgnoreCase(actual, expected),
                AttributeOperator.Suffix => AsciiCase.EndsWithIgnoreCase(actual, expected),
                AttributeOperator.Substring => AsciiCase.ContainsIgnoreCase(actual, expected),
                _ => false,
            };
        }

        return selector.Operator switch
        {
            AttributeOperator.Equals => actual.Equals(expected, StringComparison.Ordinal),
            AttributeOperator.Includes => ContainsAttributeWord(actual, expected, ignoreCase: false),
            AttributeOperator.DashMatch => actual.StartsWith(expected, StringComparison.Ordinal) &&
                (actual.Length == expected.Length || actual[expected.Length] == '-'),
            AttributeOperator.Prefix => actual.StartsWith(expected, StringComparison.Ordinal),
            AttributeOperator.Suffix => actual.EndsWith(expected, StringComparison.Ordinal),
            AttributeOperator.Substring => actual.Contains(expected, StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool ContainsAttributeWord(ReadOnlySpan<char> value, ReadOnlySpan<char> expected, bool ignoreCase)
    {
        int start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] is not (' ' or '\t' or '\n' or '\r' or '\f'))
            {
                continue;
            }

            if (i > start && WordEquals(value[start..i], expected, ignoreCase))
            {
                return true;
            }
            start = i + 1;
        }
        return start < value.Length && WordEquals(value[start..], expected, ignoreCase);
    }

    private static bool WordEquals(ReadOnlySpan<char> word, ReadOnlySpan<char> expected, bool ignoreCase)
        => ignoreCase ? AsciiCase.EqualsIgnoreCase(word, expected) : word.SequenceEqual(expected);

    private static bool MatchesPseudoClass(
        PseudoClassSelector selector,
        Element element,
        SelectorMatchContext context)
        => selector.Name switch
        {
            "root" => element.OwnerDocument?.DocumentElement == element,
            "scope" => ReferenceEquals(ScopeElement(context, element), element),
            "empty" => IsEmpty(element),
            "first-child" => PreviousElementSibling(element) is null,
            "last-child" => NextElementSibling(element) is null,
            "only-child" => PreviousElementSibling(element) is null && NextElementSibling(element) is null,
            "first-of-type" => !HasPrecedingSiblingOfSameType(element),
            "last-of-type" => !HasFollowingSiblingOfSameType(element),
            "only-of-type" => !HasPrecedingSiblingOfSameType(element) &&
                !HasFollowingSiblingOfSameType(element),
            "nth-child" => MatchesNth(selector.Argument, element, context, ofType: false, fromEnd: false),
            "nth-last-child" => MatchesNth(selector.Argument, element, context, ofType: false, fromEnd: true),
            "nth-of-type" => selector.Argument is NthPattern nth1 && nth1.Matches(ElementIndex(element, ofType: true, fromEnd: false)),
            "nth-last-of-type" => selector.Argument is NthPattern nth2 && nth2.Matches(ElementIndex(element, ofType: true, fromEnd: true)),
            "is" or "where" or "matches" => selector.Argument is SelectorList list && Matches(list, element, context),
            "not" => selector.Argument is SelectorList listN && !Matches(listN, element, context),
            "has" => MatchesHas(selector.Argument, element, context),
            "has-slotted" => MatchesHasSlotted(element, selector.Argument as SelectorList, context),
            "lang" => LanguageRange.Matches(element, selector.Argument),
            "dir" => selector.Argument is string dir && MatchesDirection(element, dir),
            "heading" => MatchesHeading(selector.Argument, element),
            // An element is :hover when the pointer is over it OR any of its
            // descendants, so the hovered element and every ancestor match
            // (mirrors :focus-within). The host passes the innermost hovered
            // element as HoveredElement.
            "hover" => context.HoveredElement is not null &&
                (context.HoveredElement == element || HasAncestor(context.HoveredElement, element)),
            "active" => context.ActiveElement is { } active && MatchesActive(element, active),
            "focus" => FocusOf(context, element, out _) is { } focused && HasFocus(element, focused),
            "focus-visible" => FocusOf(context, element, out var visible) == element && visible,
            "focus-within" => FocusOf(context, element, out _) is { } focusedWithin && IsFlatInclusiveAncestor(element, focusedWithin),
            "target" => TargetOf(context, element) == element,
            "target-within" => TargetOf(context, element) is { } target &&
                (target == element || HasAncestor(target, element)),
            "checked" => element.LocalName switch
            {
                "input" => HtmlFormControls.Checked(element),
                "option" => HtmlFormControls.OptionSelected(element),
                _ => false,
            },
            "disabled" => CanBeDisabled(element) && HtmlFormControls.IsActuallyDisabled(element),
            "enabled" => CanBeDisabled(element) && !HtmlFormControls.IsActuallyDisabled(element),
            "required" => HtmlFormControls.MatchesRequired(element),
            "optional" => HtmlFormControls.MatchesOptional(element),
            "placeholder-shown" => HtmlFormControls.MatchesPlaceholderShown(element),
            "read-only" => !IsReadWrite(element),
            "read-write" => IsReadWrite(element),
            "valid" => HtmlFormControls.MatchesValid(element),
            "invalid" => HtmlFormControls.MatchesInvalid(element),
            "user-valid" => HtmlFormControls.MatchesUserValid(element),
            "user-invalid" => HtmlFormControls.MatchesUserInvalid(element),
            "in-range" => HtmlFormControls.MatchesInRange(element),
            "out-of-range" => HtmlFormControls.MatchesOutOfRange(element),
            "indeterminate" => HtmlFormControls.MatchesIndeterminate(element),
            "default" => HtmlFormControls.IsDefault(element),
            "defined" => element.CustomElementState is CustomElementState.Uncustomized or CustomElementState.Custom,
            "state" => selector.Argument is string state && element.CustomStates?.Contains(state) == true,
            // CSS Shadow 1 §3.2.3: the host matches its argument as it would
            // outside its shadow tree, where it has features.
            "host" => ReferenceEquals(context.ShadowHost, element)
                && (selector.Argument is null || (selector.Argument is SelectorList hostArgument && MatchesOutside(hostArgument, element, context))),
            "host-context" => ReferenceEquals(context.ShadowHost, element)
                && selector.Argument is SelectorList contextArgument && MatchesHostContext(contextArgument, element, context),
            // HTML §16.4.4: details and dialog elements with the open attribute, and a select whose picker shows.
            "open" => element.Namespace == Element.HtmlNamespace
                && (element.LocalName is "details" or "dialog" ? element.HasAttribute("open")
                    : element.LocalName == "select" && HtmlSelectPicker.IsOpen(element)),
            "any-link" => IsAnyLink(element),
            "link" => IsAnyLink(element) && !IsVisited(element, context),
            "visited" => false, // privacy default: never match
            "local-link" => IsLocalLink(element, context),
            "popover-open" => HtmlPopover.IsOpen(element),
            "modal" => HtmlDialog.IsModal(element),
            // Stubs that parse but never match until state model lands:
            "blank" or "autofill" or "fullscreen" or "picture-in-picture" or
            "playing" or "paused" or "muted" or "volume-locked" or "current" or "past" or "future" => false,
            _ => false,
        };

    // Selectors 4 §14.1: without a scoping root, :scope is the root element.
    private static Element? ScopeElement(SelectorMatchContext context, Element element)
        => context.ScopeDocument is null ? context.ScopeElement ?? element.OwnerDocument?.DocumentElement : null;

    // CSS Shadow 1 §3.2.5. The slot's own fallback is not an assignment.
    // A nested assigned slot, however, contributes its flattened fallback.
    private static bool MatchesHasSlotted(Element slot, SelectorList? filter, SelectorMatchContext context)
    {
        if (!FlatTree.IsSlotElement(slot) || slot.GetRootNode(default) is not ShadowRoot root)
        {
            return false;
        }

        var nodes = root.AssignedNodes(slot);
        if (nodes.Count == 0)
        {
            return false;
        }

        var outside = filter is null ? context : context.WithShadowHost(null);
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node is Element nested && FlatTree.IsSlotElement(nested) && nested.IsInShadowTree)
            {
                var flattened = nested.AssignedNodes(new AssignedNodesOptions(Flatten: true));
                for (var j = 0; j < flattened.Count; j++)
                {
                    if (filter is null || (flattened[j] is Element item && Matches(filter, item, outside)))
                    {
                        return true;
                    }
                }
            }
            else if (filter is null || (node is Element item && Matches(filter, item, outside)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesOutside(SelectorList list, Element element, SelectorMatchContext context)
        => Matches(list, element, context.WithShadowHost(null));

    // The host or a shadow-including ancestor of it matches the argument.
    private static bool MatchesHostContext(SelectorList list, Element host, SelectorMatchContext context)
    {
        var outside = context.WithShadowHost(null);
        for (Node? node = host; node is not null; node = node is ShadowRoot root ? root.Host : node.ParentNode)
        {
            if (node is Element element && Matches(list, element, outside))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesNth(
        object? argument,
        Element element,
        SelectorMatchContext context,
        bool ofType,
        bool fromEnd)
    {
        var (pattern, ofSelector) = argument switch
        {
            NthArgument na => (na.Pattern, na.OfSelector),
            NthPattern np => (np, (SelectorList?)null),
            _ => (null!, (SelectorList?)null),
        };
        if (pattern is null)
        {
            return false;
        }

        if (ofSelector is null)
        {
            return pattern.Matches(ElementIndex(element, ofType, fromEnd));
        }

        // Only matching siblings on the counting side contribute to the index.
        if (!Matches(ofSelector, element, context))
        {
            return false;
        }

        var index = 1;
        var sibling = fromEnd ? NextElementSibling(element) : PreviousElementSibling(element);
        while (sibling is not null)
        {
            if (Matches(ofSelector, sibling, context))
            {
                index++;
            }

            sibling = fromEnd ? NextElementSibling(sibling) : PreviousElementSibling(sibling);
        }
        return pattern.Matches(index);
    }

    private static bool MatchesHas(object? argument, Element element, SelectorMatchContext context)
    {
        if (argument is not SelectorList list)
        {
            return false;
        }

        if (context.HasDepth >= MaxHasDepth)
        {
            return false; // depth bound — Selectors 4 §16.8
        }

        if (context.TryGetHasMatch(element, list, out var cached))
        {
            return cached;
        }

        // The relative anchor is independent of :scope. In a shadow sheet the
        // host stands for the root, which has neither light children nor siblings.
        Node anchor = ReferenceEquals(element, context.ShadowHost) ? element.ShadowRoot! : element;
        SelectorMatchContext? scoped = null;
        var selectors = list.Selectors;
        for (var i = 0; i < selectors.Count; i++)
        {
            var selector = selectors[i];
            if (selector.Parts.Count == 0)
            {
                continue;
            }

            // Only pseudo-classes can observe the :has() depth.
            var searchContext = NeedsHasScope(selector)
                ? scoped ??= context.WithScope(context.ScopeNode, enterHas: true)
                : context;
            if (MatchesRelative(selector, anchor, searchContext))
            {
                context.SetHasMatch(element, list, true);
                return true;
            }
        }

        context.SetHasMatch(element, list, false);
        return false;
    }

    private static bool NeedsHasScope(ComplexSelector selector)
    {
        var parts = selector.Parts;
        for (var i = 0; i < parts.Count; i++)
        {
            var simples = parts[i].Compound.SimpleSelectors;
            for (var j = 0; j < simples.Count; j++)
            {
                if (simples[j] is PseudoClassSelector)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesRelative(ComplexSelector selector, Node scope, SelectorMatchContext context)
    {
        var first = selector.Parts[0];
        var leading = first.CombinatorFromPrevious;
        var last = selector.Parts.Count - 1;
        if (last == 0 && leading is SelectorCombinator.Child or SelectorCombinator.NextSibling or SelectorCombinator.SubsequentSibling)
        {
            // The walk itself satisfies the combinator. Do not search backwards
            // again for the anchor on every subsequent sibling.
            var candidate = leading == SelectorCombinator.Child ? scope.FirstElementChild : NextElementSibling(scope);
            while (candidate is not null)
            {
                if (MatchesCompound(first.Compound, candidate, context))
                {
                    return true;
                }

                if (leading == SelectorCombinator.NextSibling)
                {
                    break;
                }
                candidate = NextElementSibling(candidate);
            }
            return false;
        }

        var siblings = leading is SelectorCombinator.NextSibling or SelectorCombinator.SubsequentSibling;
        var boundary = siblings ? scope.ParentNode : scope;
        for (var node = siblings ? scope.NextSibling : scope.FirstChild; node is not null; node = node.NextInSubtree(boundary))
        {
            if (node is Element candidate && MatchScopedFrom(selector, last, candidate, scope, context))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchScopedFrom(
        ComplexSelector selector,
        int partIndex,
        Element element,
        Node scope,
        SelectorMatchContext context)
    {
        var part = selector.Parts[partIndex];
        if (!MatchesCompound(part.Compound, element, context))
        {
            return false;
        }

        if (partIndex == 0)
        {
            // For :has(F), the leftmost part is anchored relative to scope according to its leading combinator.
            return part.CombinatorFromPrevious switch
            {
                // The search already holds only descendants when nothing walked up.
                SelectorCombinator.None => selector.Parts.Count == 1 || scope.Contains(element.ParentNode),
                SelectorCombinator.Child => element.ParentNode == scope,
                SelectorCombinator.Descendant => scope.Contains(element),
                SelectorCombinator.NextSibling => PreviousElementSibling(element) == scope,
                SelectorCombinator.SubsequentSibling => HasPrecedingSibling(element, scope),
                _ => false,
            };
        }

        // Same allocation-free walks as MatchesFrom; order matches the old iterators.
        switch (part.CombinatorFromPrevious)
        {
            case SelectorCombinator.Child:
                return ParentElement(element) is { } parent &&
                    MatchScopedFrom(selector, partIndex - 1, parent, scope, context);
            case SelectorCombinator.Descendant:
                for (var ancestor = ParentElement(element); ancestor is not null; ancestor = ParentElement(ancestor))
                {
                    if (MatchScopedFrom(selector, partIndex - 1, ancestor, scope, context))
                    {
                        return true;
                    }
                }
                return false;
            case SelectorCombinator.NextSibling:
                return PreviousElementSibling(element) is { } sibling &&
                    MatchScopedFrom(selector, partIndex - 1, sibling, scope, context);
            case SelectorCombinator.SubsequentSibling:
                for (var prior = PreviousElementSibling(element); prior is not null; prior = PreviousElementSibling(prior))
                {
                    if (MatchScopedFrom(selector, partIndex - 1, prior, scope, context))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static bool IsEmpty(Element element)
    {
        for (var child = element.FirstChild; child is not null; child = child.NextSibling)
        {
            var nonEmpty = child switch
            {
                Element => true,
                Text text => text.Data.Length != 0,
                _ => false,
            };
            if (nonEmpty)
            {
                return false;
            }
        }
        return true;
    }

    // Bare :heading tests only the HTML element name. :heading() uses the
    // computed level after applying the element's and its ancestors' offsets.
    private static bool MatchesHeading(object? argument, Element element) => argument switch
    {
        null => HtmlHeading.Rank(element) != 0,
        HeadingArgument { IsValid: true } heading =>
            HtmlHeading.Level(element) is > 0 and var level && heading.Levels.Contains(level),
        _ => false,
    };

    private static bool MatchesDirection(Element element, string direction)
        => AsciiCase.EqualsIgnoreCase(direction, HtmlDirectionality.IsRightToLeft(element) ? "rtl" : "ltr");

    private static bool CanBeDisabled(Element element)
        => element.IsFormAssociatedCustomElement || element is
        {
            Namespace: Element.HtmlNamespace,
            LocalName: "input" or "select" or "textarea" or "button" or "fieldset" or "option" or "optgroup",
        };

    // HTML §4.16.3: a mutable input or textarea, or an editing host or editable element.
    private static bool IsReadWrite(Element element)
    {
        if (HtmlFormControls.IsMutableTextField(element) is { } mutable)
        {
            return mutable;
        }

        return Starling.Dom.Editing.EditingHost.IsContentEditable(element);
    }

    private static bool IsAnyLink(Element element)
        => element.LocalName is "a" or "area" && element.HasAttribute("href");

    private static bool IsVisited(Element element, SelectorMatchContext context)
    {
        if (context.VisitedHrefs is null)
        {
            return false;
        }

        var href = element.GetAttribute("href");
        return href is not null && context.VisitedHrefs.Contains(href);
    }

    private static bool IsLocalLink(Element element, SelectorMatchContext context)
    {
        if (!IsAnyLink(element))
        {
            return false;
        }

        if (context.DocumentUrl is null)
        {
            return false;
        }

        var href = element.GetAttribute("href");
        if (string.IsNullOrEmpty(href))
        {
            return false;
        }

        if (!Uri.TryCreate(context.DocumentUrl, href, out var resolved))
        {
            return false;
        }

        return resolved.Scheme == context.DocumentUrl.Scheme &&
            resolved.Host.Equals(context.DocumentUrl.Host, StringComparison.OrdinalIgnoreCase) &&
            resolved.AbsolutePath.Equals(context.DocumentUrl.AbsolutePath, StringComparison.Ordinal);
    }

    private static int ElementIndex(Element element, bool ofType, bool fromEnd)
    {
        // A parent-less element is its own only child (Selectors 4 §child-index): it is the
        // first/last/only child, so child-indexed pseudos count it at index 1. WPT
        // child-indexed-pseudo-class.html asserts a detached div matches :nth-child(1)/:nth-child(n).
        if (element.ParentNode is null)
        {
            return 1;
        }

        // Walk sibling pointers from the element itself instead of enumerating the parent's
        // child list (avoids the ChildNodes iterator + OfType/Reverse wrappers per nth check).
        var index = 1; // the element always counts itself
        if (fromEnd)
        {
            for (var sibling = NextElementSibling(element); sibling is not null; sibling = NextElementSibling(sibling))
            {
                if (!ofType || SameType(sibling, element))
                {
                    index++;
                }
            }
        }
        else
        {
            for (var sibling = PreviousElementSibling(element); sibling is not null; sibling = PreviousElementSibling(sibling))
            {
                if (!ofType || SameType(sibling, element))
                {
                    index++;
                }
            }
        }

        return index;
    }

    private static bool SameType(Element left, Element right)
        => left.Namespace == right.Namespace && left.LocalName == right.LocalName;

    private static Element? ParentElement(Element element) => element.ParentNode as Element;

    // The parent for a combinator: in the context of a shadow tree the host
    // is the parent of the shadow root's children.
    private static Element? ParentInTree(Element element, SelectorMatchContext context) =>
        element.ParentNode switch
        {
            Element parent => parent,
            ShadowRoot shadow when ReferenceEquals(shadow.Host, context.ShadowHost) => shadow.Host,
            _ => null,
        };

    // [HTML] :active matches the element being activated and its flat-tree ancestors, and the labeled control of
    // a label that matches :active.
    private static bool MatchesActive(Element element, Element active)
    {
        for (Node? node = active; node is not null; node = node.ParentNode is ShadowRoot root ? root.Host : node.ParentNode)
        {
            if (ReferenceEquals(node, element))
            {
                return true;
            }

            if (node is Element { LocalName: "label" } label && label.Namespace == Element.HtmlNamespace
                && ReferenceEquals(HtmlFormControls.LabeledControl(label), element))
            {
                return true;
            }
        }

        return false;
    }

    // The focused element the context names, else the element's document's, so selector queries and style reads
    // outside a session see focus.
    private static Element? FocusOf(SelectorMatchContext context, Element element, out bool visible)
    {
        if (context.FocusedElement is { } focused)
        {
            visible = context.FocusVisible;
            return focused;
        }

        var document = element.OwnerDocument;
        visible = document?.FocusVisible ?? false;
        return document?.FocusedElement;
    }

    private static Element? TargetOf(SelectorMatchContext context, Element element)
        => context.TargetElement ?? element.OwnerDocument?.TargetElement;

    // [HTML] an element has the focus when it is focused, or when it is a host whose shadow tree holds the focused
    // element, at any depth of nested shadow trees.
    private static bool HasFocus(Element element, Element focused)
    {
        for (Node? node = focused; node is not null; node = (node.GetRootNode(default) as ShadowRoot)?.Host)
        {
            if (ReferenceEquals(node, element))
            {
                return true;
            }
        }

        return false;
    }

    // [Selectors 4] :focus-within looks at flat-tree descendants.
    private static bool IsFlatInclusiveAncestor(Element ancestor, Node node)
    {
        for (Node? current = node; current is not null; current = FlatParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;

        static Node? FlatParent(Node node)
        {
            if (node.ParentNode is Element { ShadowRoot: { } shadow } && node is Element or Text)
            {
                return shadow.AssignedSlot(node);
            }

            return node.ParentNode is ShadowRoot root ? root.Host : node.ParentNode;
        }
    }

    private static bool HasAncestor(Element element, Element candidate)
    {
        for (var current = ParentElement(element); current is not null; current = ParentElement(current))
        {
            if (current == candidate)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasPrecedingSibling(Element element, Node candidate)
    {
        for (var sibling = PreviousElementSibling(element); sibling is not null; sibling = PreviousElementSibling(sibling))
        {
            if (sibling == candidate)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasPrecedingSiblingOfSameType(Element element)
    {
        for (var sibling = PreviousElementSibling(element); sibling is not null; sibling = PreviousElementSibling(sibling))
        {
            if (SameType(sibling, element))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasFollowingSiblingOfSameType(Element element)
    {
        for (var sibling = NextElementSibling(element); sibling is not null; sibling = NextElementSibling(sibling))
        {
            if (SameType(sibling, element))
            {
                return true;
            }
        }
        return false;
    }

    private static Element? PreviousElementSibling(Element element)
    {
        for (var sibling = element.PreviousSibling; sibling is not null; sibling = sibling.PreviousSibling)
        {
            if (sibling is Element siblingElement)
            {
                return siblingElement;
            }
        }

        return null;
    }

    private static Element? NextElementSibling(Node element)
    {
        for (var sibling = element.NextSibling; sibling is not null; sibling = sibling.NextSibling)
        {
            if (sibling is Element siblingElement)
            {
                return siblingElement;
            }
        }

        return null;
    }
}
