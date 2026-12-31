using System.Collections.Frozen;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cascade;

// CSS Conditional 5 §3: evaluates `@supports` preludes.
public static class SupportsEvaluator
{
    public static bool Supports(string property, string value) =>
        value.Length != 0 && !value.Contains('!') && !value.Contains(';') && Supports($"({property}:{value})");

    // CSS.supports(conditionText) accepts the contents of a supports condition
    // with an implied pair of parentheses around a declaration.
    public static bool Supports(string condition) =>
        EvaluateParens(new CssParser(condition).ParseComponentValueList(), SelectorParseContext.Default);

    // supports() in @import accepts the same implied parentheses.
    internal static bool EvaluateImport(IReadOnlyList<CssComponentValue> values)
        => EvaluateParens(values, SelectorParseContext.Default);

    public static bool Evaluate(IReadOnlyList<CssComponentValue> prelude)
        => Evaluate(prelude, SelectorParseContext.Default);

    internal static bool Evaluate(IReadOnlyList<CssComponentValue> prelude, SelectorParseContext selectors)
    {
        ArgumentNullException.ThrowIfNull(prelude);
        return EvaluateCondition(StripWhitespace(prelude), selectors);
    }

    private static List<CssComponentValue> StripWhitespace(IReadOnlyList<CssComponentValue> values)
    {
        var list = new List<CssComponentValue>();
        foreach (var v in values)
        {
            if (v is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                list.Add(v);
            }
        }

        return list;
    }

    private static bool EvaluateParens(IReadOnlyList<CssComponentValue> values, SelectorParseContext selectors)
    {
        var tokens = StripWhitespace(values);
        if (tokens.Count == 0)
        {
            return false;
        }

        return IsIdent(tokens[0], "not") || tokens[0] is CssSimpleBlock { StartToken: CssTokenType.LeftParen } or CssFunction
            ? EvaluateCondition(tokens, selectors)
            : EvaluateDeclaration(tokens);
    }

    // Each inner condition is a single operand. Even after the result is
    // known, a trailing or mixed operator can invalidate the whole level.
    private static bool EvaluateCondition(List<CssComponentValue> tokens, SelectorParseContext selectors)
    {
        Span<byte> kinds = tokens.Count <= 128 ? stackalloc byte[tokens.Count] : new byte[tokens.Count];
        for (var i = 0; i < tokens.Count; i++)
        {
            kinds[i] = tokens[i] switch
            {
                CssSimpleBlock { StartToken: CssTokenType.LeftParen } block => Operand(EvaluateParens(block.Values, selectors)),
                CssFunction fn => Operand(EvaluateFunction(fn, selectors)),
                var ident when IsIdent(ident, "not") => (byte)'!',
                var ident when IsIdent(ident, "and") => (byte)'&',
                var ident when IsIdent(ident, "or") => (byte)'|',
                _ => 0,
            };
        }

#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssSupportsCondition(kinds) is { } supported)
        {
            return supported;
        }
#endif
        return EvaluateOperators(kinds);

        static byte Operand(bool value) => value ? (byte)'T' : (byte)'F';
    }

    private static bool EvaluateOperators(ReadOnlySpan<byte> kinds)
    {
        const byte Yes = (byte)'T', No = (byte)'F', Not = (byte)'!', And = (byte)'&', Or = (byte)'|';
        if (kinds is [Not, No] or [Yes])
        {
            return true;
        }
        if (kinds is not [Yes or No, And or Or, _, ..] || kinds.Length % 2 == 0)
        {
            return false;
        }

        var result = kinds[0] == Yes;
        for (var i = 1; i < kinds.Length; i += 2)
        {
            if (kinds[i] != kinds[1] || kinds[i + 1] is not (Yes or No))
            {
                return false;
            }
            result = kinds[i] == And ? result && kinds[i + 1] == Yes : result || kinds[i + 1] == Yes;
        }
        return result;
    }

