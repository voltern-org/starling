using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

/// <summary>
/// Parser + evaluator for CSS Values 4 §10 math functions:
/// <c>calc()</c>, <c>min()</c>, <c>max()</c>, <c>clamp()</c>, <c>round()</c>,
/// <c>mod()</c>, <c>rem()</c>, trig (<c>sin/cos/tan/asin/acos/atan/atan2</c>),
/// exponential (<c>pow/sqrt/hypot/log/exp</c>), and sign-related
/// (<c>abs/sign</c>).
/// </summary>
/// <remarks>
/// Strategy: build a symbolic <see cref="CalcNode"/> tree, then attempt a
/// best-effort reduction. If every leaf is a <see cref="CalcNumber"/> or
/// uses an absolute length unit, we collapse to a single literal at parse
/// time. Anything involving font-relative, viewport, container or
/// percentage units is preserved as a tree to be resolved at used-value time
/// by the style engine.
/// </remarks>
public static partial class CalcEvaluator
{
    /// <summary>Parse a calc()/min()/max()/etc. function call into a CssValue.
    /// Returns a literal <see cref="CssLength"/>/<see cref="CssNumber"/>/etc.
    /// when fully reducible, otherwise a <see cref="CssCalc"/> wrapping the tree.</summary>
    public static CssValue ParseFunction(string name, IReadOnlyList<CssComponentValue> values)
    {
        var node = ParseFunctionNode(name, values);
        return FromReducedNode(node);
    }

    public static CalcNode ParseFunctionNode(string name, IReadOnlyList<CssComponentValue> values)
        => ParseFunctionNode(name, values, MathScope.Normal);

    internal static NumericType FunctionType(CssFunction function, bool lengthPercentage)
        => ParseFunctionNode(function.Name, function.Values, new MathScope(false, null, !lengthPercentage)).Type;

    internal static CalcNode ParseColorChannel(CssFunction function, string channels)
        => ParseFunctionNode(function.Name, function.Values, new MathScope(false, channels));

    private readonly record struct MathScope(bool AllowsSize, string? ColorChannels, bool NoLengthBasis = false)
    {
        public static MathScope Normal => default;
        public static MathScope SizeBasis => default;
        public static MathScope SizeCalculation => new(true, null);
    }

