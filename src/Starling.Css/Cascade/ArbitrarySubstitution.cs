// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>
/// Computed-value-time substitution (CSS Variables 1 §3, CSS Values 5
/// §§8–9, CSS Functions 1 §3). Each
/// function is replaced by tokens, and only then is the declaration parsed with
/// the grammar of its property.
/// </summary>
internal static partial class ArbitrarySubstitution
{
    // Substituted declarations that differ only in the variable values they read
    // parse to the same result. Script can make the substituted text unbounded,
    // so the cache starts over when it is full.
    private const int MaxCachedDeclarations = 4096;
    private static readonly ConcurrentDictionary<SubstitutedDeclaration, Outcome> s_parsed = new(SubstitutedDeclarationComparer.Instance);
    private static int s_parsedCount;

    // CSS Values 5 appendix A "Safely Handling Overly-Long Substitution": a
    // limit on what the functions of one value expand into, so that custom
    // properties which each read the one before twice cannot take memory
    // without bound. The length of a value is about its length as text. A
    // result that nests deeper than the parser allows is over the limit too,
    // as the code that reads a value recurses into it.
    private const int MaxSubstitutedLength = 2 * 1024 * 1024;

    // Animation frames parse apart from the cascade: their values change every frame and would
    // evict the declarations the cascade reuses. Within a frame, the elements one animated
    // custom property reaches substitute the same tokens and share one parse.
    private const int MaxCachedFrameDeclarations = 256;
    private static readonly ConcurrentDictionary<SubstitutedDeclaration, Outcome> s_frameParsed = new(SubstitutedDeclarationComparer.Instance);
    private static int s_frameParsedCount;

    /// <summary>
    /// Returns the value of <see cref="CssPendingSubstitution.Longhand"/>, a
    /// CSS-wide keyword when the substitution is one, or null when the
    /// declaration is invalid at computed-value time (CSS Variables 1 §3.2).
    /// </summary>
    internal static CssValue? Resolve(CssPendingSubstitution pending, ref Scope scope)
    {
        if (pending.Longhand is PropertyId.FontSize or PropertyId.LineHeight && scope.Registrations.Count != 0)
        {
            // A registered length can depend on the font size or line height
            // being computed. Only a substitution that actually reads it cycles.
            var lookup = new RegisteredLengthLookup(scope, pending.Longhand);
            var substituted = Substitute(pending.Property, pending.Values, lookup, scope.Element);
            return lookup.Cyclic ? null : ValueFor(substituted, pending, scope.Element);
        }

        scope.Memo ??= new Dictionary<IReadOnlyList<CssComponentValue>, Outcome>(ReferenceEqualityComparer.Instance);
        if (!scope.Memo.TryGetValue(pending.Values, out var outcome))
        {
            var lookup = new MapLookup(scope.CustomProperties, scope.LengthsFor(pending.Longhand), scope.Identifiers);
            outcome = Substitute(pending.Property, pending.Values, lookup, scope.Element);
            scope.Memo[pending.Values] = outcome;
        }

        return ValueFor(outcome, pending, scope.Element);
    }

    /// <summary>Resolves one value outside a cascade, as
    /// <see cref="Resolve(CssPendingSubstitution, ref Scope)"/> does.</summary>
    internal static CssValue? Resolve(
        CssPendingSubstitution pending,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element,
        CssResolutionContext? lengths = null,
        IdentifierContext? identifiers = null)
        => ValueFor(Substitute(pending.Property, pending.Values, new MapLookup(customProperties, lengths, identifiers), element), pending, element);

    /// <summary>Resolves one value for an animation frame.</summary>
    internal static CssValue? ResolveForFrame(
        CssPendingSubstitution pending,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element,
        CssResolutionContext? lengths = null,
        IdentifierContext? identifiers = null)
    {
        var substituted = new List<CssComponentValue>(pending.Values.Count);
        return TrySubstitute(pending.Values, new MapLookup(customProperties, lengths, identifiers), element, substituted, pending.Property)
            ? ValueFor(Cached(s_frameParsed, ref s_frameParsedCount, MaxCachedFrameDeclarations, pending.Property, substituted), pending, element)
            : null;
    }

    // Different declaration bases can share the same substituted token cache.
    private static CssValue? ValueFor(Outcome outcome, CssPendingSubstitution pending, Element element)
    {
        if (outcome.ValueFor(pending.Longhand) is not { } value
            || pending.Longhand == PropertyId.ViewTransitionName && !pending.UserAgent && PropertyRegistry.ReservedTransitionName(value))
        {
            return null;
        }
        return ComputedUrls.Resolve(value, element, pending.BaseUrl);
    }

