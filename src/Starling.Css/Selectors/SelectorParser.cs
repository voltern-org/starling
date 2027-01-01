using System.Collections.Frozen;
using System.Globalization;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Selectors;

public sealed class SelectorParser
{
    // Pseudo-classes the matcher evaluates. The DOM query path rejects any other
    // name, because Selectors 4 treats an unsupported pseudo-class as invalid.
    private static readonly FrozenSet<string> KnownPseudoClasses = FrozenSet.ToFrozenSet(
    [
        "root", "scope", "empty", "first-child", "last-child", "only-child", "first-of-type",
        "last-of-type", "only-of-type", "hover", "active", "focus", "focus-visible", "focus-within",
        "target", "target-within", "checked", "disabled", "enabled", "required", "optional",
        "placeholder-shown", "read-only", "read-write", "indeterminate", "default", "defined", "host",
        "any-link", "link", "visited", "local-link", "valid", "invalid", "user-valid", "user-invalid",
        "in-range", "out-of-range", "blank", "autofill", "fullscreen", "modal", "picture-in-picture",
        "playing", "paused", "muted", "volume-locked", "current", "past", "future", "heading", "popover-open",
        "open", "has-slotted", "target-current", "target-before", "target-after",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> KnownFunctionalPseudoClasses = FrozenSet.ToFrozenSet(
    [
        "nth-child", "nth-last-child", "nth-of-type", "nth-last-of-type", "is", "where", "matches",
        "not", "has", "has-slotted", "lang", "dir", "heading", "host", "host-context", "current", "state",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> ReservedIdentifiers = FrozenSet.ToFrozenSet(
        ["initial", "inherit", "unset", "revert", "revert-layer", "revert-rule", "default"], StringComparer.OrdinalIgnoreCase);

    [Flags]
    private enum Restrictions
    {
        None = 0,
        Real = 1,
        Compound = 2,
        InsideHas = 4,
        AfterPart = 8,
        Supports = 16,
        AfterSlotted = 32,
        SiblingsOnly = 64,
        LogicalArgument = 128,
    }

    private readonly IReadOnlyList<CssComponentValue> _values;
    private readonly bool _relative;
    private readonly SelectorParseContext _context;
    private readonly Restrictions _restrictions;
    private int _position;

    // Whether a nesting selector `&` was read, here or in a nested argument.
    private bool _sawNesting;

    /// <summary>A parser for a selector list in a context that declares no
    /// namespace prefix.</summary>
    public SelectorParser(IReadOnlyList<CssComponentValue> values)
        : this(values, relative: false, SelectorParseContext.Default)
    {
    }

    // The parser throws FormatException wherever Selectors 4 makes the
    // selector invalid, which invalidates the whole list (Selectors 4 §3.9).
    private SelectorParser(IReadOnlyList<CssComponentValue> values, bool relative, SelectorParseContext context,
        Restrictions restrictions = Restrictions.None)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = values;
        _relative = relative;
        _context = context;
        _restrictions = restrictions;
    }

    // A functional pseudo-class takes real selectors. The bans on nested
    // :has() and on forgiving invalid selectors in selector() apply at any depth.
    private SelectorList ParseChild(IReadOnlyList<CssComponentValue> values,
        Restrictions restrictions = Restrictions.None, bool relative = false)
    {
        var inherited = _restrictions & (Restrictions.InsideHas | Restrictions.Supports);
        if ((restrictions & Restrictions.AfterSlotted) != 0)
        {
            throw new FormatException("No selector can directly follow '::slotted()'.");
        }
        var child = new SelectorParser(values, relative, _context, restrictions | inherited | Restrictions.Real);
        var list = child.ParseSelectorList();
        _sawNesting |= child._sawNesting;
        return list;
    }

    // CSS Conditional 4 §3: selector() accepts a single complex selector
    // and tests every part of it, including the arguments of :is() and :where().
    internal static bool Supports(IReadOnlyList<CssComponentValue> values, SelectorParseContext context)
    {
        try
        {
            var parser = new SelectorParser(values, relative: false, context, Restrictions.Supports);
            return parser.ParseSelectorList().Selectors.Count == 1;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Selectors 4 "parse a selector" for DOM queries such as
    /// <c>querySelector</c> and <c>matches</c>. Unlike style rules, no namespace
    /// prefix is declared, and the whole string must form a valid selector list.</summary>
    /// <exception cref="FormatException">The string is not a valid selector list.</exception>
    public static SelectorList ParseDomSelectorList(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var values = new CssParser(source).ParseComponentValueList();
        return new SelectorParser(values, relative: false, SelectorParseContext.Default).ParseSelectorList();
    }

    /// <summary>Parses a selector list that declares no namespace prefix.</summary>
    /// <exception cref="FormatException">The string is not a valid selector list.</exception>
    public static SelectorList ParseSelectorList(string source) => ParseDomSelectorList(source);

    /// <summary>Parses a selector list that declares no namespace prefix.</summary>
    /// <exception cref="FormatException">The values are not a valid selector list.</exception>
    public static SelectorList ParseSelectorList(IReadOnlyList<CssComponentValue> values)
        => new SelectorParser(values).ParseSelectorList();

    /// <summary>Parses a style rule prelude with the namespace prefixes its
    /// sheet declares and, inside a nesting or scoping rule, what <c>&amp;</c>
    /// stands for.</summary>
    /// <exception cref="FormatException">The values are not a valid selector list.</exception>
    public static SelectorList ParseSelectorList(IReadOnlyList<CssComponentValue> values, SelectorParseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new SelectorParser(values, relative: false, context).ParseSelectorList();
    }

    /// <summary>CSS Nesting 1 §2 and CSS Cascade 6 §2.5.3: parses a relative
    /// selector list. A selector that holds no <c>&amp;</c> is anchored to
    /// <paramref name="anchor"/>, as its descendant unless it starts with
    /// another combinator; the anchor adds no specificity of its own beyond
    /// what it is.</summary>
    public static SelectorList ParseRelativeSelectorList(
        IReadOnlyList<CssComponentValue> values,
        SelectorParseContext context,
        SimpleSelector anchor)
        => ParseRelativeSelectorList(values, context, anchor, Restrictions.None);

    // Scope boundaries are unforgiving lists of real selectors. The CSSOM
    // exposes relative syntax, while the cascade inserts the implied anchor.
    internal static SelectorList ParseScopeBoundary(IReadOnlyList<CssComponentValue> values,
        SelectorParseContext context, bool forCssom)
        => context.Nesting is { } anchor && !forCssom
            ? ParseRelativeSelectorList(values, context, anchor, Restrictions.Real)
            : new SelectorParser(values, context.Nesting is not null, context, Restrictions.Real).ParseSelectorList();

    internal static SelectorList ParseScopedStyleRule(IReadOnlyList<CssComponentValue> values, SelectorParseContext context)
        => new SelectorParser(values, relative: true, context).ParseSelectorList();

    private static SelectorList ParseRelativeSelectorList(
        IReadOnlyList<CssComponentValue> values,
        SelectorParseContext context,
        SimpleSelector anchor,
        Restrictions restrictions)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(anchor);
        var selectors = new List<ComplexSelector>();
        foreach (var piece in SplitTopLevelCommas(values))
        {
            var parser = new SelectorParser(piece, relative: true, context, restrictions);
            var list = parser.ParseSelectorList();
            foreach (var complex in list.Selectors)
            {
                var first = complex.Parts[0];
                if (parser._sawNesting && first.CombinatorFromPrevious == SelectorCombinator.None)
                {
                    selectors.Add(complex);
                    continue;
                }

                var combinator = first.CombinatorFromPrevious == SelectorCombinator.None
                    ? SelectorCombinator.Descendant
                    : first.CombinatorFromPrevious;
                var parts = new List<ComplexSelectorPart>(complex.Parts.Count + 1)
                {
                    new(new CompoundSelector([anchor]), SelectorCombinator.None),
                    first with { CombinatorFromPrevious = combinator },
                };
                for (var i = 1; i < complex.Parts.Count; i++)
                {
                    parts.Add(complex.Parts[i]);
                }

                selectors.Add(new ComplexSelector(parts));
            }
        }

        return new SelectorList(selectors);
    }

    private static List<List<CssComponentValue>> SplitTopLevelCommas(IReadOnlyList<CssComponentValue> values)
    {
        var pieces = new List<List<CssComponentValue>> { new() };
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                pieces.Add([]);
            }
            else
            {
                pieces[^1].Add(value);
            }
        }

        return pieces;
    }

    /// <summary>Parses the whole input as one selector list.</summary>
    /// <exception cref="FormatException">The values are not a valid selector list.</exception>
    public SelectorList ParseSelectorList()
    {
        var selectors = new List<ComplexSelector>();
        while (true)
        {
            SkipWhitespace();
            var selector = ParseComplexSelector();
            if (selector.Parts.Count == 0)
            {
                throw new FormatException("A selector list item is empty or starts with an unexpected token.");
            }

            selectors.Add(selector);
            SkipWhitespace();
            if (IsEnd)
            {
                return new SelectorList(selectors);
            }

            if (!ConsumeToken(CssTokenType.Comma))
            {
                throw new FormatException("The selector contains an unexpected token.");
            }
        }
    }

    // Selectors 4 §18.1: invalid items do not participate in matching or
    // specificity. Their source text still contributes to selectorText.
    private SelectorList ParseForgiving(IReadOnlyList<CssComponentValue> values, Restrictions restrictions)
    {
        if ((_restrictions & Restrictions.Supports) != 0)
        {
            return ParseChild(values, restrictions);
        }

        var selectors = new List<ComplexSelector>();
        List<(int Index, string Text)>? invalid = null;
        var index = 0;
        foreach (var piece in SplitTopLevelCommas(values))
        {
            try
            {
                selectors.Add(ParseChild(piece, restrictions).Selectors[0]);
            }
            catch (FormatException)
            {
                _sawNesting |= RequireAnyValue(piece);
                var text = values is CssParser.SelectorArguments arguments
                    ? arguments.ItemText(index)
                    : Cssom.CssomText.Verbatim(piece);
                (invalid ??= []).Add((index, text));
            }
            index++;
        }

        return new SelectorList(selectors) { InvalidItems = invalid };
    }

    // CSS Syntax 3 §8.2: even an ignored item must be an <any-value>.
    // Its delimiter tokens still decide whether the selector contains &.
    private static bool RequireAnyValue(IReadOnlyList<CssComponentValue> values)
    {
        var sawNesting = false;
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token.Type: CssTokenType.BadString or CssTokenType.BadUrl
                    or CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.RightBrace }:
                    throw new FormatException("A forgiving selector list contains an invalid token.");
                case CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '&' } }:
                    sawNesting = true;
                    break;
                case CssFunction function:
                    sawNesting |= RequireAnyValue(function.Values);
                    break;
                case CssSimpleBlock block:
                    sawNesting |= RequireAnyValue(block.Values);
                    break;
            }
        }
        return sawNesting;
    }

    private ComplexSelector ParseComplexSelector()
    {
        var parts = new List<ComplexSelectorPart>();
        var pendingCombinator = SelectorCombinator.None;
        var sawExplicitLeadingCombinator = false;
        var sawPseudoElement = false;

        while (!IsEnd && !IsToken(CssTokenType.Comma))
        {
            var hadWhitespace = SkipWhitespace();
            if (hadWhitespace && parts.Count > 0 && pendingCombinator == SelectorCombinator.None)
            {
                pendingCombinator = SelectorCombinator.Descendant;
            }

            if (TryConsumeCombinator(out var explicitCombinator))
            {
                if (!CombinatorAllowedHere(parts.Count, pendingCombinator, sawExplicitLeadingCombinator))
                {
                    throw new FormatException("A combinator must sit between two compound selectors.");
                }

                pendingCombinator = explicitCombinator;
                if (parts.Count == 0)
                {
                    sawExplicitLeadingCombinator = true;
                }

                SkipWhitespace();
                continue;
            }

            if (!IsEnd && !IsToken(CssTokenType.Comma)
                && (sawPseudoElement || (parts.Count > 0 && (_restrictions & Restrictions.Compound) != 0)))
            {
                throw new FormatException("A combinator cannot follow this compound selector.");
            }

            var compound = ParseCompoundSelector(out sawPseudoElement);
            if (compound.SimpleSelectors.Count == 0)
            {
                break;
            }

            // Selectors 4 §17: compounds need a combinator between them, so a type
            // selector cannot follow a subclass selector, as in `[a]b`.
            if (parts.Count > 0 && pendingCombinator == SelectorCombinator.None)
            {
                throw new FormatException("A combinator must sit between two compound selectors.");
            }
            if (parts.Count > 0 && (_restrictions & Restrictions.SiblingsOnly) != 0
                && pendingCombinator is not (SelectorCombinator.NextSibling or SelectorCombinator.SubsequentSibling))
            {
                throw new FormatException("Only sibling combinators can join filters in ':has-slotted()'.");
            }

            // Preserve an explicit leading combinator (e.g. `> a` inside `:has()`) on the first part.
            var combinator = parts.Count == 0
                ? (sawExplicitLeadingCombinator ? pendingCombinator : SelectorCombinator.None)
                : pendingCombinator;
            parts.Add(new ComplexSelectorPart(compound, combinator));
            pendingCombinator = SelectorCombinator.None;
        }

        if (pendingCombinator is not (SelectorCombinator.None or SelectorCombinator.Descendant))
        {
            throw new FormatException("A selector must not end with a combinator.");
        }

        return new ComplexSelector(parts);
    }

    // A relative selector (inside :has()) may start with one combinator. Elsewhere
    // a combinator needs a compound before it, and two explicit ones may not meet.
    private bool CombinatorAllowedHere(int partCount, SelectorCombinator pending, bool sawLeading)
        => partCount == 0
            ? _relative && !sawLeading
            : pending is SelectorCombinator.None or SelectorCombinator.Descendant;

    private CompoundSelector ParseCompoundSelector(out bool sawPseudoElement)
    {
        var simples = new List<SimpleSelector>();
        PseudoElementSelector? previous = null;
        if (TryParseTypeSelector(out var typeSelector))
        {
            simples.Add(typeSelector);
        }

        while (!IsEnd)
        {
            if (Current is CssSimpleBlock { StartToken: CssTokenType.LeftSquare } block)
            {
                _position++;
                simples.Add(TryParseAttributeSelector(block, out var attribute)
                    ? attribute
                    : throw new FormatException("The attribute selector is invalid."));
                continue;
            }

            if (TryConsumeHash(out var id))
            {
                simples.Add(new IdSelector(id));
                continue;
            }

            if (TryConsumeClassSelector(out var className))
            {
                simples.Add(className.EndsWith('-') && TryConsumeDelimiter('*')
                    ? new ClassPrefixSelector(className)
                    : new ClassSelector(className));
                continue;
            }

            if (TryConsumePseudoSelector(previous, out var pseudo))
            {
                if (pseudo is PseudoElementSelector element)
                {
                    previous = element;
                }

                simples.Add(pseudo);
                _sawNesting |= _context.ScopeAnchors && pseudo is PseudoClassSelector { Name: "scope" };
                continue;
            }

            if (TryConsumeDelimiter('&'))
            {
                simples.Add(_context.Nesting ?? NestingSelector.Instance);
                _sawNesting = true;
                continue;
            }

            break;
        }

        sawPseudoElement = previous is not null;
        if (simples.Count != 0 && _context.Namespaces.TryGetValue(string.Empty, out var defaultNamespace))
        {
            ApplyDefaultNamespace(simples, defaultNamespace);
        }
        var compound = new CompoundSelector(simples);
        if (sawPseudoElement || (_restrictions & Restrictions.AfterPart) != 0)
        {
            EnforcePseudoElementPosition(compound);
        }
        return compound;
    }

    private void ApplyDefaultNamespace(List<SimpleSelector> simples, string uri)
    {
        // Selectors 4 §§4.2–4.4. Only the subject in a logical argument
        // escapes the default namespace, and only without a type selector.
        if ((_restrictions & Restrictions.LogicalArgument) != 0)
        {
            var i = 0;
            while (IsToken(CssTokenType.Whitespace, i))
            {
                i++;
            }
            if (_position + i == _values.Count || IsToken(CssTokenType.Comma, i))
            {
                if (simples[0] is UniversalSelector { SerializedPrefix: null } star)
                {
                    simples[0] = star with { KeepStar = true };
                }
                return;
            }
        }

        // Browsers exempt host pseudo-classes, but not logical combinations
        // of them, from the implicit universal. See csswg-drafts#14504.
        if (simples[0] is TypeSelector or UniversalSelector ||
            (simples[0] is PseudoClassSelector { Name: "host" or "host-context" }
            && simples.TrueForAll(static simple => simple is PseudoClassSelector { Name: "host" or "host-context" }
                or PseudoElementSelector)))
        {
            return;
        }
        simples.Insert(0, new UniversalSelector { NamespaceUri = uri });
    }

    private void EnforcePseudoElementPosition(CompoundSelector compound)
    {
        // Selectors 4 §3.6 / CSS Pseudo-Elements 4 §3: once a pseudo-element appears, only further
        // pseudo-classes (e.g. ::-webkit-scrollbar-thumb:window-inactive, ::before:hover) or chained
        // pseudo-elements may follow. Type/class/id/attribute selectors after a pseudo-element are invalid.
        PseudoElementSelector? seenPseudoElement = null;
        foreach (var simple in compound.SimpleSelectors)
        {
            if (simple is PseudoElementSelector element)
            {
                if (seenPseudoElement is not null && !AllowedSubPseudoElement(seenPseudoElement.Kind, element.Kind))
                {
                    throw new FormatException($"'::{element.Name}' cannot follow '::{seenPseudoElement.Name}'.");
                }

                seenPseudoElement = element;
                continue;
            }

            var afterPart = seenPseudoElement is PartSelector || (_restrictions & Restrictions.AfterPart) != 0;
            if ((seenPseudoElement is not null || afterPart) && simple is not PseudoClassSelector)
            {
                throw new FormatException(
                    "Only pseudo-classes or further pseudo-elements may follow a pseudo-element in a compound selector.");
            }

            if (simple is PseudoClassSelector pseudo && ((afterPart && IsStructuralPseudoClass(pseudo.Name))
                || (seenPseudoElement is not null && !AllowedPseudoClass(seenPseudoElement.Kind, pseudo))))
            {
                throw new FormatException($"':{pseudo.Name}' cannot follow this pseudo-element.");
            }
        }
    }

    private static bool AllowedSubPseudoElement(PseudoElement parent, PseudoElement child) => parent switch
    {
        PseudoElement.Part => child is not (PseudoElement.Part or PseudoElement.Slotted),
        PseudoElement.Before or PseudoElement.After => child == PseudoElement.Marker,
        PseudoElement.Slotted when child == PseudoElement.Backdrop => true,
        PseudoElement.Slotted or PseudoElement.DetailsContent or PseudoElement.Picker =>
            child is PseudoElement.Before or PseudoElement.After or PseudoElement.Marker or PseudoElement.Placeholder
                or PseudoElement.FileSelectorButton or PseudoElement.DetailsContent or PseudoElement.Picker
                or PseudoElement.PickerIcon or PseudoElement.Checkmark,
        _ => false,
    };

    private static bool AllowedPseudoClass(PseudoElement parent, PseudoClassSelector pseudo) => parent switch
    {
        PseudoElement.Part or PseudoElement.Unknown => true,
        PseudoElement.Slotted => pseudo.Name is "is" or "where",
        PseudoElement.SearchText => pseudo is { Name: "current", Argument: null }
            or { Name: "not", Argument: SelectorList { Selectors: [{ Parts: [{ Compound.SimpleSelectors:
                [PseudoClassSelector { Name: "current", Argument: null }] }] }] } },
        PseudoElement.Highlight or PseudoElement.SpellingError or PseudoElement.GrammarError or PseudoElement.TargetText
            or PseudoElement.ViewTransition => false,
        PseudoElement.Selection => pseudo.Name == "focus",
        _ when parent.IsNamedViewTransition() => pseudo.Name == "only-child",
        _ => pseudo.Name is not ("state" or "host" or "host-context" or "has"),
    };

    private static bool IsStructuralPseudoClass(string name)
        => name is "root" or "empty" or "first-child" or "last-child" or "only-child" or "first-of-type" or "last-of-type"
            or "only-of-type" or "nth-child" or "nth-last-child" or "nth-of-type" or "nth-last-of-type" or "has"
            or "host" or "host-context" or "scope";

    private bool TryParseTypeSelector(out SimpleSelector selector)
    {
        selector = null!;
        // Namespace-prefixed selectors: ns|tag, ns|*, *|tag, *|*, |tag, |*
        if (TryParseNamespacedTypeOrUniversal(out selector))
        {
            return true;
        }

        // CSS Namespaces 3 §5: a selector without a prefix is in the default
        // namespace, when the sheet declares one.
        string? defaultNamespace = null;
        _context.Namespaces.TryGetValue(string.Empty, out defaultNamespace);
        if (TryConsumeIdent(out var name))
        {
            selector = new TypeSelector(name) { NamespaceUri = defaultNamespace };
            return true;
        }

        if (TryConsumeDelimiter('*'))
        {
            selector = new UniversalSelector() { NamespaceUri = defaultNamespace };
            return true;
        }

        return false;
    }

    private bool TryParseNamespacedTypeOrUniversal(out SimpleSelector selector)
    {
        selector = null!;
        // Look ahead for: (ident|*|empty) '|' (ident|*) where '|' is a Delim and the next char is NOT '='
        // and the bar is not the column combinator '||'.
        var save = _position;
        string? ns = null;
        string? uri = null;
        var consumedPrefix = false;

        if (IsToken(CssTokenType.Ident) && IsDelimiter('|', 1) && !IsDelimiter('=', 2) && !IsDelimiter('|', 2))
        {
            if (!_context.Namespaces.TryGetValue(TokenAt(0).Value, out uri))
            {
                throw new FormatException($"The namespace prefix '{TokenAt(0).Value}' is not declared.");
            }

            ns = TokenAt(0).Value;
            _position += 2;
            consumedPrefix = true;
        }
        else if (IsDelimiter('*') && IsDelimiter('|', 1) && !IsDelimiter('=', 2) && !IsDelimiter('|', 2))
        {
            ns = "*";
            _position += 2;
            consumedPrefix = true;
        }
        else if (IsDelimiter('|') && !IsDelimiter('=', 1) && !IsDelimiter('|', 1))
        {
            ns = string.Empty;
            uri = string.Empty;
            _position += 1;
            consumedPrefix = true;
        }

        if (!consumedPrefix)
        {
            return false;
        }

        // CSSOM omits a prefix that resolves to the default namespace. With
        // no default, an unprefixed type selector already matches any namespace.
        _context.Namespaces.TryGetValue(string.Empty, out var defaultNamespace);
        var prefix = uri == defaultNamespace ? null : ns;

        if (TryConsumeIdent(out var localName))
        {
            selector = new TypeSelector(localName, ns) { NamespaceUri = uri, SerializedPrefix = prefix };
            return true;
        }
        if (TryConsumeDelimiter('*'))
        {
            selector = new UniversalSelector(ns) { NamespaceUri = uri, SerializedPrefix = prefix };
            return true;
        }

        // Rollback if no local name follows.
        _position = save;
        return false;
    }

    private bool TryConsumeClassSelector(out string className)
    {
        className = string.Empty;
        if (!IsDelimiter('.') || !IsToken(CssTokenType.Ident, offset: 1))
        {
            return false;
        }

        _position++;
        className = TokenAt(0).Value;
        _position++;
        return true;
    }

    private bool TryConsumePseudoSelector(PseudoElementSelector? previous, out SimpleSelector selector)
    {
        selector = null!;
        if (!ConsumeToken(CssTokenType.Colon))
        {
            return false;
        }

        var pseudoElement = ConsumeToken(CssTokenType.Colon);
        if (Current is CssFunction function)
        {
            _position++;
            var name = function.Name.ToLowerInvariant();
            if (pseudoElement)
            {
                var kind = PseudoElementHelpers.FromName(name);
                selector = kind switch
                {
                    PseudoElement.Part => new PartSelector(PartNames(function.Values)),
                    PseudoElement.Slotted => new SlottedSelector(SlottedArgument(function.Values)),
                    PseudoElement.ScrollButton => new ScrollButtonSelector(ScrollButtonArgument(function.Values)),
                    PseudoElement.Picker or PseudoElement.Highlight or PseudoElement.ViewTransitionGroup
                        or PseudoElement.ViewTransitionGroupChildren or PseudoElement.ViewTransitionImagePair
                        or PseudoElement.ViewTransitionOld or PseudoElement.ViewTransitionNew =>
                        ParseNamedPseudoElement(kind, function.Values),
                    _ => new PseudoElementSelector(name),
                };
                RequireKnownPseudoElement((PseudoElementSelector)selector, functional: true);
            }
            else
            {
                if (!KnownFunctionalPseudoClasses.Contains(name))
                {
                    throw new FormatException($"':{name}()' is not a supported pseudo-class.");
                }

                var restrictions = previous switch
                {
                    PartSelector => _restrictions | Restrictions.AfterPart | Restrictions.Compound,
                    SlottedSelector => _restrictions | Restrictions.AfterSlotted,
                    _ => _restrictions,
                };
                selector = new PseudoClassSelector(name, ParsePseudoArgument(name, function.Values, restrictions));
            }
            return true;
        }

        if (TryConsumeIdent(out var ident))
        {
            var name = ident.ToLowerInvariant();
            // Selectors 4 §3.4: ::before/::after/::first-line/::first-letter may also be written with a single colon (legacy CSS2).
            if (pseudoElement || IsLegacyPseudoElementName(name))
            {
                var element = new PseudoElementSelector(name);
                RequireKnownPseudoElement(element, functional: false);
                selector = element;
            }
            else
            {
                // A pseudo-class after an unknown ::-webkit- pseudo-element
                // belongs to a selector that matches nothing.
                if (!KnownPseudoClasses.Contains(name) && previous?.Kind != PseudoElement.Unknown)
                {
                    throw new FormatException($"':{name}' is not a supported pseudo-class.");
                }

                selector = new PseudoClassSelector(name);
            }
            return true;
        }

        throw new FormatException("A pseudo-class or pseudo-element name must follow the colon.");
    }

    // CSS Overflow 5 §3.2: ::scroll-button( '*' | <scroll-button-direction> ).
    private static string ScrollButtonArgument(IReadOnlyList<CssComponentValue> values)
    {
        string? direction = null;
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token: { Type: CssTokenType.Ident } token } when direction is null:
                    direction = ScrollButtonArguments.Normalize(token.Value);
                    if (!ScrollButtonArguments.IsValid(direction))
                    {
                        throw new FormatException($"'::scroll-button({token.Value})' is not a scroll button direction.");
                    }

                    continue;
                case CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '*' } } when direction is null:
                    direction = ScrollButtonArguments.All;
                    continue;
                default:
                    throw new FormatException("'::scroll-button()' takes a direction or '*'.");
            }
        }

        return direction ?? throw new FormatException("'::scroll-button()' takes a direction or '*'.");
    }

    private static NamedPseudoElementSelector ParseNamedPseudoElement(PseudoElement kind, IReadOnlyList<CssComponentValue> values)
    {
        if (kind == PseudoElement.Picker)
        {
            return SingleIdent(values)?.Equals("select", StringComparison.OrdinalIgnoreCase) == true
                ? new NamedPseudoElementSelector(kind, "select")
                : throw new FormatException("'::picker()' takes the identifier select.");
        }

        // CSS View Transitions 2 §10: a name and the class selectors
        // after it must be adjacent. Only outer whitespace is ignored.
        var start = 0;
        var end = values.Count;
        while (start < end && values[start] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            start++;
        }
        while (end > start && values[end - 1] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            end--;
        }

        Span<byte> kinds = end - start <= 64 ? stackalloc byte[end - start] : new byte[end - start];
        for (var i = start; i < end; i++)
        {
            kinds[i - start] = values[i] switch
            {
                CssTokenValue { Token: { Type: CssTokenType.Ident } token } when !ReservedIdentifiers.Contains(token.Value) => 1,
                CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '*' } } => 2,
                CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '.' } } => 3,
                _ => 0,
            };
        }
        if (!ValidNamedPseudo(kinds, kind.IsNamedViewTransition()))
        {
            throw new FormatException("Invalid name or class list for a named pseudo-element.");
        }

        var implicitWildcard = kinds[0] == 3;
        var name = kinds[0] == 1 ? ((CssTokenValue)values[start]).Token.Value : null;
        var firstClass = implicitWildcard ? start : start + 1;
        string[] classes = firstClass == end ? [] : new string[(end - firstClass) / 2];
        for (var i = 0; i < classes.Length; i++)
        {
            classes[i] = ((CssTokenValue)values[firstClass + i * 2 + 1]).Token.Value;
        }
        return new NamedPseudoElementSelector(kind, name) { Classes = classes, ImplicitWildcard = implicitWildcard };
    }

    private static bool ValidNamedPseudo(ReadOnlySpan<byte> tokens, bool allowClasses)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.NamedPseudo(tokens, allowClasses) is { } valid)
        {
            return valid;
        }