    internal static CssCalcSize ParseSize(ComponentValues input)
    {
        if (input.ArgumentCount() != 2)
        {
            throw new FormatException("calc-size() requires a basis and a calculation.");
        }

        var position = 0;
        var first = input.ReadArgument(ref position);
        var stream = new Stream(first, MathScope.SizeBasis);
        var basis = stream.Read() switch
        {
            CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } } when stream.Peek() is null
                => new CssKeyword(keyword.ToLowerInvariant()),
            CssFunction nested when nested.Name.Equals("calc-size", StringComparison.OrdinalIgnoreCase) && stream.Peek() is null
                => ParseSize(new ComponentValues(nested.Values)),
            _ => ParseSizeSum(first, MathScope.SizeBasis),
        };
        var scope = basis is CssKeyword { Name: "any" } ? MathScope.SizeBasis : MathScope.SizeCalculation;
        return new CssCalcSize(basis, ParseSizeSum(input.ReadArgument(ref position), scope));
    }

    private static CssValue ParseSizeSum(ComponentValues input, MathScope scope)
    {
        var node = ParseExpression(input, scope);
        if (node.Type is not (NumericType.Length or NumericType.Percentage or NumericType.LengthPercentage))
        {
            throw new FormatException("Expected a length-percentage in calc-size().");
        }

        return FromReducedNode(node);
    }

    private static CalcNode ParseFunctionNode(string name, IReadOnlyList<CssComponentValue> values, MathScope scope)
    {
        var lower = name.ToLowerInvariant();
        var input = new ComponentValues(values);
        if (lower == "random")
        {
            return ParseRandom(input, scope);
        }
        if (lower == "calc-mix")
        {
            return ParseMix(input, scope);
        }
        if (lower is "sibling-index" or "sibling-count")
        {
            for (var i = 0; i < input.Length; i++)
            {
                if (input[i] is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
                {
                    throw new FormatException($"{lower}() takes no arguments.");
                }
            }
            return new CalcFunction(lower, [], NumericType.Number);
        }

        int position = 0;
        string strategy = "nearest";
        if (lower == "round")
        {
            int next = 0;
            var first = new Stream(input.ReadArgument(ref next), scope);
            if (first.Read() is CssTokenValue { Token.Type: CssTokenType.Ident } token
                && token.Token.Value.ToLowerInvariant() is "nearest" or "up" or "down" or "to-zero")
            {
                if (first.Peek() is not null)
                {
                    throw new FormatException("Unexpected token after the rounding strategy.");
                }
                strategy = token.Token.Value.ToLowerInvariant();
                position = next;
            }
        }

        if (lower == "progress")
        {
            while (position < input.Length && input[position] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                position++;
            }
            if (position < input.Length && input[position] is CssTokenValue { Token.Type: CssTokenType.Ident } keyword
                && keyword.Token.Value.Equals("no-clamp", StringComparison.OrdinalIgnoreCase))
            {
                lower = "progress-no-clamp";
                position++;
            }
        }

        int count = input.ArgumentCount(position);
        if (lower == "calc")
        {
            if (count != 1)
            {
                throw new FormatException("calc() requires one expression.");
            }
            return ParseExpression(input, scope);
        }

        var args = new CalcNode[count];
        for (int i = 0; i < args.Length; i++)
        {
            args[i] = ParseExpression(input.ReadArgument(ref position), scope);
        }

        return lower switch
        {
            "min" or "max" => MinMax(lower, args),
            "clamp" => ClampNode(args),
            "round" => RoundNode(strategy, args),
            "mod" or "rem" => ModRem(lower, args),
            "abs" or "sign" => UnaryFunc(lower, args),
            "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2"
                or "sqrt" or "exp" or "log" or "pow" or "hypot"
                or "progress" or "progress-no-clamp" => MathFunc(lower, args, scope),
            _ => new CalcFunction(lower, args, args.Length > 0 ? args[0].Type : NumericType.Unknown),
        };
    }

    /// <summary>Convert a calc tree into the most specific CssValue we can.</summary>
    public static CssValue ToCssValue(CalcNode node) => FromReducedNode(Reduce(node));

    private static CssValue FromReducedNode(CalcNode reduced)
    {
        return reduced switch
        {
            CalcNumber n => new CssNumber(n.Value),
            CalcLength l => new CssLength(l.Value, l.Unit),
            CalcPercentage p => new CssPercentage(p.Value),
            CalcAngle a => new CssAngle(a.Value, a.Unit),
            CalcTime t => new CssTime(t.Value, t.Unit),
            CalcFrequency f => new CssFrequency(f.Value, f.Unit),
            CalcResolution r => new CssResolution(r.Value, r.Unit),
            CalcAnchor query => query.Query,
            _ => new CssCalc(reduced),
        };
    }

    private static NumericType ComparableType(ReadOnlySpan<CalcNode> args)
    {
        if (args.IsEmpty)
        {
            throw new FormatException("Expected a calculation.");
        }
        var type = args[0].Type;
        for (int i = 1; i < args.Length; i++)
        {
            type = ConsistentType(type, args[i].Type);
        }
        if (type == NumericType.Unknown)
        {
            throw new FormatException("Expected calculations with compatible types.");
        }
        return type;
    }

    private static CalcNode MinMax(string name, CalcNode[] args)
    {
        var type = ComparableType(args);
        if (!CanFold(args))
        {
            return new CalcFunction(name, args, type);
        }

        var result = GetAbsoluteValue(args[0]);
        for (int i = 1; i < args.Length; i++)
        {
            var next = GetAbsoluteValue(args[i]);
            result = name == "min" ? Math.Min(result, next) : Math.Max(result, next);
        }
        return CanonicalLiteral(result, type);
    }

    private static CalcNode ClampNode(CalcNode[] args)
    {
        if (args.Length != 3)
        {
            throw new FormatException("clamp() requires 3 arguments");
        }
        var type = ComparableType(args);
        if (!CanFold(args))
        {
            return new CalcFunction("clamp", args, type);
        }

        var lo = GetAbsoluteValue(args[0]);
        var value = GetAbsoluteValue(args[1]);
        var hi = GetAbsoluteValue(args[2]);
        return CanonicalLiteral(Math.Max(lo, Math.Min(value, hi)), type);
    }

    private static CalcNode RoundNode(string strategy, CalcNode[] args)
    {
        if (args is [{ Type: NumericType.Number } value])
        {
            args = [value, new CalcNumber(1)];
        }
        if (args.Length != 2)
        {
            throw new FormatException("round() requires a value and a compatible interval.");
        }

        var type = ComparableType(args);
        return CanFold(args)
            ? CanonicalLiteral(Round(GetAbsoluteValue(args[0]), GetAbsoluteValue(args[1]), strategy), type)
            : new CalcFunction("round-" + strategy, args, type);
    }

    private static CalcNode ModRem(string name, CalcNode[] args)
    {
        if (args.Length != 2)
        {
            throw new FormatException(name + "() requires 2 arguments");
        }

        var type = ComparableType(args);
        return CanFold(args)
            ? CanonicalLiteral(Remainder(GetAbsoluteValue(args[0]), GetAbsoluteValue(args[1]), name == "mod"), type)
            : new CalcFunction(name, args, type);
    }

    private static CalcNode UnaryFunc(string name, CalcNode[] args)
    {
        if (args.Length != 1)
        {
            throw new FormatException(name + "() requires 1 argument");
        }

        if (args[0] is CalcNumber n)
        {
            return name switch
            {
                "abs" => new CalcNumber(Math.Abs(n.Value)),
                "sign" => new CalcNumber(Sign(n.Value)),
                _ => new CalcFunction(name, args, args[0].Type),
            };
        }
        if (IsAbsoluteLiteral(args[0]))
        {
            var v = GetAbsoluteValue(args[0]);
            return name == "abs" ? CanonicalLiteral(Math.Abs(v), args[0].Type) : new CalcNumber(Sign(v));
        }
        return new CalcFunction(name, args, name == "sign" ? NumericType.Number : args[0].Type);
    }

    // CSS sign() preserves signed zeros and NaN.
    internal static double Sign(double value) => value > 0 ? 1 : value < 0 ? -1 : value;

    // ----------- Expression parsing -----------

    /// <summary>Parse a single expression (additive chain) from a component value list.</summary>
    public static CalcNode ParseExpression(IReadOnlyList<CssComponentValue> values) => ParseExpression(new ComponentValues(values), MathScope.Normal);

    private static CalcNode ParseExpression(ComponentValues values, MathScope scope)
    {
        var stream = new Stream(values, scope);
        var result = ParseAdditive(ref stream);
        if (stream.Peek() is not null)
        {
            throw new FormatException("Unexpected token in math expression.");
        }

        // Fold each operation as we read it. Only a symbolic calculation
        // survives this pass and reaches the recursive style consumers.
        CheckExpressionDepth(result);
        return result;
    }

    private static void CheckExpressionDepth(CalcNode result)
    {
        if (result is CalcBinary)
        {
            CheckDepth(result, CssParser.MaxNestingDepth);
        }

        static void CheckDepth(CalcNode node, int remaining)
        {
            if (remaining < 0)
            {
                throw new FormatException("The calculation is nested too deeply.");
            }
            switch (node)
            {
                case CalcBinary binary:
                    CheckDepth(binary.Left, remaining - 1);
                    CheckDepth(binary.Right, remaining - 1);
                    break;
                case CalcFunction function:
                    for (var i = 0; i < function.Arguments.Count; i++)
                    {
                        CheckDepth(function.Arguments[i], remaining - 1);
                    }
                    break;
            }
        }
    }

    private ref struct Stream(ComponentValues items, MathScope scope)
    {
        public readonly MathScope Scope = scope;
        private readonly ComponentValues _items = items;
        private int _pos;

        public CssComponentValue? Peek()
        {
            while (_pos < _items.Length && _items[_pos] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                _pos++;
            }

            return _pos < _items.Length ? _items[_pos] : null;
        }

        public CssComponentValue? Read()
        {
            var item = Peek();
            if (item is not null)
            {
                _pos++;
            }

            return item;
        }
    }

    private static CalcNode ParseAdditive(ref Stream s)
    {
        var left = ParseMultiplicative(ref s);
        while (true)
        {
            var peek = s.Peek();
            if (peek is not CssTokenValue tv)
            {
                break;
            }

            if (tv.Token.Type != CssTokenType.Delim || (tv.Token.Delimiter != '+' && tv.Token.Delimiter != '-'))
            {
                break;
            }
            // Spec requires whitespace around + / - in calc.
            s.Read();
            var right = ParseMultiplicative(ref s);
            var op = tv.Token.Delimiter == '+' ? CalcOperator.Add : CalcOperator.Subtract;
            var resultType = ConsistentType(left.Type, right.Type);
            if (resultType == NumericType.Unknown)
            {
                throw new FormatException("Incompatible terms in a calculation.");
            }

            left = ReduceBinary(op, left, right, resultType);
        }
        return left;
    }

    private static CalcNode ParseMultiplicative(ref Stream s)
    {
        var left = ParsePrimary(ref s);
        while (true)
        {
            var peek = s.Peek();
            if (peek is not CssTokenValue tv)
            {
                break;
            }

            if (tv.Token.Type != CssTokenType.Delim || (tv.Token.Delimiter != '*' && tv.Token.Delimiter != '/'))
            {
                break;
            }

            s.Read();
            var right = ParsePrimary(ref s);
            var op = tv.Token.Delimiter == '*' ? CalcOperator.Multiply : CalcOperator.Divide;
            var resultType = CombineMultiplicativeType(left.Type, right.Type, op);
            left = ReduceBinary(op, left, right, resultType);
        }
        return left;
    }

    // A sign belongs to its number token. CSS math has no free unary
    // +/- operator, including before another function or a parenthesis.
    private static CalcNode ParsePrimary(ref Stream s)
    {
        var item = s.Read();
        return item switch
        {
            CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } when ident.Equals("size", StringComparison.OrdinalIgnoreCase)
                => s.Scope.AllowsSize ? new CalcSizeReference() : throw new FormatException("Unexpected size keyword."),
            CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var channel } }
                when s.Scope.ColorChannels is { } names && CalcColorChannel.Get(channel, names) is { } reference
                => reference,
            CssTokenValue tv => TokenToNode(tv.Token),
            CssFunction f when AnchorQueries.IsQuery(f.Name) => new CalcAnchor(AnchorQueries.Parse(f)),
            CssFunction f when !CssValueParser.IsMathFunction(f.Name.ToLowerInvariant())
                => throw new FormatException("Invalid function in math expression."),
            CssFunction f => ParseFunctionNode(f.Name, f.Values, s.Scope),
            CssSimpleBlock b when b.StartToken == CssTokenType.LeftParen
                => ParseExpression(new ComponentValues(b.Values), s.Scope),
            _ => throw new FormatException("Missing term in math expression."),
        };
    }

    private static CalcNode TokenToNode(CssToken token)
        => token.Type switch
        {
            CssTokenType.Number => new CalcNumber(token.Number),
            CssTokenType.Percentage => new CalcPercentage(token.Number),
            CssTokenType.Dimension => DimensionToNode(token.Number, token.Unit),
            CssTokenType.Ident => IdentToNode(token.Value),
            _ => throw new FormatException("Expected a number, dimension, or percentage."),
        };

    private static CalcNumber IdentToNode(string ident)
        => ident.ToLowerInvariant() switch
        {
            "pi" => new CalcNumber(Math.PI),
            "e" => new CalcNumber(Math.E),
            "infinity" => new CalcNumber(double.PositiveInfinity),
            "-infinity" => new CalcNumber(double.NegativeInfinity),
            "nan" => new CalcNumber(double.NaN),
            _ => throw new FormatException("Invalid keyword in math expression."),
        };

    private static CalcNode DimensionToNode(double value, string unit)
    {
        if (CssLengthUnitExtensions.TryParse(unit, out var lengthUnit))
        {
            return new CalcLength(value, lengthUnit);
        }

        return unit.ToLowerInvariant() switch
        {
            "deg" => new CalcAngle(value, CssAngleUnit.Degrees),
            "grad" => new CalcAngle(value, CssAngleUnit.Gradians),
            "rad" => new CalcAngle(value, CssAngleUnit.Radians),
            "turn" => new CalcAngle(value, CssAngleUnit.Turns),
            "s" => new CalcTime(value, CssTimeUnit.Seconds),
            "ms" => new CalcTime(value, CssTimeUnit.Milliseconds),
            "hz" => new CalcFrequency(value, CssFrequencyUnit.Hertz),
            "khz" => new CalcFrequency(value, CssFrequencyUnit.Kilohertz),
            "dpi" => new CalcResolution(value, CssResolutionUnit.Dpi),
            "dpcm" => new CalcResolution(value, CssResolutionUnit.Dpcm),
            "dppx" or "x" => new CalcResolution(value, CssResolutionUnit.Dppx),
            _ => throw new FormatException("Invalid unit in math expression."),
        };
    }

    // ----------- Reduction -----------

    /// <summary>Best-effort constant folding of the tree.</summary>
    public static CalcNode Reduce(CalcNode node)
        => node switch
        {
            CalcNegate(var op) => ReduceNegate(Reduce(op)),
            CalcBinary b => ReduceBinary(b.Op, Reduce(b.Left), Reduce(b.Right), b.ResultType),
            _ => node,
        };

    private static CalcNode ReduceNegate(CalcNode op)
        => op switch
        {
            CalcNumber n => new CalcNumber(-n.Value),
            CalcLength l => new CalcLength(-l.Value, l.Unit),
            CalcPercentage p => new CalcPercentage(-p.Value),
            CalcAngle a => new CalcAngle(-a.Value, a.Unit),
            CalcTime t => new CalcTime(-t.Value, t.Unit),
            CalcFrequency f => new CalcFrequency(-f.Value, f.Unit),
            CalcResolution r => new CalcResolution(-r.Value, r.Unit),
            CalcNegate n => n.Operand,
            _ => new CalcNegate(op),
        };

    private static CalcNode ReduceBinary(CalcOperator op, CalcNode left, CalcNode right, NumericType resultType)
    {
        // number op number
        if (left is CalcNumber ln && right is CalcNumber rn)
        {
            return op switch
            {
                CalcOperator.Add => new CalcNumber(ln.Value + rn.Value),
                CalcOperator.Subtract => new CalcNumber(ln.Value - rn.Value),
                CalcOperator.Multiply => new CalcNumber(ln.Value * rn.Value),
                CalcOperator.Divide => new CalcNumber(ln.Value / rn.Value),
                _ => new CalcBinary(op, left, right, resultType),
            };
        }

        // multiplication / division of any-typed by number → preserves type & unit.
        if (op is CalcOperator.Multiply or CalcOperator.Divide)
        {
            if (right is CalcNumber n2)
            {
                return ScaleNode(left, op == CalcOperator.Multiply ? n2.Value : 1.0 / n2.Value);
            }

            if (op == CalcOperator.Divide && left.Type == right.Type && IsAbsoluteLiteral(left) && IsAbsoluteLiteral(right))
            {
                return new CalcNumber(GetAbsoluteValue(left) / GetAbsoluteValue(right));
            }

            if (left is CalcNumber n1 && op == CalcOperator.Multiply)
            {
                return ScaleNode(right, n1.Value);
            }
        }

        // length + length (absolute units): fold to px-equivalent in the larger unit if both absolute.
        if (op is CalcOperator.Add or CalcOperator.Subtract
            && left is CalcLength lL && right is CalcLength rL
            && lL.Unit.IsAbsolute() && rL.Unit.IsAbsolute())
        {
            var sum = lL.Unit.AbsoluteToPx(lL.Value) +
                      (op == CalcOperator.Add ? 1 : -1) * rL.Unit.AbsoluteToPx(rL.Value);
            return new CalcLength(sum, CssLengthUnit.Px);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract
            && left is CalcLength lL2 && right is CalcLength rL2 && lL2.Unit == rL2.Unit)
        {
            var sum = op == CalcOperator.Add ? lL2.Value + rL2.Value : lL2.Value - rL2.Value;
            return new CalcLength(sum, lL2.Unit);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract
            && left is CalcPercentage lP && right is CalcPercentage rP)
        {
            var sum = op == CalcOperator.Add ? lP.Value + rP.Value : lP.Value - rP.Value;
            return new CalcPercentage(sum);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract
            && left is CalcAngle lA && right is CalcAngle rA)
        {
            var a = lA.InDegrees() + (op == CalcOperator.Add ? 1 : -1) * rA.InDegrees();
            return new CalcAngle(a, CssAngleUnit.Degrees);
        }
        // time + time: preserve the unit when both match, else fold to seconds.
        if (op is CalcOperator.Add or CalcOperator.Subtract
            && left is CalcTime lT && right is CalcTime rT)
        {
            return AddTimes(op, lT, rT);
        }
        // frequency + frequency: preserve the unit when both match, else fold to hertz.
        if (op is CalcOperator.Add or CalcOperator.Subtract
            && left is CalcFrequency lF && right is CalcFrequency rF)
        {
            if (lF.Unit == rF.Unit)
            {
                return new CalcFrequency(op == CalcOperator.Add ? lF.Value + rF.Value : lF.Value - rF.Value, lF.Unit);
            }

            var f = lF.InHertz() + (op == CalcOperator.Add ? 1 : -1) * rF.InHertz();
            return new CalcFrequency(f, CssFrequencyUnit.Hertz);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract && left is CalcResolution lR && right is CalcResolution rR)
        {
            return AddResolutions(op, lR, rR);
        }

        return new CalcBinary(op, left, right, resultType);
    }

    internal static CalcTime AddTimes(CalcOperator op, CalcTime left, CalcTime right)
        => left.Unit == right.Unit
            ? new CalcTime(op == CalcOperator.Add ? left.Value + right.Value : left.Value - right.Value, left.Unit)
            : new CalcTime(left.InSeconds() + (op == CalcOperator.Add ? right.InSeconds() : -right.InSeconds()), CssTimeUnit.Seconds);

    internal static CalcResolution AddResolutions(CalcOperator op, CalcResolution left, CalcResolution right)
        => new(left.InDppx() + (op == CalcOperator.Add ? right.InDppx() : -right.InDppx()), CssResolutionUnit.Dppx);

    private static CalcNode ScaleNode(CalcNode n, double s)
        => n switch
        {
            CalcNumber x => new CalcNumber(x.Value * s),
            CalcLength x => new CalcLength(x.Value * s, x.Unit),
            CalcPercentage x => new CalcPercentage(x.Value * s),
            CalcAngle x => new CalcAngle(x.Value * s, x.Unit),
            CalcTime x => new CalcTime(x.Value * s, x.Unit),
            CalcFrequency x => new CalcFrequency(x.Value * s, x.Unit),
            CalcResolution x => new CalcResolution(x.Value * s, x.Unit),
            CalcBinary { Op: CalcOperator.Multiply } product when IsLiteral(product.Left)
                => product with { Left = ScaleNode(product.Left, s) },
            CalcBinary { Op: CalcOperator.Multiply } product when IsLiteral(product.Right)
                => product with { Right = ScaleNode(product.Right, s) },
            _ => new CalcBinary(CalcOperator.Multiply, n, new CalcNumber(s), n.Type),
        };

    private static bool IsLiteral(CalcNode node)
        => node is CalcNumber or CalcLength or CalcPercentage or CalcAngle or CalcTime or CalcFrequency or CalcResolution;

    // ----------- Type system (Values 4 §10.2) -----------

    private static NumericType CombineMultiplicativeType(NumericType a, NumericType b, CalcOperator op)
    {
        if (op == CalcOperator.Multiply)
        {
            if (a == NumericType.Number)
            {
                return b;
            }

            if (b == NumericType.Number)
            {
                return a;
            }

            return NumericType.Unknown; // length*length etc. is a type error
        }
        // Divide:
        if (b == NumericType.Number)
        {
            return a;
        }

        if (a == b)
        {
            return NumericType.Number;
        }

        return NumericType.Unknown;
    }

    // ----------- Helpers -----------

    // A percentage has no basis at parse time, so it folds only with other
    // percentages, never with a length.
    private static bool CanFold(ReadOnlySpan<CalcNode> args)
    {
        bool percentages = args[0] is CalcPercentage;
        foreach (var arg in args)
        {
            if (!IsAbsoluteLiteral(arg) || (arg is CalcPercentage) != percentages)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAbsoluteLiteral(CalcNode n) => n switch
    {
        CalcNumber => true,
        CalcLength l => l.Unit.IsAbsolute(),
        CalcPercentage => true,
        CalcAngle => true,
        CalcTime => true,
        CalcFrequency => true,
        CalcResolution => true,
        _ => false,
    };

    internal static double GetAbsoluteValue(CalcNode n) => n switch
    {
        CalcNumber x => x.Value,
        CalcLength l => l.Unit.AbsoluteToPx(l.Value),
        CalcPercentage p => p.Value,
        CalcAngle a => a.InDegrees(),
        CalcTime t => t.Unit == CssTimeUnit.Seconds ? t.Value : t.Value / 1000.0,
        CalcFrequency f => f.Unit == CssFrequencyUnit.Hertz ? f.Value : f.Value * 1000.0,
        CalcResolution r => r.Unit switch
        {
            CssResolutionUnit.Dppx => r.Value,
            CssResolutionUnit.Dpi => r.Value / 96.0,
            CssResolutionUnit.Dpcm => r.Value * 2.54 / 96.0,
            _ => r.Value,
        },
        _ => 0,
    };


}

internal static class CalcAngleExtensions
{
    public static double InDegrees(this CalcAngle a) => a.Unit switch
    {
        CssAngleUnit.Degrees => a.Value,
        CssAngleUnit.Gradians => a.Value * 0.9,
        CssAngleUnit.Radians => a.Value * 180.0 / Math.PI,
        CssAngleUnit.Turns => a.Value * 360.0,
        _ => a.Value,
    };
}