    private static Outcome Substitute<TLookup>(
        string property,
        IReadOnlyList<CssComponentValue> values,
        TLookup customProperties,
        Element element)
        where TLookup : ICustomPropertyLookup
    {
        var substituted = new List<CssComponentValue>(values.Count);
        if (!TrySubstitute(values, customProperties, element, substituted, property))
        {
            return Outcome.Invalid;
        }

        return Cached(s_parsed, ref s_parsedCount, MaxCachedDeclarations, property, substituted);
    }

    private static Outcome Cached(
        ConcurrentDictionary<SubstitutedDeclaration, Outcome> cache, ref int count, int max, string property, List<CssComponentValue> substituted)
    {
        // Check provenance before looking up a parse shared by equal token text.
        if (HasAttributeUrl(substituted))
        {
            return Outcome.Invalid;
        }
        var key = new SubstitutedDeclaration(property, substituted);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var outcome = Parse(property, substituted);
        if (Interlocked.Increment(ref count) > max)
        {
            cache.Clear();
            Volatile.Write(ref count, 0);
        }

        cache.TryAdd(key, outcome);
        return outcome;
    }

    private static Outcome Parse(string property, List<CssComponentValue> substituted)
    {
        // CSS Values 5 appendix A: a value that is only a CSS-wide keyword
        // after substitution acts as that keyword.
        if (PropertyRegistry.CssWideKeyword(substituted) is { } keyword)
        {
            return new WideKeyword(new CssKeyword(keyword));
        }

        PropertyDeclaration[] declarations;
        try
        {
            // Cache the origin-independent parse. ValueFor applies the
            // reserved UA namespace to each declaration on retrieval.
            declarations = [.. PropertyRegistry.ParseForOrigin(new CssDeclaration(property, substituted), userAgent: true)];
        }
        catch (FormatException)
        {
            return Outcome.Invalid;
        }

        return declarations.Length == 0 ? Outcome.Invalid : new Parsed(declarations);
    }

    /// <summary>
    /// Appends <paramref name="values"/> to <paramref name="output"/> with every
    /// substitution function replaced. Returns false when a function has neither
    /// a value nor a fallback, which makes the declaration invalid at
    /// computed-value time, as does a result longer than the substitution
    /// limit. <paramref name="customProperties"/> must hold no reference cycle.
    /// </summary>
    internal static bool TrySubstitute<TLookup>(
        IReadOnlyList<CssComponentValue> values,
        TLookup customProperties,
        Element element,
        List<CssComponentValue> output, string property = "")
        where TLookup : ICustomPropertyLookup
    {
        var budget = MaxSubstitutedLength;
        var randoms = new CssRandom.Sequence(property, early: true);
        return TrySubstitute(values, customProperties, element, output, ref budget, ref randoms, depth: 0);
    }

