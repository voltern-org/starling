// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>
/// Computed-value-time substitution of <c>var()</c>, <c>env()</c> and
/// <c>attr()</c> (CSS Variables 1 §3, CSS Values 5 §8.7 and appendix A). Each
/// function is replaced by tokens, and only then is the declaration parsed with
/// the grammar of its property.
/// </summary>
internal static class ArbitrarySubstitution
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
        scope.Memo ??= new Dictionary<IReadOnlyList<CssComponentValue>, Outcome>(ReferenceEqualityComparer.Instance);
        if (!scope.Memo.TryGetValue(pending.Values, out var outcome))
        {
            outcome = Substitute(pending.Property, pending.Values, new MapLookup(scope.CustomProperties), scope.Element);
            scope.Memo[pending.Values] = outcome;
        }

        return ValueFor(outcome, pending, scope.Element);
    }

    /// <summary>Resolves one value outside a cascade, as
    /// <see cref="Resolve(CssPendingSubstitution, ref Scope)"/> does.</summary>
    internal static CssValue? Resolve(
        CssPendingSubstitution pending,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element)
        => ValueFor(Substitute(pending.Property, pending.Values, new MapLookup(customProperties), element), pending, element);

    /// <summary>Resolves one value for an animation frame.</summary>
    internal static CssValue? ResolveForFrame(
        CssPendingSubstitution pending,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element)
    {
        var substituted = new List<CssComponentValue>(pending.Values.Count);
        return TrySubstitute(pending.Values, new MapLookup(customProperties), element, substituted)
            ? ValueFor(Cached(s_frameParsed, ref s_frameParsedCount, MaxCachedFrameDeclarations, pending.Property, substituted), pending, element)
            : null;
    }

    // Different declaration bases can share the same substituted token cache.
    private static CssValue? ValueFor(Outcome outcome, CssPendingSubstitution pending, Element element)
        => outcome.ValueFor(pending.Longhand) is { } value ? ComputedUrls.Resolve(value, element, pending.BaseUrl) : null;

    private static Outcome Substitute(
        string property,
        IReadOnlyList<CssComponentValue> values,
        MapLookup customProperties,
        Element element)
    {
        var substituted = new List<CssComponentValue>(values.Count);
        if (!TrySubstitute(values, customProperties, element, substituted))
        {
            return Outcome.Invalid;
        }

        return Cached(s_parsed, ref s_parsedCount, MaxCachedDeclarations, property, substituted);
    }

    private static Outcome Cached(
        ConcurrentDictionary<SubstitutedDeclaration, Outcome> cache, ref int count, int max, string property, List<CssComponentValue> substituted)
    {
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
        if (SingleIdent(substituted) is { } ident && IsCssWideKeyword(ident))
        {
            return new WideKeyword(new CssKeyword(ident.ToLowerInvariant()));
        }

        PropertyDeclaration[] declarations;
        try
        {
            declarations = [.. PropertyRegistry.Parse(new CssDeclaration(property, substituted))];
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
        List<CssComponentValue> output)
        where TLookup : ICustomPropertyLookup
    {
        var budget = MaxSubstitutedLength;
        return TrySubstitute(values, customProperties, element, output, ref budget, depth: 0);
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
        int depth)
        where TLookup : ICustomPropertyLookup
    {
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssFunction function when CssValueParser.IsSubstitutionFunction(function.Name):
                    if (!TrySubstituteReference(function, customProperties, element, output, ref budget, depth))
                    {
                        return false;
                    }

                    break;

                case CssFunction function when CssValueParser.ContainsSubstitutionFunction(function.Values):
                    {
                        budget = depth < CssParser.MaxNestingDepth ? budget - function.Name.Length - 2 : -1;
                        var arguments = new List<CssComponentValue>(function.Values.Count);
                        if (budget < 0 || !TrySubstitute(function.Values, customProperties, element, arguments, ref budget, depth + 1))
                        {
                            return false;
                        }

                        output.Add(new CssFunction(function.Name, arguments));
                        break;
                    }

                case CssSimpleBlock block when CssValueParser.ContainsSubstitutionFunction(block.Values):
                    {
                        budget = depth < CssParser.MaxNestingDepth ? budget - 2 : -1;
                        var contents = new List<CssComponentValue>(block.Values.Count);
                        if (budget < 0 || !TrySubstitute(block.Values, customProperties, element, contents, ref budget, depth + 1))
                        {
                            return false;
                        }

                        output.Add(new CssSimpleBlock(block.StartToken, contents));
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
        int depth)
        where TLookup : ICustomPropertyLookup
    {
        var start = output.Count;
        var budgetAtStart = budget;
        if (TrySubstituteValue(reference, customProperties, element, output, ref budget, depth))
        {
            return true;
        }

        // A function that expands past the limit has the guaranteed-invalid
        // value, and no fallback stands in for it.
        if (budget < 0)
        {
            return false;
        }

        // The value may have been partly written before a nested reference failed.
        output.RemoveRange(start, output.Count - start);
        budget = budgetAtStart;

        var comma = IndexOfComma(reference.Values);
        if (comma < 0)
        {
            // CSS Values 5 §8.7.1: an untyped attr() falls back to the empty string.
            if (reference.Name.Equals("attr", StringComparison.OrdinalIgnoreCase)
                && CssValueParser.Parse([reference]) is CssAttrReference { TypeOrUnit: null })
            {
                output.Add(new CssTokenValue(new CssToken(CssTokenType.String, string.Empty)));
                return true;
            }

            return false;
        }

        var fallback = new List<CssComponentValue>(reference.Values.Count - comma - 1);
        for (var i = comma + 1; i < reference.Values.Count; i++)
        {
            fallback.Add(reference.Values[i]);
        }

        return TrySubstitute(fallback, customProperties, element, output, ref budget, depth);
    }

    private static bool TrySubstituteValue<TLookup>(
        CssFunction reference,
        TLookup customProperties,
        Element element,
        List<CssComponentValue> output,
        ref int budget,
        int depth)
        where TLookup : ICustomPropertyLookup
    {
        if (reference.Name.Equals("var", StringComparison.OrdinalIgnoreCase))
        {
            return FirstIdent(reference.Values) is { } name
                && customProperties.TryGetValue(name, out var value)
                && TrySubstitute(value, customProperties, element, output, ref budget, depth);
        }

        if (reference.Name.Equals("attr", StringComparison.OrdinalIgnoreCase))
        {
            var start = output.Count;
            if (CssValueParser.Parse([reference]) is not CssAttrReference attr
                || element.GetAttribute(attr.AttrName) is not { } raw
                || !TryAppendAttrValue(raw, attr.TypeOrUnit, output))
            {
                return false;
            }

            for (var i = start; i < output.Count; i++)
            {
                if (!TryCharge(output[i], ref budget, depth))
                {
                    return false;
                }
            }

            return true;
        }

        return CssValueParser.Parse([reference]) is CssEnvReference env
            && EnvironmentVariables.TryGetValue(env, out var envValue)
            && TrySubstitute(envValue, customProperties, element, output, ref budget, depth);
    }

    // CSS Values 5 §8.7.1: an untyped attr() is the attribute as a string; a
    // typed one is the attribute parsed as that type.
    private static bool TryAppendAttrValue(string raw, string? typeOrUnit, List<CssComponentValue> output)
    {
        if (typeOrUnit is null)
        {
            output.Add(new CssTokenValue(new CssToken(CssTokenType.String, raw)));
            return true;
        }

        var unit = typeOrUnit.Trim().ToLowerInvariant();
        var coerced = AttrResolver.Coerce(raw, typeOrUnit);
        CssToken? token = coerced switch
        {
            CssString text => new CssToken(CssTokenType.String, text.Value),
            CssUrl url => new CssToken(CssTokenType.Url, url.Value),
            CssKeyword keyword => new CssToken(CssTokenType.Ident, keyword.Ident ?? keyword.Name),
            CssNumber number => new CssToken(CssTokenType.Number, Number: number.Value, IsInteger: double.IsInteger(number.Value)),
            CssPercentage percentage => new CssToken(CssTokenType.Percentage, Number: percentage.Value),
            CssLength length => new CssToken(CssTokenType.Dimension, Number: length.Value, Unit: length.Unit.ToCssText()),
            CssAngle angle => new CssToken(CssTokenType.Dimension, Number: angle.Value, Unit: unit),
            CssTime time => new CssToken(CssTokenType.Dimension, Number: time.Value, Unit: unit),
            CssFrequency frequency => new CssToken(CssTokenType.Dimension, Number: frequency.Value, Unit: unit),
            CssResolution resolution => new CssToken(CssTokenType.Dimension, Number: resolution.Value, Unit: unit),
            _ => null,
        };
        if (token is { } value)
        {
            output.Add(new CssTokenValue(value));
            return true;
        }

        // A color attribute is a hex color or a color name, so it tokenizes to
        // the color itself.
        if (coerced is CssColor)
        {
            output.AddRange(new CssParser(raw.Trim()).ParseComponentValueList());
            return true;
        }

        return false;
    }

    private static string? FirstIdent(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not CssTokenValue { Token: var token })
            {
                return null;
            }

            if (token.Type == CssTokenType.Whitespace)
            {
                continue;
            }

            return token.Type == CssTokenType.Ident ? token.Value : null;
        }

        return null;
    }

    // The ident when the tokens are one ident and whitespace.
    private static string? SingleIdent(IReadOnlyList<CssComponentValue> values)
    {
        string? ident = null;
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token: { Type: CssTokenType.Ident } token } when ident is null:
                    ident = token.Value;
                    continue;
                default:
                    return null;
            }
        }

        return ident;
    }

    private static bool IsCssWideKeyword(string ident)
        => ident.Equals("inherit", StringComparison.OrdinalIgnoreCase)
            || ident.Equals("initial", StringComparison.OrdinalIgnoreCase)
            || ident.Equals("unset", StringComparison.OrdinalIgnoreCase)
            || ident.Equals("revert", StringComparison.OrdinalIgnoreCase)
            || ident.Equals("revert-layer", StringComparison.OrdinalIgnoreCase);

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

    /// <summary>The custom properties a <c>var()</c> reads.</summary>
    internal interface ICustomPropertyLookup
    {
        bool TryGetValue(string name, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value);
    }

    /// <summary>The computed custom properties of an element.</summary>
    internal readonly struct MapLookup(IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> map) : ICustomPropertyLookup
    {
        public bool TryGetValue(string name, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out IReadOnlyList<CssComponentValue> value)
            => map.TryGetValue(name, out value);
    }

    /// <summary>
    /// The substitution inputs of one element: its computed custom properties
    /// and the element <c>attr()</c> reads. The memo shares one substitution
    /// among the longhands of a declaration.
    /// </summary>
    internal struct Scope(IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties, Element element)
    {
        public IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> CustomProperties { get; } = customProperties;

        public Element Element { get; } = element;

        internal Dictionary<IReadOnlyList<CssComponentValue>, Outcome>? Memo { get; set; }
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