    private static bool EvaluateDeclaration(List<CssComponentValue> tokens)
    {
        // Expect ident ':' value+
        if (tokens.Count < 2)
        {
            return false;
        }

        if (tokens[0] is not CssTokenValue { Token.Type: CssTokenType.Ident } nameTok)
        {
            return false;
        }

        if (tokens[1] is not CssTokenValue { Token.Type: CssTokenType.Colon })
        {
            return false;
        }

        var name = nameTok.Token.Value;
        var valueTokens = tokens.GetRange(2, tokens.Count - 2);
        CssParser.RemoveTrailingImportant(valueTokens);
        foreach (var value in valueTokens)
        {
            if (value is CssTokenValue
                {
                    Token.Type: CssTokenType.Semicolon or CssTokenType.RightBrace
                    or CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.BadString or CssTokenType.BadUrl
                }
                or CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '!' } })
            {
                return false;
            }
        }

        // Custom properties are always supported.
        if (name.StartsWith("--", StringComparison.Ordinal))
        {
            return true;
        }

        return IsSupportedValue(name, valueTokens);
    }

    /// <summary>Whether <paramref name="value"/> is a supported value of the
    /// standard property <paramref name="name"/>. Whitespace between top-level
    /// component values is ignored.</summary>
    internal static bool IsSupportedDeclaration(string name, IReadOnlyList<CssComponentValue> value) =>
        IsSupportedValue(name, StripWhitespace(value));

    private static bool IsSupportedValue(string name, List<CssComponentValue> valueTokens)
    {

        // Try the property registry — yields longhands for shorthands like `margin`.
        // CSS Conditional 5 §2.2: the declaration is "supported" only when the
        // value is actually valid for the property, not merely tokenizable.
        try
        {
            var decl = new CssDeclaration(name, valueTokens, false);
            var parsed = PropertyRegistry.Parse(decl).ToList();
            return parsed.Count > 0 && parsed.All(IsSupportedValue);
        }
        catch
        {
            return false;
        }
    }

    // CSS Conditional 5 §2.2: a declaration is supported only when its value is
    // valid for the property: the registry's grammar check, and then the
    // engine's own value validation.
    private static bool IsSupportedValue(PropertyDeclaration d)
    {
        // CSS Variables 1 §3: a value with a substitution function is valid
        // at parse time.
        if (d.Value is CssPendingSubstitution)
        {
            return true;
        }

        return PropertyRegistry.IsValidLonghandValue(d.Id, d.Value);
    }

    // CSS Conditional 5 §2.1.2. The rule need only be accepted in one
    // legal context. @charset is an encoding declaration, never an at-rule.
    private static readonly FrozenSet<string> SupportedRules = FrozenSet.ToFrozenSet(
    [
        "import", "namespace", "media", "supports", "container", "layer", "scope",
        "starting-style", "keyframes", "-webkit-keyframes", "font-face", "property",
        "counter-style", "view-transition", "page",
        "top-left-corner", "top-left", "top-center", "top-right", "top-right-corner",
        "bottom-left-corner", "bottom-left", "bottom-center", "bottom-right", "bottom-right-corner",
        "left-top", "left-middle", "left-bottom", "right-top", "right-middle", "right-bottom",
    ], StringComparer.OrdinalIgnoreCase);

    private static bool EvaluateFunction(CssFunction fn, SelectorParseContext selectors)
    {
        if (fn.Name.Equals("selector", StringComparison.OrdinalIgnoreCase))
        {
            return SelectorParser.Supports(fn.Values, selectors);
        }

        if (StripWhitespace(fn.Values) is not [CssTokenValue { Token: var token }])
        {
            return false;
        }
        if (fn.Name.Equals("at-rule", StringComparison.OrdinalIgnoreCase))
        {
            return token.Type == CssTokenType.AtKeyword && SupportedRules.Contains(token.Value);
        }
        if (token.Type != CssTokenType.Ident)
        {
            return false;
        }

        return fn.Name.Equals("font-tech", StringComparison.OrdinalIgnoreCase)
            ? FontSourceKeywords.Technologies.TryGetValue(token.Value, out var tech) && FontSourceSupport.IsSupportedTechnology(tech)
            : fn.Name.Equals("font-format", StringComparison.OrdinalIgnoreCase)
                && FontSourceKeywords.Formats.TryGetValue(token.Value, out var format) && FontSourceSupport.IsSupportedFormat(format);
    }

    private static bool IsIdent(CssComponentValue value, string name)
        => value is CssTokenValue { Token.Type: CssTokenType.Ident } tok &&
           tok.Token.Value.Equals(name, StringComparison.OrdinalIgnoreCase);
}