#endif
        if (tokens.IsEmpty)
        {
            return false;
        }
        for (var i = tokens[0] is 1 or 2 ? 1 : 0; i < tokens.Length; i += 2)
        {
            if (!allowClasses || tokens[i] != 3 || i + 1 == tokens.Length || tokens[i + 1] != 1)
            {
                return false;
            }
        }
        return true;
    }

    // CSS Shadow 1 §5.4: ::part( <ident>+ ).
    private static string[] PartNames(IReadOnlyList<CssComponentValue> values)
    {
        var names = new List<string>();
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    break;
                case CssTokenValue { Token: { Type: CssTokenType.Ident } ident }:
                    names.Add(ident.Value);
                    break;
                default:
                    throw new FormatException("'::part()' takes one or more identifiers.");
            }
        }

        return names.Count > 0 ? [.. names] : throw new FormatException("'::part()' takes one or more identifiers.");
    }

    // CSS Shadow 1 §3.2.4: ::slotted( <compound-selector> ).
    private CompoundSelector SlottedArgument(IReadOnlyList<CssComponentValue> values)
        => ParseCompoundArgument(values, "::slotted").Selectors[0].RightmostCompound;

    private void RequireKnownPseudoElement(PseudoElementSelector selector, bool functional)
    {
        if ((_restrictions & Restrictions.Real) != 0)
        {
            throw new FormatException("A pseudo-element is not a real selector.");
        }

        var valid = selector.Kind switch
        {
            // Compatibility §4: an unknown ::-webkit- pseudo-element is valid
            // and matches nothing.
            PseudoElement.Unknown => !functional && (_restrictions & Restrictions.Supports) == 0
                && selector.Name.StartsWith("-webkit-", StringComparison.Ordinal),
            PseudoElement.Part or PseudoElement.Slotted or PseudoElement.ScrollButton
                or PseudoElement.Picker or PseudoElement.Highlight
                or PseudoElement.ViewTransitionGroup or PseudoElement.ViewTransitionGroupChildren
                or PseudoElement.ViewTransitionImagePair or PseudoElement.ViewTransitionOld or PseudoElement.ViewTransitionNew => functional,
            PseudoElement.Cue => true,
            _ => !functional,
        };
        if (!valid)
        {
            throw new FormatException($"'::{selector.Name}' is not a supported pseudo-element.");
        }
    }

    private static bool IsLegacyPseudoElementName(string name)
        => name is "before" or "after" or "first-line" or "first-letter";

    private object? ParsePseudoArgument(string name, IReadOnlyList<CssComponentValue> values, Restrictions restrictions)
    {
        switch (name)
        {
            // :is() and :where() take a forgiving selector list.
            case "is" or "where" or "matches":
                return ParseForgiving(values, restrictions | Restrictions.LogicalArgument);
            case "not":
                return ParseChild(values, restrictions | Restrictions.LogicalArgument);
            case "has":
                if ((_restrictions & Restrictions.InsideHas) != 0)
                {
                    throw new FormatException("':has()' cannot be nested.");
                }
                return ParseChild(values, Restrictions.InsideHas, relative: true);
            case "has-slotted":
                return ParseChild(values, Restrictions.SiblingsOnly);
            case "host" or "host-context":
                return ParseCompoundArgument(values, ":" + name);
            case "dir":
                return SingleIdent(values)?.ToLowerInvariant() ?? throw new FormatException("':dir()' takes one identifier.");
            case "lang":
                return ParseLanguageRanges(values);
            case "nth-child" or "nth-last-child":
                return RequireValidNth(name, ParseNthArgument(values), allowOf: true);
            case "nth-of-type" or "nth-last-of-type":
                return RequireValidNth(name, ParseNthArgument(values), allowOf: false).Pattern;
            case "heading":
                return ParseHeadingArgument(values) is { IsValid: true } heading
                    ? heading
                    : throw new FormatException("':heading()' takes a list of integers.");
            case "state":
                return SingleIdent(values) ?? throw new FormatException("':state()' takes one identifier.");
            default:
                return ComponentValuesText(values);
        }
    }

    // CSS Shadow 1 §3.2.3–4: :host(), :host-context() and ::slotted()
    // take one compound selector each.
    private SelectorList ParseCompoundArgument(IReadOnlyList<CssComponentValue> values, string pseudo)
    {
        var list = ParseChild(values, Restrictions.Compound);
        return list.Selectors.Count == 1
            ? list
            : throw new FormatException($"'{pseudo}()' takes one compound selector.");
    }

    // CSS Custom State §2: the argument of :state() is one <ident>, compared case-sensitively.
    private static string? SingleIdent(IReadOnlyList<CssComponentValue> values)
    {
        string? ident = null;
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (ident is not null || value is not CssTokenValue { Token: { Type: CssTokenType.Ident } token })
            {
                return null;
            }

            ident = token.Value;
        }

        return ident;
    }

    private static NthArgument RequireValidNth(string name, NthArgument argument, bool allowOf)
        => argument.IsValid && (allowOf || argument.OfSelector is null)
            ? argument
            : throw new FormatException($"':{name}()' has an invalid argument.");

    /// <summary>Parse the <c>:heading()</c> argument: a comma-separated list of plain integers
    /// (Selectors 5 §heading). Any non-integer value, An+B form, calc, or empty list is invalid.</summary>
    private static HeadingArgument ParseHeadingArgument(IReadOnlyList<CssComponentValue> values)
    {
        var levels = new List<int>();
        var expectNumber = true;
        var sawAny = false;

        foreach (var value in values)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (value is not CssTokenValue token)
            {
                return new HeadingArgument([], IsValid: false);
            }

            if (expectNumber)
            {
                if (token.Token.Type != CssTokenType.Number || !token.Token.IsInteger)
                {
                    return new HeadingArgument([], IsValid: false);
                }

                levels.Add((int)token.Token.Number);
                expectNumber = false;
                sawAny = true;
            }
            else
            {
                if (token.Token.Type != CssTokenType.Comma)
                {
                    return new HeadingArgument([], IsValid: false);
                }

                expectNumber = true;
            }
        }

        // Reject an empty list and a trailing comma (expectNumber still true after a comma).
        if (!sawAny || expectNumber)
        {
            return new HeadingArgument([], IsValid: false);
        }

        return new HeadingArgument(levels);
    }

    /// <summary>Parses An+B with optional `of S` tail (Selectors 4 §15.3).</summary>
    private NthArgument ParseNthArgument(IReadOnlyList<CssComponentValue> values)
    {
        // Split values at the standalone "of" ident.
        int? ofIndex = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var v } } &&
                v.Equals("of", StringComparison.OrdinalIgnoreCase))
            {
                ofIndex = i;
                break;
            }
        }

        if (ofIndex is null)
        {
            var pattern = ParseNthPattern(values, out var valid);
            return new NthArgument(pattern, null, valid);
        }

        var nthValues = values.Take(ofIndex.Value).ToList();
        var ofValues = values.Skip(ofIndex.Value + 1).ToList();
        var pat = ParseNthPattern(nthValues, out var ofValid);
        var ofSelector = ParseChild(ofValues, relative: false);
        return new NthArgument(pat, ofSelector, ofValid);
    }

    /// <summary>Parse An+B (CSS Syntax 3 §9) from component values, preserving the
    /// whitespace and sign information the An+B grammar depends on. Falls back to
    /// the identity pattern (0n+0) on a parse error so existing selector matching
    /// degrades gracefully; <paramref name="valid"/> reports whether the An+B
    /// microsyntax actually parsed (used by CSSOM selectorText).</summary>
    private static NthPattern ParseNthPattern(IReadOnlyList<CssComponentValue> values, out bool valid)
    {
        var tokens = FlattenTokens(values);
        var parsed = AnbParser.Parse(tokens);
        valid = parsed is not null;
        return parsed ?? new NthPattern(0, 0);
    }

    private static List<CssToken> FlattenTokens(IReadOnlyList<CssComponentValue> values)
    {
        var tokens = new List<CssToken>();
        foreach (var v in values)
        {
            FlattenInto(v, tokens);
        }

        return tokens;
    }

    private static void FlattenInto(CssComponentValue value, List<CssToken> tokens)
    {
        switch (value)
        {
            case CssTokenValue t:
                tokens.Add(t.Token);
                break;
            case CssFunction f:
                tokens.Add(new CssToken(CssTokenType.Function, f.Name));
                foreach (var inner in f.Values)
                {
                    FlattenInto(inner, tokens);
                }

                tokens.Add(new CssToken(CssTokenType.RightParen));
                break;
            case CssSimpleBlock b:
                tokens.Add(new CssToken(b.StartToken));
                foreach (var inner in b.Values)
                {
                    FlattenInto(inner, tokens);
                }

                tokens.Add(new CssToken(MatchingEnd(b.StartToken)));
                break;
        }
    }

    private static CssTokenType MatchingEnd(CssTokenType start) => start switch
    {
        CssTokenType.LeftParen => CssTokenType.RightParen,
        CssTokenType.LeftSquare => CssTokenType.RightSquare,
        CssTokenType.LeftBrace => CssTokenType.RightBrace,
        _ => CssTokenType.Eof,
    };

    private bool TryParseAttributeSelector(CssSimpleBlock block, out AttributeSelector selector)
    {
        selector = null!;
        // The longest form is prefix|name ~= value i. Keep whitespace
        // boundaries for the grammar and indices into the original tokens.
        Span<int> positions = stackalloc int[7];
        Span<byte> kinds = stackalloc byte[15];
        int count = 0, length = 0;
        for (var i = 0; i < block.Values.Count; i++)
        {
            if (block.Values[i] is not CssTokenValue { Token: var token })
            {
                return false;
            }
            if (token.Type == CssTokenType.Whitespace)
            {
                if (length == 0 || kinds[length - 1] != ' ')
                {
                    kinds[length++] = (byte)' ';
                }
                continue;
            }
            if (count == positions.Length)
            {
                return false;
            }
            positions[count++] = i;
            kinds[length++] = token.Type switch
            {
                CssTokenType.Ident => (byte)'i',
                CssTokenType.String => (byte)'q',
                CssTokenType.Delim when token.Delimiter is '*' or '|' or '~' or '^' or '$' or '=' => (byte)token.Delimiter,
                _ => (byte)'?',
            };
        }

        var form = AttributeForm(kinds[..length]);
        if (form < 1)
        {
            return false;
        }
        var nameSize = form & 3;
        var op = (AttributeOperator)((form >> 2) & 7);
        var flag = (form & 32) != 0;
        string? namespaceUri = string.Empty;
        string? prefix = nameSize == 2 ? string.Empty : null;
        if (nameSize == 3)
        {
            var first = ((CssTokenValue)block.Values[positions[0]]).Token;
            if (first.Type == CssTokenType.Delim)
            {
                prefix = "*";
                namespaceUri = null;
            }
            else
            {
                prefix = first.Value;
                if (!_context.Namespaces.TryGetValue(prefix, out namespaceUri))
                {
                    return false;
                }
            }
        }

        var valueCase = AttributeValueCase.DocumentDefault;
        if (flag)
        {
            // Selectors 4 §6.3 uses ASCII case-insensitive flags.
            var modifier = ((CssTokenValue)block.Values[positions[--count]]).Token.Value;
            if (modifier is "i" or "I")
            {
                valueCase = AttributeValueCase.Insensitive;
            }
            else if (modifier is "s" or "S")
            {
                valueCase = AttributeValueCase.Sensitive;
            }
            else
            {
                return false;
            }
        }

        var writtenName = ((CssTokenValue)block.Values[positions[nameSize - 1]]).Token.Value;
        var value = op == AttributeOperator.Exists ? null : ((CssTokenValue)block.Values[positions[count - 1]]).Token.Value;
        selector = new AttributeSelector(Starling.Common.Text.AsciiCase.Lowercase(writtenName), op, value, valueCase)
        {
            WrittenName = writtenName,
            NamespaceUri = namespaceUri,
            Prefix = prefix,
        };
        return true;
    }

    // Bits 0..1 count name tokens, bits 2..4 encode AttributeOperator
    // and bit 5 marks the optional modifier identifier.
    private static int AttributeForm(ReadOnlySpan<byte> kinds)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssAttributeSelector(kinds) is { } result)
        {
            return result;
        }
