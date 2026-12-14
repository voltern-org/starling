// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Text;
using Starling.Css.Geometry;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.TypedOm;

/// <summary>
/// CSS Typed OM 1 "parse a CSSStyleValue" and § 5 reification of a value's
/// component values. Every recursion here follows block nesting, which
/// <see cref="CssValueSource.Components"/> bounds.
/// </summary>
internal static class CssStyleValueParser
{
    private static readonly FrozenSet<string> ColorProperties = FrozenSet.ToFrozenSet(
    [
        "accent-color", "background-color", "border-block-end-color", "border-block-start-color",
        "border-bottom-color", "border-inline-end-color", "border-inline-start-color", "border-left-color",
        "border-right-color", "border-top-color", "caret-color", "color", "column-rule-color", "fill",
        "flood-color", "lighting-color", "outline-color", "stop-color", "stroke", "text-decoration-color",
        "text-emphasis-color",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> ImageProperties = FrozenSet.ToFrozenSet(
    [
        "background-image", "border-image-source", "list-style-image", "mask-image", "-webkit-mask-image",
    ], StringComparer.Ordinal);

    /// <summary>Throws <see cref="CssTypeError"/> when the property is unknown or the text is not a valid value for it.</summary>
    public static IReadOnlyList<CssStyleValue> Parse(string property, string cssText, bool multiple)
    {
        string name = CssValueSource.Property(property);
        var values = CssValueSource.Components(cssText);
        if (values is null || !CssValueSource.IsValid(name, values))
        {
            throw new CssTypeError($"'{cssText}' is not a valid value for '{name}'.");
        }

        var iterations = CssValueSource.Iterations(name, values);
        if (!multiple)
        {
            return [Reify(name, iterations[0])];
        }

        return [.. iterations.Select(iteration => Reify(name, iteration))];
    }

    /// <summary><c>CSSNumericValue.parse()</c>: one numeric component value.</summary>
    public static CssNumericValue ParseNumeric(string cssText)
    {
        var values = CssValueSource.Components(cssText);
        if (values is not [var value] || Numeric(value) is not { } numeric)
        {
            throw TypedOmErrors.Syntax($"'{cssText}' is not a single numeric value.");
        }

        return numeric;
    }

    /// <summary>Reifies one iteration of a value of <paramref name="property"/>.</summary>
    public static CssStyleValue Reify(string property, List<CssComponentValue> values)
    {
        if (CssValueSource.IsCustom(property) || CssValueSource.ContainsVar(values))
        {
            return ReifyComponents(values);
        }

        string text = CssValueSource.Serialize(values);
        if (CssValueSource.IsShorthand(property))
        {
            return new CssPropertyStyleValue(property, text);
        }

        var items = values.Where(v => !CssValueSource.IsWhitespace(v)).ToList();
        if (property == "transform" && items.Count > 0 && items.All(v => v is CssFunction) && Transform(items) is { } transform)
        {
            return transform;
        }

        if (items.Count == 1)
        {
            switch (items[0])
            {
                case CssTokenValue { Token: { Type: CssTokenType.Ident } token }:
                    // CSS Typed OM 1 § 5.1: a color keyword other than currentcolor is a color, not a keyword.
                    bool color = ColorProperties.Contains(property) && !token.Value.Equals("currentcolor", StringComparison.OrdinalIgnoreCase)
                        && !IsCssWideKeyword(token.Value);
                    return color ? new CssPropertyStyleValue(property, text) : new CssKeywordValue(token.Value);
                case CssTokenValue or CssFunction when Numeric(items[0]) is { } numeric:
                    return numeric;
                case CssTokenValue { Token.Type: CssTokenType.Url } when ImageProperties.Contains(property):
                    return new CssImageValue(text);
                case CssFunction function when ImageProperties.Contains(property) && IsImageFunction(function.Name):
                    return new CssImageValue(text);
            }
        }

        return new CssPropertyStyleValue(property, text);
    }

    private static bool IsCssWideKeyword(string keyword) =>
        keyword.ToLowerInvariant() is "initial" or "inherit" or "unset" or "revert" or "revert-layer";

    private static bool IsImageFunction(string name) =>
        name.ToLowerInvariant() is "url" or "image" or "image-set" or "-webkit-image-set" or "cross-fade" or "element"
            or "linear-gradient" or "radial-gradient" or "conic-gradient"
            or "repeating-linear-gradient" or "repeating-radial-gradient" or "repeating-conic-gradient";

    /// <summary>"Reify a list of component values".</summary>
    public static CssUnparsedValue ReifyComponents(IReadOnlyList<CssComponentValue> values)
    {
        var segments = new List<CssUnparsedSegment>();
        var text = new StringBuilder();
        Flatten(values, segments, text);
        Flush(segments, text);
        return new CssUnparsedValue(segments);
    }

    private static void Flatten(IReadOnlyList<CssComponentValue> values, List<CssUnparsedSegment> segments, StringBuilder text)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case CssFunction function when function.Name.Equals("var", StringComparison.OrdinalIgnoreCase) && Variable(function) is { } reference:
                    Flush(segments, text);
                    segments.Add(new CssUnparsedSegment.Variable(reference));
                    break;
                case CssFunction function:
                    text.Append(Selectors.SelectorSerializer.SerializeIdent(function.Name)).Append('(');
                    Flatten(function.Values, segments, text);
                    text.Append(')');
                    break;
                case CssSimpleBlock block:
                    var (open, close) = block.StartToken switch
                    {
                        CssTokenType.LeftSquare => ('[', ']'),
                        CssTokenType.LeftBrace => ('{', '}'),
                        _ => ('(', ')'),
                    };
                    text.Append(open);
                    Flatten(block.Values, segments, text);
                    text.Append(close);
                    break;
                default:
                    CssValueSource.Append(text, value);
                    break;
            }
        }
    }

    private static void Flush(List<CssUnparsedSegment> segments, StringBuilder text)
    {
        if (text.Length > 0)
        {
            segments.Add(new CssUnparsedSegment.Text(text.ToString()));
            text.Clear();
        }
    }

    // "Reify a var() reference"; null when the function is not a valid var().
    private static CssVariableReferenceValue? Variable(CssFunction function)
    {
        int i = 0;
        var args = function.Values;
        while (i < args.Count && CssValueSource.IsWhitespace(args[i]))
        {
            i++;
        }

        if (i >= args.Count || args[i] is not CssTokenValue { Token: { Type: CssTokenType.Ident } name } || !CssValueSource.IsCustom(name.Value))
        {
            return null;
        }

        i++;
        while (i < args.Count && CssValueSource.IsWhitespace(args[i]))
        {
            i++;
        }

        if (i == args.Count)
        {
            return new CssVariableReferenceValue(name.Value, null);
        }

        if (!CssValueSource.IsComma(args[i]))
        {
            return null;
        }

        return new CssVariableReferenceValue(name.Value, ReifyComponents([.. args.Skip(i + 1)]));
    }

    /// <summary>"Reify a numeric value", or null when the value is not numeric.</summary>
    public static CssNumericValue? Numeric(CssComponentValue value)
    {
        try
        {
            return value switch
            {
                CssTokenValue { Token: var token } => Leaf(token),
                CssFunction function => MathFunction(function, insideCalc: false),
                _ => null,
            };
        }
        catch (CssTypeError)
        {
            return null;
        }
    }

    private static CssUnitValue? Leaf(CssToken token) => token.Type switch
    {
        CssTokenType.Number => new CssUnitValue(token.Number, CssUnits.Number),
        CssTokenType.Percentage => new CssUnitValue(token.Number, CssUnits.Percent),
        CssTokenType.Dimension when CssUnits.TryGet(token.Unit, out var unit) => new CssUnitValue(token.Number, unit.Name),
        _ => null,
    };

    // "Reify a math expression": a calc() argument with one value and no operator
    // is a one-term sum; operators build N-ary sums and products.
    private static CssNumericValue? MathFunction(CssFunction function, bool insideCalc)
    {
        string name = function.Name.ToLowerInvariant();
        switch (name)
        {
            case "calc":
                {
                    var expression = Sum(function.Values);
                    return expression is null or CssMathSum or CssMathProduct || insideCalc ? expression : new CssMathSum([expression]);
                }

            case "min" or "max":
                {
                    var args = new List<CssNumericValue>();
                    foreach (var arg in Arguments(function.Values))
                    {
                        if (Sum(arg) is not { } value)
                        {
                            return null;
                        }

                        args.Add(value);
                    }

                    return args.Count == 0 ? null : name == "min" ? new CssMathMin(args) : new CssMathMax(args);
                }

            case "clamp":
                {
                    var args = Arguments(function.Values);
                    if (args.Count != 3 || Sum(args[0]) is not { } lower || Sum(args[1]) is not { } center || Sum(args[2]) is not { } upper)
                    {
                        return null;
                    }

                    return new CssMathClamp(lower, center, upper);
                }

            default:
                return null;
        }
    }

    private static List<List<CssComponentValue>> Arguments(IReadOnlyList<CssComponentValue> values)
    {
        var result = new List<List<CssComponentValue>> { new() };
        foreach (var value in values)
        {
            if (CssValueSource.IsComma(value))
            {
                result.Add([]);
            }
            else
            {
                result[^1].Add(value);
            }
        }

        return result;
    }

    // <calc-sum> = <calc-product> [ [ '+' | '-' ] <calc-product> ]*
    private static CssNumericValue? Sum(IReadOnlyList<CssComponentValue> values)
    {
        var terms = new List<CssNumericValue>();
        var current = new List<CssComponentValue>();
        bool negate = false;
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '+' or '-' } op })
            {
                if (Product(current) is not { } term)
                {
                    return null;
                }

                terms.Add(negate ? new CssMathNegate(term) : term);
                negate = op.Delimiter == '-';
                current = [];
            }
            else
            {
                current.Add(value);
            }
        }

        if (Product(current) is not { } last)
        {
            return null;
        }

        terms.Add(negate ? new CssMathNegate(last) : last);
        return terms.Count == 1 ? terms[0] : new CssMathSum(terms);
    }

    // <calc-product> = <calc-value> [ [ '*' | '/' ] <calc-value> ]*
    private static CssNumericValue? Product(List<CssComponentValue> values)
    {
        var factors = new List<CssNumericValue>();
        var current = new List<CssComponentValue>();
        bool invert = false;
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '*' or '/' } op })
            {
                if (Value(current) is not { } factor)
                {
                    return null;
                }

                factors.Add(invert ? new CssMathInvert(factor) : factor);
                invert = op.Delimiter == '/';
                current = [];
            }
            else
            {
                current.Add(value);
            }
        }

        if (Value(current) is not { } last)
        {
            return null;
        }

        factors.Add(invert ? new CssMathInvert(last) : last);
        return factors.Count == 1 ? factors[0] : new CssMathProduct(factors);
    }

    private static CssNumericValue? Value(List<CssComponentValue> values)
    {
        var items = values.Where(v => !CssValueSource.IsWhitespace(v)).ToList();
        if (items.Count != 1)
        {
            return null;
        }

        return items[0] switch
        {
            CssTokenValue { Token: { Type: CssTokenType.Ident } token } => Constant(token.Value),
            CssTokenValue { Token: var token } => Leaf(token),
            CssSimpleBlock { StartToken: CssTokenType.LeftParen } block => Sum(block.Values),
            CssFunction function => MathFunction(function, insideCalc: true),
            _ => null,
        };
    }

    // CSS Values 4 § 10.7.1 numeric constants.
    private static CssUnitValue? Constant(string name) => name.ToLowerInvariant() switch
    {
        "e" => new CssUnitValue(Math.E, CssUnits.Number),
        "pi" => new CssUnitValue(Math.PI, CssUnits.Number),
        "infinity" => new CssUnitValue(double.PositiveInfinity, CssUnits.Number),
        "-infinity" => new CssUnitValue(double.NegativeInfinity, CssUnits.Number),
        "nan" => new CssUnitValue(double.NaN, CssUnits.Number),
        _ => null,
    };

    /// <summary>"Reify a &lt;transform-list&gt;", or null when the list is not a valid transform list.</summary>
    private static CssTransformValue? Transform(List<CssComponentValue> functions)
    {
        if (!TransformParser.TryParseList(CssValueParser.Parse(functions), out var list))
        {
            return null;
        }

        var components = new List<CssTransformComponent>(list.Functions.Count);
        foreach (var function in list.Functions)
        {
            components.Add(Component(function));
        }

        return new CssTransformValue(components);
    }

    private static CssTransformComponent Component(TransformFunction function)
    {
        static CssUnitValue N(double value) => new(value, CssUnits.Number);
        static CssUnitValue Angle(CssAngle angle) => new(angle.Value, angle.Unit switch
        {
            CssAngleUnit.Gradians => "grad",
            CssAngleUnit.Radians => "rad",
            CssAngleUnit.Turns => "turn",
            _ => "deg",
        });
        return function switch
        {
            TransformFunction.Translate t => new CssTranslate(Length(t.X), Length(t.Y), null),
            TransformFunction.Translate3D t => new CssTranslate(Length(t.X), Length(t.Y), Length(new LengthPercentage.Fixed(t.Z))),
            TransformFunction.Scale s => new CssScale(N(s.X), N(s.Y), null),
            TransformFunction.Scale3D s => new CssScale(N(s.X), N(s.Y), N(s.Z)),
            TransformFunction.Rotate r => new CssRotate(Angle(r.Angle)),
            TransformFunction.Rotate3D r => new CssRotate(N(r.X), N(r.Y), N(r.Z), Angle(r.Angle)),
            TransformFunction.Skew k => new CssSkew(Angle(k.X), Angle(k.Y)),
            TransformFunction.SkewX k => new CssSkewX(Angle(k.Angle)),
            TransformFunction.SkewY k => new CssSkewY(Angle(k.Angle)),
            TransformFunction.Perspective { Depth: { } depth } => new CssPerspective(new CssPerspectiveLength.Length(Length(new LengthPercentage.Fixed(depth)))),
            TransformFunction.Perspective => new CssPerspective(new CssPerspectiveLength.Keyword(new CssKeywordValue("none"))),
            TransformFunction.Matrix m => Matrix(TransformMatrix.FromAffine(m.Value), is2D: true),
            TransformFunction.Matrix3D m => Matrix(m.Value, is2D: false),
            _ => Matrix(function.ToMatrix(TransformContext.Empty), function.Is2D),
        };
    }

    private static CssNumericValue Length(LengthPercentage value) => value switch
    {
        LengthPercentage.Fixed { Length: var length } => new CssUnitValue(length.Value, length.Unit.ToCssText()),
        LengthPercentage.Percent { Value: var percent } => new CssUnitValue(percent, "percent"),
        LengthPercentage.Mixed { Calc: var calc } => ParseNumeric(calc.ToString()),
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private static CssMatrixComponent Matrix(TransformMatrix matrix, bool is2D)
        => new(new DomMatrix(AbstractMatrix.CreateExact(matrix.ToArray(), is2D)), is2D);
}