    // budget is the length that the result can still take. It is negative
    // after a failure only when the result went over the limit. depth is the
    // number of functions and blocks around the values in the result.
    private static bool TrySubstitute<TLookup>(
        IReadOnlyList<CssComponentValue> values,
        TLookup customProperties,
        Element element,
        List<CssComponentValue> output,
        ref int budget,
        ref CssRandom.Sequence randoms,
        int depth,
        AttributeExpansion? expansion = null)
        where TLookup : ICustomPropertyLookup
    {
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssFunction function when CssValueParser.IsSubstitutionFunction(function.Name):
                    if (!TrySubstituteReference(function, customProperties, element, output, ref budget, ref randoms, depth, expansion))
                    {
                        return false;
                    }

                    break;

                case CssFunction function when CssValueParser.ContainsSubstitutionFunction(function.Values):
                    {
                        budget = depth < CssParser.MaxNestingDepth ? budget - function.Name.Length - 2 : -1;
                        var arguments = new List<CssComponentValue>(function.Values.Count);
                        if (budget < 0 || !TrySubstitute(function.Values, customProperties, element, arguments, ref budget, ref randoms, depth + 1, expansion))
                        {
                            return false;
                        }

                        output.Add(function with { Values = arguments });
                        break;
                    }

                case CssSimpleBlock block when CssValueParser.ContainsSubstitutionFunction(block.Values):
                    {
                        budget = depth < CssParser.MaxNestingDepth ? budget - 2 : -1;
                        var contents = new List<CssComponentValue>(block.Values.Count);
                        if (budget < 0 || !TrySubstitute(block.Values, customProperties, element, contents, ref budget, ref randoms, depth + 1, expansion))
                        {
                            return false;
                        }

                        output.Add(block with { Values = contents });
                        break;
                    }

                default:
                    if (!TryCharge(values[i], ref budget, depth))
                    {
                        return false;
                    }

                    output.Add(values[i]);
                    break;
            }
        }

        return true;
    }

    // Takes the length of value from budget. The walk ends when the budget
    // does, so a value that shares its parts many times costs no more than
    // the limit to measure.
    private static bool TryCharge(CssComponentValue value, ref int budget, int depth)
    {
        switch (value)
        {
            case CssTokenValue token:
                budget -= 1 + token.Token.Value.Length;
                return budget >= 0;
            case CssFunction function:
                budget = depth < CssParser.MaxNestingDepth ? budget - function.Name.Length - 2 : -1;
                return budget >= 0 && TryCharge(function.Values, ref budget, depth + 1);
            case CssSimpleBlock block:
                budget = depth < CssParser.MaxNestingDepth ? budget - 2 : -1;
                return budget >= 0 && TryCharge(block.Values, ref budget, depth + 1);
            default:
                budget--;
                return budget >= 0;
        }
    }

    private static bool TryCharge(IReadOnlyList<CssComponentValue> values, ref int budget, int depth)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (!TryCharge(values[i], ref budget, depth))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TrySubstituteReference<TLookup>(
        CssFunction reference,
        TLookup customProperties,
        Element element,
        List<CssComponentValue> output,
        ref int budget,
        ref CssRandom.Sequence randoms,
        int depth,
        AttributeExpansion? expansion)
        where TLookup : ICustomPropertyLookup
    {
        if (reference.Name.Equals("if", StringComparison.OrdinalIgnoreCase))
        {
            return TrySubstituteCondition(reference, customProperties, element, output, ref budget, ref randoms, depth, expansion);
        }
        if (reference.Name.StartsWith("--", StringComparison.Ordinal))
        {
            return TrySubstituteCustomFunction(reference, customProperties, element, output, ref budget, ref randoms, depth, expansion);
        }
        if (reference.Name.Equals("random-item", StringComparison.OrdinalIgnoreCase))
        {
            return TrySubstituteRandomItem(reference, customProperties, element, output, ref budget, ref randoms, depth, expansion);
        }
        if (reference.Name.Equals("ident", StringComparison.OrdinalIgnoreCase))
        {
            return TrySubstituteIdentifier(reference, customProperties, element, output, ref budget, ref randoms, depth, expansion);
        }
        var start = output.Count;
        var budgetAtStart = budget;
        var attribute = reference.Name.Equals("attr", StringComparison.OrdinalIgnoreCase);
        var inherited = reference.Name.Equals("inherit", StringComparison.OrdinalIgnoreCase);
        var untyped = false;
        bool valid;
        if (attribute)
        {
            valid = TrySubstituteAttribute(reference, customProperties, element, output, ref budget, ref randoms, depth, expansion, out untyped);
        }
        else if (inherited)
        {
            var position = 0;
            var head = CssAttrArgument.Unwrap(new ComponentValues(reference.Values).ReadArgument(ref position));
            var name = ResolveVariableName(CustomFunction.Trim(head), customProperties, element,
                ref budget, ref randoms, depth, expansion, ref attribute);
            var inheritedValue = name is null ? null : InheritedValue(name, customProperties);
            valid = inheritedValue is not null
                && TrySubstitute(inheritedValue, customProperties, element, output, ref budget, ref randoms, depth, expansion);
        }
        else if (reference.Name.Equals("var", StringComparison.OrdinalIgnoreCase))
        {
            var name = ResolveVariableName(reference.Values, customProperties, element, ref budget, ref randoms, depth, expansion, ref attribute);
            valid = name is not null && customProperties.TryGetValue(name, out var value)
                && TrySubstitute(value, customProperties, element, output, ref budget, ref randoms, depth, expansion);
            attribute |= name is not null && customProperties is FunctionFrame frame && frame.RejectedAttribute(name);
        }
        else
        {
            valid = CssValueParser.Parse([reference]) is CssEnvReference env
                && EnvironmentVariables.TryGetValue(env, out var envValue)
                && TrySubstitute(envValue, customProperties, element, output, ref budget, ref randoms, depth, expansion);
        }

        if (!valid)
        {
            // A function inside a cycle or past the expansion limit cannot recover.
            if (budget < 0 || expansion?.Cyclic == true)
            {
                return false;
            }

            output.RemoveRange(start, output.Count - start);
            budget = budgetAtStart;
            var comma = IndexOfComma(reference.Values);
            if (comma < 0)
            {
                if (!untyped)
                {
                    return false;
                }
                output.Add(new CssTokenValue(new CssToken(CssTokenType.String, string.Empty)));
            }
            else
            {
                var fallback = Fallback(reference.Values, comma + 1, inherited || reference.Name.Equals("attr", StringComparison.OrdinalIgnoreCase));
                if (!TrySubstitute(fallback, customProperties, element, output, ref budget, ref randoms, depth, expansion))
                {
                    return false;
                }
            }
        }

        if (attribute || HasAttributeValue(output, start))
        {
            MarkAttributeValues(output, start);
        }
        return true;
    }

    // CSS Values 5 §8.6. Even a non-inheriting registered property
    // can be read explicitly on the parent, or from the calling frame.
    private static IReadOnlyList<CssComponentValue>? InheritedValue<TLookup>(string name, TLookup lookup)
        where TLookup : ICustomPropertyLookup
    {
        if (lookup is FunctionFrame frame)
        {
            return frame.Inherited(name);
        }
        var context = lookup.Identifiers;
        return context?.Inherited?.GetValueOrDefault(name)
            ?? context?.Registrations?.GetValueOrDefault(name)?.InitialValue;
    }

    private static IReadOnlyList<CssComponentValue> Fallback(
        IReadOnlyList<CssComponentValue> values, int start, bool unwrap)
    {
        var end = values.Count;
        while (start < end && values[start] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            start++;
        }
        while (end > start && values[end - 1] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            end--;
        }
        // CSS Values 5 §3.1.1. A sole braced argument protects internal commas.
        if (unwrap && end - start == 1 && values[start] is CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block)
        {
            return block.Values;
        }
        var fallback = new List<CssComponentValue>(end - start);
        for (var i = start; i < end; i++)
        {
            fallback.Add(values[i]);
        }
        return fallback;
    }

    private static string? VariableName(IReadOnlyList<CssComponentValue> values)
    {
        string? name = null;
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token.Type: CssTokenType.Comma }:
                    return name;
                case CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var value } }
                    when name is null && value.StartsWith("--", StringComparison.Ordinal):
                    name = value;
                    break;
                default:
                    return null;
            }
        }
        return name;
    }

    private static int IndexOfComma(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                return i;
            }
        }

        return -1;
    }

    internal interface ICustomRollback
    {
        IReadOnlyList<CssComponentValue>? Previous(string name, string keyword);
    }

    /// <summary>The custom properties a <c>var()</c> reads.</summary>
    internal interface ICustomPropertyLookup
    {
        IdentifierContext? Identifiers => null;
        CssResolutionContext? Lengths => Identifiers?.Lengths;

        bool IsResolving(string name) => false;

        bool TryGetValue(string name, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value);
    }

    /// <summary>The computed custom properties of an element.</summary>
    internal readonly struct MapLookup(IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> map,
        CssResolutionContext? lengths = null, IdentifierContext? identifiers = null) : ICustomPropertyLookup
    {
        public IdentifierContext? Identifiers { get; } = identifiers;
        public CssResolutionContext? Lengths { get; } = lengths;

        public bool TryGetValue(string name, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value)
            => map.TryGetValue(name, out value);
    }

    /// <summary>
    /// The substitution inputs of one element: its computed custom properties
    /// and the element <c>attr()</c> reads. The memo shares one substitution
    /// among the longhands of a declaration.
    /// </summary>
    internal struct Scope(IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element, IReadOnlyDictionary<string, CustomPropertyRegistration> registrations, IdentifierContext? identifiers = null)
    {
        internal IdentifierContext? Identifiers { get; } = identifiers;

        internal readonly CssResolutionContext? LengthsFor(PropertyId target)
            => target == PropertyId.FontSize ? Identifiers?.FontLengths
                : Identifiers is { Lengths: { } lengths, FontLengths: { } fontLengths }
                    ? StyleEngine.PropertyContext(target, lengths, fontLengths) : null;

        public IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> CustomProperties { get; } = customProperties;

        public Element Element { get; } = element;

        internal IReadOnlyDictionary<string, CustomPropertyRegistration> Registrations { get; } = registrations;

        internal Dictionary<IReadOnlyList<CssComponentValue>, Outcome>? Memo { get; set; }
    }

    // CSS Properties and Values API 1 §2.7. Font-relative lengths add
    // dependency edges for registered properties with a length syntax.
    private sealed class RegisteredLengthLookup(Scope scope, PropertyId target) : ICustomPropertyLookup
    {
        public IdentifierContext? Identifiers => scope.Identifiers;
        public CssResolutionContext? Lengths => scope.LengthsFor(target);

        internal bool Cyclic { get; private set; }

        public bool TryGetValue(string name, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value)
        {
            if (!scope.CustomProperties.TryGetValue(name, out value))
            {
                return false;
            }
            if (scope.Registrations.TryGetValue(name, out var registration) && registration.Syntax.IncludesLength)
            {
                Cyclic |= DependsOnTarget(value);
            }
            return true;
        }

        private bool DependsOnTarget(IReadOnlyList<CssComponentValue> values)
        {
            for (var i = 0; i < values.Count; i++)
            {
                switch (values[i])
                {
                    case CssTokenValue { Token: { Type: CssTokenType.Dimension, Unit: var unit } }:
                        var length = Starling.Common.Text.AsciiCase.Lowercase(unit);
                        if (length == "lh" || (target == PropertyId.FontSize && length is "em" or "ex" or "cap" or "ch" or "ic")
                            || (ReferenceEquals(scope.Element, scope.Element.OwnerDocument?.DocumentElement)
                                && (length == "rlh" || (target == PropertyId.FontSize && length is "rem" or "rex" or "rch" or "rcap" or "ric"))))
                        {
                            return true;
                        }
                        break;
                    case CssFunction fn when DependsOnTarget(fn.Values):
                    case CssSimpleBlock block when DependsOnTarget(block.Values):
                        return true;
                }
            }
            return false;
        }
    }

    internal abstract class Outcome
    {
        public static Outcome Invalid { get; } = new InvalidOutcome();

        public abstract CssValue? ValueFor(PropertyId longhand);

        private sealed class InvalidOutcome : Outcome
        {
            public override CssValue? ValueFor(PropertyId longhand) => null;
        }
    }

    private sealed class WideKeyword(CssKeyword keyword) : Outcome
    {
        public override CssValue? ValueFor(PropertyId longhand) => keyword;
    }

    private sealed class Parsed(PropertyDeclaration[] declarations) : Outcome
    {
        // A valid shorthand resets the longhands it does not set to their
        // initial values.
        public override CssValue? ValueFor(PropertyId longhand)
        {
            foreach (var declaration in declarations)
            {
                if (declaration.Id == longhand)
                {
                    return declaration.Value;
                }
            }

            return PropertyRegistry.InitialValue(longhand);
        }
    }

    private readonly record struct SubstitutedDeclaration(string Property, IReadOnlyList<CssComponentValue> Tokens);

    // Compares the token text, not the list instances, so every element whose
    // substitution yields the same tokens shares one parse.
    private sealed class SubstitutedDeclarationComparer : IEqualityComparer<SubstitutedDeclaration>
    {
        public static SubstitutedDeclarationComparer Instance { get; } = new();

        public bool Equals(SubstitutedDeclaration x, SubstitutedDeclaration y)
            => string.Equals(x.Property, y.Property, StringComparison.Ordinal) && SequenceEquals(x.Tokens, y.Tokens);

        public int GetHashCode(SubstitutedDeclaration obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Property, StringComparer.Ordinal);
            AddSequence(ref hash, obj.Tokens);
            return hash.ToHashCode();
        }

        private static bool SequenceEquals(IReadOnlyList<CssComponentValue> x, IReadOnlyList<CssComponentValue> y)
        {
            if (x.Count != y.Count)
            {
                return false;
            }

            for (var i = 0; i < x.Count; i++)
            {
                var equal = (x[i], y[i]) switch
                {
                    (CssTokenValue a, CssTokenValue b) => a.Token == b.Token,
                    (CssFunction a, CssFunction b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal) && SequenceEquals(a.Values, b.Values),
                    (CssSimpleBlock a, CssSimpleBlock b) => a.StartToken == b.StartToken && SequenceEquals(a.Values, b.Values),
                    _ => false,
                };
                if (!equal)
                {
                    return false;
                }
            }

            return true;
        }

        private static void AddSequence(ref HashCode hash, IReadOnlyList<CssComponentValue> values)
        {
            hash.Add(values.Count);
            foreach (var value in values)
            {
                switch (value)
                {
                    case CssTokenValue token:
                        hash.Add(token.Token);
                        break;
                    case CssFunction function:
                        hash.Add(function.Name, StringComparer.Ordinal);
                        AddSequence(ref hash, function.Values);
                        break;
                    case CssSimpleBlock block:
                        hash.Add(block.StartToken);
                        AddSequence(ref hash, block.Values);
                        break;
                }
            }
        }
    }
}
