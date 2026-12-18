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
        "open",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> KnownFunctionalPseudoClasses = FrozenSet.ToFrozenSet(
    [
        "nth-child", "nth-last-child", "nth-of-type", "nth-last-of-type", "is", "where", "matches",
        "not", "has", "lang", "dir", "heading", "host", "host-context", "current", "state",
    ], StringComparer.Ordinal);

    private readonly IReadOnlyList<CssComponentValue> _values;
    private readonly bool _relative;
    private readonly SelectorParseContext _context;
    private int _position;

    // Whether a nesting selector `&` was read, here or in a nested argument.
    private bool _sawNesting;

    private bool _afterUnknownPseudoElement;

    /// <summary>A parser for a selector list in a context that declares no
    /// namespace prefix.</summary>
    public SelectorParser(IReadOnlyList<CssComponentValue> values)
        : this(values, relative: false, SelectorParseContext.Default)
    {
    }

    // The parser throws FormatException wherever Selectors 4 makes the
    // selector invalid, which invalidates the whole list (Selectors 4 §3.9).
    private SelectorParser(IReadOnlyList<CssComponentValue> values, bool relative, SelectorParseContext context)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = values;
        _relative = relative;
        _context = context;
    }

    private SelectorParser Child(IReadOnlyList<CssComponentValue> values, bool relative)
        => new(values, relative, _context);

    private SelectorList ParseChild(IReadOnlyList<CssComponentValue> values, bool relative)
    {
        var child = Child(values, relative);
        var list = child.ParseSelectorList();
        _sawNesting |= child._sawNesting;
        return list;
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
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(anchor);
        var selectors = new List<ComplexSelector>();
        foreach (var piece in SplitTopLevelCommas(values))
        {
            var parser = new SelectorParser(piece, relative: true, context);
            var list = parser.ParseSelectorList();
            foreach (var complex in list.Selectors)
            {
                if (parser._sawNesting)
                {
                    selectors.Add(complex);
                    continue;
                }

                var first = complex.Parts[0];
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

    // Selectors 4 §18.1: a forgiving list drops each argument that does not
    // parse, or that names a pseudo-element, and keeps the rest.
    private SelectorList ParseForgiving(IReadOnlyList<CssComponentValue> values)
    {
        var selectors = new List<ComplexSelector>();
        foreach (var piece in SplitTopLevelCommas(values))
        {
            var child = Child(piece, relative: false);
            try
            {
                if (child.ParseSelectorList().Selectors is [{ TargetPseudoElement: null } selector])
                {
                    selectors.Add(selector);
                    _sawNesting |= child._sawNesting;
                }
            }
            catch (FormatException)
            {
            }
        }

        return new SelectorList(selectors);
    }

    private ComplexSelector ParseComplexSelector()
    {
        var parts = new List<ComplexSelectorPart>();
        var pendingCombinator = SelectorCombinator.None;
        var sawExplicitLeadingCombinator = false;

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

            var compound = ParseCompoundSelector();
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

            EnforcePseudoElementPosition(compound);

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

    private CompoundSelector ParseCompoundSelector()
    {
        var simples = new List<SimpleSelector>();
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
                simples.Add(new ClassSelector(className));
                continue;
            }

            // A pseudo-class after an unknown ::-webkit- pseudo-element, as in
            // ::-webkit-scrollbar-thumb:window-inactive, belongs to a selector
            // that matches nothing, so any name keeps it valid.
            _afterUnknownPseudoElement = simples.Any(static simple => simple is PseudoElementSelector { Kind: PseudoElement.Unknown });
            if (TryConsumePseudoSelector(out var pseudo))
            {
                simples.Add(pseudo);
                _sawNesting |= _context.ScopeAnchors && pseudo is PseudoClassSelector { Name: "scope" };
                continue;
            }

            if (_context.Nesting is { } nesting && TryConsumeDelimiter('&'))
            {
                simples.Add(nesting);
                _sawNesting = true;
                continue;
            }

            break;
        }

        return new CompoundSelector(simples);
    }

    private static void EnforcePseudoElementPosition(CompoundSelector compound)
    {
        // Selectors 4 §3.6 / CSS Pseudo-Elements 4 §3: once a pseudo-element appears, only further
        // pseudo-classes (e.g. ::-webkit-scrollbar-thumb:window-inactive, ::before:hover) or chained
        // pseudo-elements may follow. Type/class/id/attribute selectors after a pseudo-element are invalid.
        PseudoElementSelector? seenPseudoElement = null;
        foreach (var simple in compound.SimpleSelectors)
        {
            // ::part() and ::slotted() style an element of their own, which the
            // cascade cannot hand on to a further pseudo-element.
            if (simple is PseudoElementSelector element)
            {
                if (seenPseudoElement is PartSelector or SlottedSelector)
                {
                    throw new FormatException($"'::{element.Name}' after '::{seenPseudoElement.Name}()' is not supported.");
                }

                seenPseudoElement = element;
                continue;
            }

            if (seenPseudoElement is not null && simple is not PseudoClassSelector)
            {
                throw new FormatException(
                    "Only pseudo-classes or further pseudo-elements may follow a pseudo-element in a compound selector.");
            }

            // CSS Shadow 1 §5.4: only non-structural pseudo-classes may follow
            // ::part(), and none may follow ::slotted().
            if (seenPseudoElement is SlottedSelector
                || (seenPseudoElement is PartSelector && simple is PseudoClassSelector pseudo && IsStructuralPseudoClass(pseudo.Name)))
            {
                throw new FormatException($"':{((PseudoClassSelector)simple).Name}' cannot follow '::{seenPseudoElement.Name}()'.");
            }
        }
    }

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
            selector = new TypeSelector(Starling.Common.Text.AsciiCase.Lowercase(name)) { NamespaceUri = defaultNamespace };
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
            selector = new TypeSelector(Starling.Common.Text.AsciiCase.Lowercase(localName), ns) { NamespaceUri = uri, SerializedPrefix = prefix };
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

    private bool TryConsumePseudoSelector(out SimpleSelector selector)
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
                selector = name switch
                {
                    "part" => new PartSelector(PartNames(function.Values)),
                    "slotted" => new SlottedSelector(SlottedArgument(function.Values)),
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

                selector = new PseudoClassSelector(name, ParsePseudoArgument(name, function.Values));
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
                if (!KnownPseudoClasses.Contains(name) && !_afterUnknownPseudoElement)
                {
                    throw new FormatException($"':{name}' is not a supported pseudo-class.");
                }

                selector = new PseudoClassSelector(name);
            }
            return true;
        }

        throw new FormatException("A pseudo-class or pseudo-element name must follow the colon.");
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
    {
        var list = ParseChild(values, relative: false);
        return list.Selectors is [{ Parts: [{ CombinatorFromPrevious: SelectorCombinator.None } only] } complex]
            && complex.TargetPseudoElement is null
            ? only.Compound
            : throw new FormatException("'::slotted()' takes one compound selector.");
    }

    private static void RequireKnownPseudoElement(PseudoElementSelector selector, bool functional)
    {
        var valid = selector.Kind switch
        {
            // Compatibility §4: an unknown ::-webkit- pseudo-element is valid
            // and matches nothing.
            PseudoElement.Unknown => !functional && selector.Name.StartsWith("-webkit-", StringComparison.Ordinal),
            PseudoElement.Part or PseudoElement.Slotted => functional,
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

    private object? ParsePseudoArgument(string name, IReadOnlyList<CssComponentValue> values)
    {
        switch (name)
        {
            // :is() and :where() take a forgiving selector list.
            case "is" or "where" or "matches":
                return ParseForgiving(values);
            case "not":
                return ParseChild(values, relative: false);
            case "has":
                return ParseChild(values, relative: true);
            case "host" or "host-context":
                return ParseCompoundArgument(values) ?? throw new FormatException($"':{name}()' takes one compound selector.");
            case "dir":
                return SingleIdent(values)?.ToLowerInvariant() ?? throw new FormatException("':dir()' takes one identifier.");
            case "lang":
                return FirstValueText(values)?.ToLowerInvariant()
                    ?? throw new FormatException($"':{name}()' needs an argument.");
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

    // CSS Shadow 1 §3.2.3: the argument of :host() and :host-context() is one
    // compound selector. Null when it is anything else, which matches nothing.
    private SelectorList? ParseCompoundArgument(IReadOnlyList<CssComponentValue> values)
    {
        SelectorList list;
        try
        {
            list = ParseChild(values, relative: false);
        }
        catch (FormatException)
        {
            return null;
        }

        return list.Selectors is [{ Parts: [{ CombinatorFromPrevious: SelectorCombinator.None }] } complex]
            && complex.TargetPseudoElement is null
            ? list
            : null;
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
        var tokens = new List<CssToken>(block.Values.Count);
        foreach (var value in block.Values)
        {
            if (value is CssTokenValue { Token: var token })
            {
                if (token.Type != CssTokenType.Whitespace)
                {
                    tokens.Add(token);
                }
            }
            else
            {
                return false;
            }
        }

        // CSS Namespaces 3 §6.4: `*|name` matches the name in any namespace,
        // `|name` and a bare name match only attributes in no namespace, and an
        // undeclared prefix makes the selector invalid.
        var index = 0;
        string? namespaceUri = string.Empty;
        string? prefix = null;
        if (IsAttributeToken(tokens, 0, '*') && IsAttributeToken(tokens, 1, '|') && IsIdentAt(tokens, 2))
        {
            namespaceUri = null;
            prefix = "*";
            index = 2;
        }
        else if (IsAttributeToken(tokens, 0, '|') && IsIdentAt(tokens, 1))
        {
            prefix = string.Empty;
            index = 1;
        }
        else if (IsIdentAt(tokens, 0) && IsAttributeToken(tokens, 1, '|') && IsIdentAt(tokens, 2))
        {
            prefix = tokens[0].Value;
            if (!_context.Namespaces.TryGetValue(prefix, out namespaceUri))
            {
                return false;
            }

            index = 2;
        }

        if (!IsIdentAt(tokens, index))
        {
            return false;
        }

        var writtenName = tokens[index].Value;
        var name = Starling.Common.Text.AsciiCase.Lowercase(writtenName);
        index++;
        if (index == tokens.Count)
        {
            selector = new AttributeSelector(name, AttributeOperator.Exists, null, AttributeValueCase.DocumentDefault)
            {
                WrittenName = writtenName,
                NamespaceUri = namespaceUri,
                Prefix = prefix,
            };
            return true;
        }

        var op = AttributeOperator.Equals;
        if (tokens[index].Type == CssTokenType.Delim && tokens[index].Delimiter != '=')
        {
            AttributeOperator? parsed = tokens[index].Delimiter switch
            {
                '~' => AttributeOperator.Includes,
                '|' => AttributeOperator.DashMatch,
                '^' => AttributeOperator.Prefix,
                '$' => AttributeOperator.Suffix,
                '*' => AttributeOperator.Substring,
                _ => null,
            };
            if (parsed is not { } known)
            {
                return false;
            }

            op = known;
            index++;
        }

        if (!IsAttributeToken(tokens, index, '='))
        {
            return false;
        }

        index++;
        if (index >= tokens.Count || tokens[index].Type is not (CssTokenType.Ident or CssTokenType.String))
        {
            return false;
        }

        var attributeValue = tokens[index].Value;
        index++;
        var valueCase = AttributeValueCase.DocumentDefault;
        if (IsIdentAt(tokens, index))
        {
            var modifier = tokens[index].Value;
            // Selectors 4 §6.3: the flag is ASCII case-insensitive, so U+0131 is not `i`.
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

            index++;
        }

        if (index != tokens.Count)
        {
            return false;
        }

        selector = new AttributeSelector(name, op, attributeValue, valueCase)
        {
            WrittenName = writtenName,
            NamespaceUri = namespaceUri,
            Prefix = prefix,
        };
        return true;
    }

    private static bool IsIdentAt(List<CssToken> tokens, int index)
        => index < tokens.Count && tokens[index].Type == CssTokenType.Ident;

    private static bool IsAttributeToken(List<CssToken> tokens, int index, char delimiter)
        => index < tokens.Count && tokens[index].Type == CssTokenType.Delim && tokens[index].Delimiter == delimiter;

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

    private static string? FirstValueText(IReadOnlyList<CssComponentValue> values)
        => values.OfType<CssTokenValue>()
            .FirstOrDefault(v => v.Token.Type != CssTokenType.Whitespace)
            ?.Token.Value;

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