#endif
        kinds = kinds.Trim((byte)' ');
        var nameSize = kinds.StartsWith("i|i"u8) || kinds.StartsWith("*|i"u8) ? 3
            : kinds.StartsWith("|i"u8) ? 2 : kinds.StartsWith("i"u8) ? 1 : 0;
        if (nameSize == 0)
        {
            return -1;
        }

        var tail = kinds[nameSize..].TrimStart((byte)' ');
        if (tail.IsEmpty)
        {
            return nameSize;
        }

        var op = tail[0] switch
        {
            (byte)'=' => AttributeOperator.Equals,
            (byte)'~' => AttributeOperator.Includes,
            (byte)'|' => AttributeOperator.DashMatch,
            (byte)'^' => AttributeOperator.Prefix,
            (byte)'$' => AttributeOperator.Suffix,
            (byte)'*' => AttributeOperator.Substring,
            _ => AttributeOperator.Exists,
        };
        var width = op == AttributeOperator.Equals ? 1 : 2;
        if (op == AttributeOperator.Exists || tail.Length < width || tail[width - 1] != '=')
        {
            return -1;
        }

        var value = tail[width..].TrimStart((byte)' ');
        if (value.IsEmpty || value[0] is not ((byte)'i' or (byte)'q'))
        {
            return -1;
        }

        var form = nameSize + ((int)op << 2);
        var modifier = value[1..].TrimStart((byte)' ');
        return modifier.IsEmpty ? form : modifier.SequenceEqual("i"u8) ? form + 32 : -1;
    }

    private bool TryConsumeCombinator(out SelectorCombinator combinator)
    {
        combinator = SelectorCombinator.None;
        if (TryConsumeDelimiter('>'))
        {
            combinator = SelectorCombinator.Child;
            return true;
        }
        if (TryConsumeDelimiter('+'))
        {
            combinator = SelectorCombinator.NextSibling;
            return true;
        }
        if (TryConsumeDelimiter('~'))
        {
            combinator = SelectorCombinator.SubsequentSibling;
            return true;
        }
        // Column combinator '||' — parsed but only meaningful in table contexts.
        if (IsDelimiter('|') && IsDelimiter('|', 1))
        {
            _position += 2;
            combinator = SelectorCombinator.Column;
            return true;
        }

        return false;
    }

    private bool SkipWhitespace()
    {
        var skipped = false;
        while (IsToken(CssTokenType.Whitespace))
        {
            _position++;
            skipped = true;
        }

        return skipped;
    }

    private bool TryConsumeHash(out string value)
    {
        value = string.Empty;
        if (!IsToken(CssTokenType.Hash) || !TokenAt(0).HashIsId)
        {
            return false;
        }

        value = TokenAt(0).Value;
        _position++;
        return true;
    }

    private bool TryConsumeIdent(out string value)
    {
        value = string.Empty;
        if (!IsToken(CssTokenType.Ident))
        {
            return false;
        }

        value = TokenAt(0).Value;
        _position++;
        return true;
    }

    private bool ConsumeToken(CssTokenType type)
    {
        if (!IsToken(type))
        {
            return false;
        }

        _position++;
        return true;
    }

    private bool TryConsumeDelimiter(char delimiter)
    {
        if (!IsDelimiter(delimiter))
        {
            return false;
        }

        _position++;
        return true;
    }

    private bool IsDelimiter(char delimiter, int offset = 0)
        => IsToken(CssTokenType.Delim, offset) && TokenAt(offset).Delimiter == delimiter;

    private bool IsToken(CssTokenType type, int offset = 0)
        => CurrentAt(offset) is CssTokenValue { Token.Type: var tokenType } && tokenType == type;

    private CssToken TokenAt(int offset)
        => ((CssTokenValue)CurrentAt(offset)).Token;

    private CssComponentValue Current => CurrentAt(0);

    private CssComponentValue CurrentAt(int offset)
        => _position + offset < _values.Count
            ? _values[_position + offset]
            : new CssTokenValue(new CssToken(CssTokenType.Eof));

    private bool IsEnd => _position >= _values.Count;

    private static object ParseLanguageRanges(IReadOnlyList<CssComponentValue> values)
    {
        // Keep the common single identifier in the same form as :dir().
        if (values is [CssTokenValue { Token: { Type: CssTokenType.Ident } ident }])
        {
            return ident.Value;
        }

        var ranges = new List<LanguageRange>();
        var expectRange = true;
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    break;
                case CssTokenValue { Token.Type: CssTokenType.Comma } when !expectRange:
                    expectRange = true;
                    break;
                case CssTokenValue { Token: { Type: CssTokenType.Ident or CssTokenType.String } token } when expectRange:
                    ranges.Add(new LanguageRange(token.Value, token.Type == CssTokenType.String));
                    expectRange = false;
                    break;
                default:
                    throw new FormatException("':lang()' takes a comma-separated list of identifiers or strings.");
            }
        }

        return !expectRange ? ranges : throw new FormatException("':lang()' needs a language range.");
    }

    private static string ComponentValuesText(IReadOnlyList<CssComponentValue> values)
        => string.Concat(values.Select(ComponentValueText));

    private static string ComponentValueText(CssComponentValue value)
        => value switch
        {
            CssTokenValue token => TokenText(token.Token),
            CssFunction function => $"{function.Name}({ComponentValuesText(function.Values)})",
            CssSimpleBlock block => $"{BlockStart(block.StartToken)}{ComponentValuesText(block.Values)}{BlockEnd(block.StartToken)}",
            _ => string.Empty,
        };

    private static string TokenText(CssToken token)
        => token.Type switch
        {
            CssTokenType.Ident or CssTokenType.String or CssTokenType.Hash => token.Value,
            CssTokenType.Number => token.Number.ToString(CultureInfo.InvariantCulture),
            CssTokenType.Percentage => token.Number.ToString(CultureInfo.InvariantCulture) + "%",
            CssTokenType.Dimension => token.Number.ToString(CultureInfo.InvariantCulture) + token.Unit,
            CssTokenType.Delim => token.Delimiter.ToString(),
            CssTokenType.Whitespace => " ",
            _ => token.Value,
        };

    private static string BlockStart(CssTokenType type) => type switch
    {
        CssTokenType.LeftParen => "(",
        CssTokenType.LeftSquare => "[",
        CssTokenType.LeftBrace => "{",
        _ => string.Empty,
    };

    private static string BlockEnd(CssTokenType type) => type switch
    {
        CssTokenType.LeftParen => ")",
        CssTokenType.LeftSquare => "]",
        CssTokenType.LeftBrace => "}",
        _ => string.Empty,
    };
}
