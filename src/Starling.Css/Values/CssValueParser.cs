using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static class CssValueParser
{
    // CSS Properties and Values §2.3. This is also the limit for colors
    // that are parsed without an element to supply a style context.
    internal static bool IsComputationallyIndependent(IReadOnlyList<CssComponentValue> values)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token: { Type: CssTokenType.Dimension } token }
                    when CssLengthUnitExtensions.TryParse(token.Unit, out var unit) && !unit.IsAbsolute():
                    return false;
                case CssFunction function when IsSubstitutionFunction(function.Name) || TreeCounting.IsTreeCounting(function.Name)
                    || function.Name.Equals("random", StringComparison.OrdinalIgnoreCase):
                    return false;
                case CssFunction function when !IsComputationallyIndependent(function.Values):
                    return false;
                case CssSimpleBlock block when !IsComputationallyIndependent(block.Values):
                    return false;
            }
        }

        return true;
    }

    public static CssValue Parse(IReadOnlyList<CssComponentValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Parse(new ComponentValues(values));
    }

    private static CssValue Parse(ComponentValues values, bool preserveCalculations = false)
    {
        CssValue? first = null;
        List<CssValue>? multiple = null;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            var value = preserveCalculations && values[i] is CssFunction math && IsMathFunction(math.Name.ToLowerInvariant())
                && !ContainsSubstitutionFunction(math.Values)
                ? new CssCalc(CalcEvaluator.ParseFunctionNode(math.Name, math.Values))
                : ParseComponentValue(values[i]);
            if (first is null)
            {
                first = value;
            }
            else
            {
                (multiple ??= [first]).Add(value);
            }
        }

        return multiple is not null ? new CssValueList(multiple) : first ?? new CssValueList(new List<CssValue>());
    }

    public static IReadOnlyList<CssValue> ParseList(IReadOnlyList<CssComponentValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return ParseComponents(values);
    }

    internal static List<CssValue> ParseComponents(IReadOnlyList<CssComponentValue> values, bool gridLine = false,
        bool namedIdentifiers = false, bool preserveCalculations = false)
    {
        var parsed = new List<CssValue>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (gridLine && value is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }
                && !ident.Equals("auto", StringComparison.OrdinalIgnoreCase)
                && !ident.Equals("span", StringComparison.OrdinalIgnoreCase)
                && !Properties.PropertyRegistry.IsCssWideKeyword(ident))
            {
                // A grid line name is case-sensitive, including names that
                // also denote a color or an escaped slash.
                parsed.Add(new CssKeyword(ident == "/" ? @"\/" : ident) { Ident = ident });
            }
            else if (namedIdentifiers && value is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } })
            {
                // A property or animation name can also spell a named color.
                parsed.Add(new CssKeyword(name.ToLowerInvariant()) { Ident = name });
            }
            else if (preserveCalculations && value is CssFunction calculation
                && IsMathFunction(calculation.Name.ToLowerInvariant()) && !ContainsSubstitutionFunction(calculation.Values))
            {
                // Specified range boundaries omit literal defaults only.
                parsed.Add(new CssCalc(CalcEvaluator.ParseFunctionNode(calculation.Name, calculation.Values)));
            }
            else if (value is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                parsed.Add(ParseComponentValue(value));
            }
        }

        return parsed;
    }

    internal static CssValue ParseComponentValue(CssComponentValue value)
        => value switch
        {
            CssTokenValue token => ParseToken(token.Token),
            CssFunction function => ParseFunction(function),
            CssSimpleBlock block => ParseBlock(block),
            _ => new CssKeyword("initial"),
        };

    private static CssFunctionValue ParseBlock(CssSimpleBlock block)
    {
        var items = new List<CssValue>(block.Values.Count);
        for (int i = 0; i < block.Values.Count; i++)
        {
            // Grid line names are custom identifiers even when they spell
            // a named color. Whitespace separates names within the group.
            if (block.StartToken == CssTokenType.LeftSquare && block.Values[i] is CssTokenValue component)
            {
                if (component.Token.Type == CssTokenType.Whitespace)
                {
                    continue;
                }
                if (component.Token.Type == CssTokenType.Ident)
                {
                    var ident = component.Token.Value;
                    items.Add(new CssKeyword(ident.ToLowerInvariant()) { Ident = ident });
                    continue;
                }
            }
            items.Add(ParseComponentValue(block.Values[i]));
        }

        return new CssFunctionValue(block.StartToken.ToString(), items);
    }

    private static CssValue ParseToken(CssToken token)
        => token.Type switch
        {
            CssTokenType.Ident => ParseIdent(token.Value),
            CssTokenType.Number => new CssNumber(token.Number),
            CssTokenType.Percentage => new CssPercentage(token.Number),
            CssTokenType.Dimension => ParseDimension(token.Number, token.Unit),
            CssTokenType.Hash when ColorParser.TryParseHex(token.Value, out var color) => color,
            CssTokenType.String => new CssString(token.Value),
            CssTokenType.Url => new CssUrl(token.Value),
            CssTokenType.Delim => new CssKeyword(token.Delimiter.ToString()),
            _ => new CssKeyword(token.Value),
        };

    private static CssValue ParseIdent(string value)
        => NamedColors.TryGet(value, out var color)
            ? color
            : new CssKeyword(value.ToLowerInvariant()) { Ident = value };

    private static CssValue ParseDimension(double value, string unit)
    {
        if (CssLengthUnitExtensions.TryParse(unit, out var lengthUnit))
        {
            return new CssLength(value, lengthUnit);
        }

        return unit.ToLowerInvariant() switch
        {
            "deg" => new CssAngle(value, CssAngleUnit.Degrees),
            "grad" => new CssAngle(value, CssAngleUnit.Gradians),
            "rad" => new CssAngle(value, CssAngleUnit.Radians),
            "turn" => new CssAngle(value, CssAngleUnit.Turns),
            "s" => new CssTime(value, CssTimeUnit.Seconds),
            "ms" => new CssTime(value, CssTimeUnit.Milliseconds),
            "hz" => new CssFrequency(value, CssFrequencyUnit.Hertz),
            "khz" => new CssFrequency(value, CssFrequencyUnit.Kilohertz),
            "dpi" => new CssResolution(value, CssResolutionUnit.Dpi),
            "dpcm" => new CssResolution(value, CssResolutionUnit.Dpcm),
            "dppx" or "x" => new CssResolution(value, CssResolutionUnit.Dppx),
            _ => new CssDimension(value, unit),
        };
    }

    private static CssValue ParseFunction(CssFunction function)
    {
        var name = function.Name.ToLowerInvariant();
        if (name is "var" or "env" or "attr")
        {
            return ParseSubstitution(name, new ComponentValues(function.Values));
        }

        if (name is "anchor" or "anchor-size")
        {
            return ContainsSubstitutionFunction(function.Values)
                ? new CssUnsubstitutedMath(function)
                : AnchorQueries.Parse(function);
        }

        if (name == "calc-size")
        {
            return ContainsSubstitutionFunction(function.Values)
                ? new CssUnsubstitutedMath(function)
                : CalcEvaluator.ParseSize(new ComponentValues(function.Values));
        }

        if (IsMathFunction(name))
        {
            return ContainsSubstitutionFunction(function.Values)
                ? new CssUnsubstitutedMath(function)
                : CalcEvaluator.ParseFunction(name, function.Values);
        }

        if (IsColorFunction(name))
        {
            if (ContainsSubstitutionFunction(function.Values) || TreeCounting.Contains(function.Values))
            {
                return new CssUnsubstitutedColor(function);
            }

            if (name == "color-mix")
            {
                return ColorParser.TryParseMix(function.Values, out var mix)
                    ? mix.Compute()
                    : new CssFunctionValue(name, []);
            }
            if (name is "color-layers" or "contrast-color")
            {
                return ColorParser.TryParseComposition(name, function.Values, out var composition)
                    ? composition.Compute()
                    : new CssFunctionValue(name, []);
            }
            if (ColorParser.StartsWithFrom(function.Values))
            {
                return ColorParser.TryParseRelative(name, function.Values, out var expression)
                    ? expression.Compute()
                    : new CssFunctionValue(name, []);
            }
            if (ColorParser.TryReadAbsolute(name, function.Values, out var color))
            {
                return color.NeedsContext ? new CssCalculatedColor(color) : color.Compute();
            }
        }

        var input = new ComponentValues(function.Values);
        int position = 0;
        var first = Parse(input.ReadArgument(ref position), preserveCalculations: name == "palette-mix");
        if (name is "url" or "src" && first is CssString url)
        {
            return new CssUrl(url.Value);
        }

        var arguments = new List<CssValue>(1 + input.ArgumentCount(position)) { first };
        while (position <= input.Length)
        {
            arguments.Add(Parse(input.ReadArgument(ref position), preserveCalculations: name == "palette-mix"));
        }

        return new CssFunctionValue(name, arguments);
    }

    internal static bool IsMathFunction(string name)
        => name is "calc" or "min" or "max" or "clamp" or "round" or "mod" or "rem"
            or "sibling-count" or "sibling-index" or "calc-mix" or "random" or "progress"
            or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2"
            or "sqrt" or "pow" or "hypot" or "log" or "exp"
            or "abs" or "sign";

    internal static bool IsSubstitutionFunction(string name)
        => name.Equals("var", StringComparison.OrdinalIgnoreCase)
            || name.Equals("env", StringComparison.OrdinalIgnoreCase)
            || name.Equals("attr", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ident", StringComparison.OrdinalIgnoreCase)
            || name.Equals("if", StringComparison.OrdinalIgnoreCase)
            || name.Equals("inherit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("random-item", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("--", StringComparison.Ordinal);

    internal static bool ContainsSubstitutionFunction(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            switch (values[i])
            {
                case CssFunction function
                    when IsSubstitutionFunction(function.Name) || ContainsSubstitutionFunction(function.Values):
                    return true;
                case CssSimpleBlock block when ContainsSubstitutionFunction(block.Values):
                    return true;
            }
        }

        return false;
    }

    private static bool IsColorFunction(string name)
        => name is "rgb" or "rgba" or "hsl" or "hsla" or "hwb"
            or "lab" or "lch" or "oklab" or "oklch" or "color" or "color-mix" or "alpha"
            or "color-layers" or "contrast-color";

    private static CssValue ParseSubstitution(string function, ComponentValues values)
    {
        int position = 0;
        var first = values.ReadArgument(ref position);
        var fallback = position <= values.Length ? Parse(values.ReadArgument(ref position)) : null;
        if (function == "attr")
        {
            if (!CssAttrArgument.TryParse(CssAttrArgument.Unwrap(first), out var attr))
            {
                return new CssAttrReference(string.Empty, null, fallback);
            }
            var unit = attr.Type is { } type ? Cssom.CssomText.Verbatim([type]) : attr.Unit;
            return new CssAttrReference(attr.Name, unit, fallback) { Prefix = attr.Prefix };
        }

        string? name = null;
        int components = 0;
        for (int i = 0; i < first.Length; i++)
        {
            var item = first[i];
            if (item is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            components++;
            if (item is not CssTokenValue token)
            {
                continue;
            }

            if (token.Token.Type == CssTokenType.Ident)
            {
                name ??= token.Token.Value;
            }
        }

        name ??= string.Empty;
        return function == "var"
            ? new CssVarReference(name, fallback)
            : new CssEnvReference(name, fallback, Math.Max(components - 1, 0));
    }
}
