// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.PropertiesValues;

/// <summary>
/// A parsed <c>syntax</c> descriptor of a registered custom property (CSS
/// Properties and Values API 1 §5): the universal syntax <c>*</c>, or
/// alternatives that each name a data type or an ident, with an optional
/// <c>+</c> (space-separated) or <c>#</c> (comma-separated) multiplier.
/// </summary>
internal sealed class CustomPropertySyntax
{
    private static readonly FrozenDictionary<string, DataType> DataTypes = new Dictionary<string, DataType>(StringComparer.Ordinal)
    {
        ["length"] = DataType.Length,
        ["number"] = DataType.Number,
        ["percentage"] = DataType.Percentage,
        ["length-percentage"] = DataType.LengthPercentage,
        ["color"] = DataType.Color,
        ["image"] = DataType.Image,
        ["url"] = DataType.Url,
        ["integer"] = DataType.Integer,
        ["angle"] = DataType.Angle,
        ["time"] = DataType.Time,
        ["resolution"] = DataType.Resolution,
        ["transform-function"] = DataType.TransformFunction,
        ["custom-ident"] = DataType.CustomIdent,
        ["transform-list"] = DataType.TransformList,
        ["string"] = DataType.String,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> TransformFunctions = FrozenSet.ToFrozenSet(
    [
        "matrix", "matrix3d", "translate", "translatex", "translatey", "translatez", "translate3d",
        "scale", "scalex", "scaley", "scalez", "scale3d", "rotate", "rotatex", "rotatey", "rotatez",
        "rotate3d", "skew", "skewx", "skewy", "perspective",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> ImageFunctions = FrozenSet.ToFrozenSet(
    [
        "linear-gradient", "radial-gradient", "conic-gradient", "repeating-linear-gradient",
        "repeating-radial-gradient", "repeating-conic-gradient", "image", "image-set",
        "-webkit-image-set", "cross-fade", "element", "paint",
    ], StringComparer.Ordinal);

    private readonly Component[] _alternatives;

    private CustomPropertySyntax(Component[] alternatives)
    {
        _alternatives = alternatives;
        IncludesLength = alternatives.Any(static option => option is DataTypeComponent { IsLength: true });
    }

    internal bool IncludesLength { get; }

    /// <summary>The syntax <c>*</c>, which any token sequence matches.</summary>
    public static CustomPropertySyntax Universal { get; } = new([]);

    public bool IsUniversal => _alternatives.Length == 0;

    /// <summary>Parses a descriptor string. Returns false when it is not a valid
    /// syntax string (§5.4), which makes the registration invalid.</summary>
    public static bool TryParse(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CustomPropertySyntax? syntax)
    {
        syntax = null;
        var trimmed = text.AsSpan().Trim();
        if (trimmed is "*")
        {
            syntax = Universal;
            return true;
        }

        var alternatives = new List<Component>();
        foreach (var range in trimmed.Split('|'))
        {
            if (!TryParseComponent(trimmed[range].Trim(), out var component))
            {
                return false;
            }

            alternatives.Add(component);
        }

        syntax = new CustomPropertySyntax([.. alternatives]);
        return true;
    }

    private static bool TryParseComponent(ReadOnlySpan<char> text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Component? component)
    {
        component = null;
        var multiplier = Multiplier.None;
        if (text.EndsWith("+"))
        {
            multiplier = Multiplier.SpaceSeparated;
            text = text[..^1];
        }
        else if (text.EndsWith("#"))
        {
            multiplier = Multiplier.CommaSeparated;
            text = text[..^1];
        }

        if (text.Length > 2 && text[0] == '<' && text[^1] == '>')
        {
            // §5.1: <transform-list> is already a list and takes no multiplier.
            if (!DataTypes.TryGetValue(text[1..^1].ToString(), out var type)
                || (type == DataType.TransformList && multiplier != Multiplier.None))
            {
                return false;
            }

            component = new DataTypeComponent(type, multiplier);
            return true;
        }

        var ident = text.ToString();
        if (!IsIdent(ident) || IsReservedIdent(ident))
        {
            return false;
        }

        component = new IdentComponent(ident, multiplier);
        return true;
    }

    /// <summary>
    /// True when <paramref name="value"/>, with substitution functions already
    /// replaced, matches the syntax (§2.4).
    /// </summary>
    public bool Matches(IReadOnlyList<CssComponentValue> value)
    {
        if (IsUniversal)
        {
            return true;
        }

        foreach (var alternative in _alternatives)
        {
            if (alternative.Matches(value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The computed value of <paramref name="value"/>, which matches the syntax
    /// (§2.4): lengths absolute through <paramref name="context"/>, angles,
    /// times and resolutions in their canonical units, colors resolved, calc()
    /// simplified, URLs absolute against <paramref name="baseUrl"/>, and each
    /// list item computed. A value of the universal syntax computes to itself.
    /// </summary>
    public IReadOnlyList<CssComponentValue> Compute(
        IReadOnlyList<CssComponentValue> value, CssResolutionContext context, Starling.Url.Url? baseUrl)
    {
        foreach (var alternative in _alternatives)
        {
            if (alternative.Matches(value))
            {
                var text = alternative.Compute(value, context, baseUrl);
                var values = new CssParser(text).ParseComponentValueList();
                if (ArbitrarySubstitution.HasAttributeValue(value))
                {
                    var marked = new CssComponentValue[values.Count];
                    for (var i = 0; i < marked.Length; i++)
                    {
                        marked[i] = values[i] with { AttributeTainted = true };
                    }
                    return new SourcedComponentValues(marked, text);
                }
                return new SourcedComponentValues(values, text);
            }
        }

        return value;
    }

    /// <summary>
    /// The value <paramref name="progress"/> of the way from
    /// <paramref name="from"/> to <paramref name="to"/>, two computed values of
    /// this syntax (§2.6): each item interpolates by its data type when both
    /// match the same alternative with as many items. Null when the pair has no
    /// interpolation, which makes it discrete: the universal syntax, an ident,
    /// a <c>&lt;custom-ident&gt;</c>, <c>&lt;string&gt;</c>,
    /// <c>&lt;url&gt;</c> or <c>&lt;image&gt;</c>, different alternatives or
    /// list lengths.
    /// </summary>
    public IReadOnlyList<CssComponentValue>? Interpolate(
        IReadOnlyList<CssComponentValue> from, IReadOnlyList<CssComponentValue> to, double progress)
        => Combine(from, to, (component, a, b) => component.Interpolate(a, b, progress));

    /// <summary>
    /// <paramref name="value"/> added to <paramref name="underlying"/> for
    /// the <c>add</c> or, with <paramref name="accumulate"/>, the
    /// <c>accumulate</c> composite operation. Null when the pair has no
    /// addition, so <paramref name="value"/> replaces the underlying value.
    /// </summary>
    public IReadOnlyList<CssComponentValue>? Add(
        IReadOnlyList<CssComponentValue> underlying, IReadOnlyList<CssComponentValue> value, bool accumulate)
        => Combine(underlying, value, (component, a, b) => component.Add(a, b, accumulate));

    private SourcedComponentValues? Combine(
        IReadOnlyList<CssComponentValue> first,
        IReadOnlyList<CssComponentValue> second,
        Func<Component, TypedValue, TypedValue, string?> combine)
    {
        if (IsUniversal || Typed(first) is not { } a || Typed(second) is not { } b || a.Alternative != b.Alternative)
        {
            return null;
        }

        return combine(_alternatives[a.Alternative], a, b) is { } text
            ? new SourcedComponentValues(new CssParser(text).ParseComponentValueList(), text)
            : null;
    }

    // Keyframe and transition endpoints keep their token lists while they
    // run, so each is typed once instead of on every frame.
    private static readonly ConditionalWeakTable<IReadOnlyList<CssComponentValue>, TypedValue> TypedValues = new();

    private TypedValue? Typed(IReadOnlyList<CssComponentValue> value)
    {
        if (TypedValues.TryGetValue(value, out var cached) && ReferenceEquals(cached.Syntax, this))
        {
            return cached;
        }

        for (var i = 0; i < _alternatives.Length; i++)
        {
            if (!_alternatives[i].Matches(value))
            {
                continue;
            }

            var items = new List<CssComponentValue>(value.Count);
            foreach (var item in value)
            {
                if (item is not CssTokenValue { Token.Type: CssTokenType.Whitespace or CssTokenType.Comma })
                {
                    items.Add(item);
                }
            }

            var parsed = new CssValue?[items.Count];
            for (var k = 0; k < items.Count; k++)
            {
                try
                {
                    parsed[k] = CssValueParser.Parse([items[k]]);
                }
                catch (FormatException)
                {
                    parsed[k] = null;
                }
            }

            var typed = new TypedValue(this, i, [.. items], parsed);
            TypedValues.AddOrUpdate(value, typed);
            return typed;
        }

        return null;
    }

    /// <summary>A value split into the items of the alternative it matches,
    /// each also parsed as a CSS value.</summary>
    private sealed record TypedValue(CustomPropertySyntax Syntax, int Alternative, CssComponentValue[] Items, CssValue?[] Parsed);

    private static string Format(double value)
        => Math.Round(value, 6).ToString(CultureInfo.InvariantCulture);

    private static string AsSpecified(CssComponentValue item) => ComputedStyle.SerializeCustomProperty([item]);

    private static bool IsIdent(string text)
    {
        var tokens = new CssParser(text).ParseComponentValueList();
        return tokens.Count == 1 && tokens[0] is CssTokenValue { Token.Type: CssTokenType.Ident };
    }

    private static bool IsReservedIdent(string ident)
        => Properties.PropertyRegistry.IsCssWideKeyword(ident)
            || ident.Equals("default", StringComparison.OrdinalIgnoreCase);

    private enum Multiplier
    {
        None,
        SpaceSeparated,
        CommaSeparated,
    }

    private enum DataType
    {
        Length,
        Number,
        Percentage,
        LengthPercentage,
        Color,
        Image,
        Url,
        Integer,
        Angle,
        Time,
        Resolution,
        TransformFunction,
        CustomIdent,
        TransformList,
        String,
    }

    private abstract class Component(Multiplier multiplier)
    {
        public bool Matches(IReadOnlyList<CssComponentValue> value)
        {
            var items = new List<CssComponentValue>(value.Count);
            foreach (var item in value)
            {
                if (item is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
                {
                    items.Add(item);
                }
            }

            if (items.Count == 0)
            {
                return false;
            }

            switch (multiplier)
            {
                case Multiplier.CommaSeparated:
                    // Items alternate between a value and a comma.
                    if (items.Count % 2 == 0)
                    {
                        return false;
                    }

                    for (var i = 0; i < items.Count; i++)
                    {
                        var isComma = items[i] is CssTokenValue { Token.Type: CssTokenType.Comma };
                        if (isComma != (i % 2 == 1) || (!isComma && !MatchesOne(items[i])))
                        {
                            return false;
                        }
                    }

                    return true;

                case Multiplier.SpaceSeparated:
                    return items.TrueForAll(MatchesOne);

                default:
                    return MatchesWhole(items);
            }
        }

        protected virtual bool MatchesWhole(List<CssComponentValue> items) => items.Count == 1 && MatchesOne(items[0]);

        protected abstract bool MatchesOne(CssComponentValue item);

        public string Compute(IReadOnlyList<CssComponentValue> value, CssResolutionContext context, Starling.Url.Url? baseUrl)
        {
            var computed = new List<string>(value.Count);
            foreach (var item in value)
            {
                if (item is not CssTokenValue { Token.Type: CssTokenType.Whitespace or CssTokenType.Comma })
                {
                    computed.Add(ComputeOne(item, context, baseUrl));
                }
            }

            return string.Join(multiplier == Multiplier.CommaSeparated ? ", " : " ", computed);
        }

        protected abstract string ComputeOne(CssComponentValue item, CssResolutionContext context, Starling.Url.Url? baseUrl);

        public virtual string? Interpolate(TypedValue from, TypedValue to, double progress)
            => CombineItems(from, to, (a, aParsed, b, bParsed) => InterpolateOne(a, aParsed, b, bParsed, progress));

        public virtual string? Add(TypedValue underlying, TypedValue value, bool accumulate)
            => CombineItems(underlying, value, (a, aParsed, b, bParsed) => AddOne(a, aParsed, b, bParsed, accumulate));

        private string? CombineItems(
            TypedValue first,
            TypedValue second,
            Func<CssComponentValue, CssValue?, CssComponentValue, CssValue?, string?> combine)
        {
            if (first.Items.Length != second.Items.Length)
            {
                return null;
            }

            var pieces = new string[first.Items.Length];
            for (var i = 0; i < pieces.Length; i++)
            {
                if (combine(first.Items[i], first.Parsed[i], second.Items[i], second.Parsed[i]) is not { } piece)
                {
                    return null;
                }

                pieces[i] = piece;
            }

            return string.Join(multiplier == Multiplier.CommaSeparated ? ", " : " ", pieces);
        }

        protected virtual string? InterpolateOne(CssComponentValue from, CssValue? fromValue, CssComponentValue to, CssValue? toValue, double progress) => null;

        protected virtual string? AddOne(CssComponentValue underlying, CssValue? underlyingValue, CssComponentValue value, CssValue? valueValue, bool accumulate) => null;
    }

    private sealed class IdentComponent(string ident, Multiplier multiplier) : Component(multiplier)
    {
        // §5.1: an ident in a syntax string matches case-sensitively.
        protected override bool MatchesOne(CssComponentValue item)
            => item is CssTokenValue { Token: { Type: CssTokenType.Ident } token }
                && string.Equals(token.Value, ident, StringComparison.Ordinal);

        protected override string ComputeOne(CssComponentValue item, CssResolutionContext context, Starling.Url.Url? baseUrl) => ident;
    }

    private sealed class DataTypeComponent(DataType type, Multiplier multiplier) : Component(multiplier)
    {
        internal bool IsLength => type is DataType.Length or DataType.LengthPercentage;

        protected override bool MatchesWhole(List<CssComponentValue> items)
            => type == DataType.TransformList
                ? items.TrueForAll(item => IsType(DataType.TransformFunction, item))
                : base.MatchesWhole(items);

        protected override bool MatchesOne(CssComponentValue item) => IsType(type, item);

        protected override string ComputeOne(CssComponentValue item, CssResolutionContext context, Starling.Url.Url? baseUrl)
        {
            if (type is DataType.Url or DataType.Image)
            {
                return AbsoluteUrl(item, baseUrl) ?? AsSpecified(item);
            }

            if (type is DataType.CustomIdent or DataType.String)
            {
                return AsSpecified(item);
            }

            if (type == DataType.Integer && item is CssTokenValue { Token: { Type: CssTokenType.Number, IsInteger: true } integer })
            {
                return Format(integer.Number);
            }

            var value = CssValueParser.Parse([item]);
            var resolved = CssCalcResolver.Resolve(value, type == DataType.Percentage && value is CssCalc
                ? context.WithNumericPercentages() : context);
            return (type, resolved) switch
            {
                (DataType.Length or DataType.LengthPercentage, CssLength length) => Format(Px(length, context)) + "px",
                (DataType.Length or DataType.LengthPercentage, CssNumber { Value: 0 }) => "0px",
                (DataType.Integer, CssNumber number) => Format(Math.Round(number.Value, MidpointRounding.AwayFromZero)),
                (DataType.Number, CssNumber number) => Format(number.Value),
                (DataType.Percentage or DataType.LengthPercentage, CssPercentage percentage) => Format(percentage.Value) + "%",
                (DataType.LengthPercentage, CssCalc calc) => NumericValues.ComputedSum(calc) ?? AsSpecified(item),
                (DataType.Angle, CssAngle angle) => Format(angle.InDegrees) + "deg",
                (DataType.Time, CssTime time) => Format(time.InSeconds) + "s",
                (DataType.Resolution, CssResolution resolution) => Format(resolution.InDppx) + "dppx",
                (DataType.Color, CssColor color) => color.ToString(),
                (DataType.Color, CssKeyword { Name: "currentcolor" }) => "currentcolor",
                (DataType.TransformFunction or DataType.TransformList, CssFunctionValue function) => TransformFunction(item, function, context),
                _ => AsSpecified(item),
            };
        }

        public override string? Interpolate(TypedValue from, TypedValue to, double progress)
            => type is DataType.TransformList or DataType.TransformFunction
                ? TransformItems.Interpolate(from.Items, to.Items, progress)
                : base.Interpolate(from, to, progress);

        public override string? Add(TypedValue underlying, TypedValue value, bool accumulate)
            => type is DataType.TransformList or DataType.TransformFunction
                ? TransformItems.Add(underlying.Items, value.Items, accumulate)
                : base.Add(underlying, value, accumulate);

        protected override string? InterpolateOne(CssComponentValue from, CssValue? fromValue, CssComponentValue to, CssValue? toValue, double progress)
            => type == DataType.Color
                ? fromValue is CssColor a && toValue is CssColor b ? Animations.Interpolator.InterpolateColor(a, b, progress).ToString() : null
                : NumericValues.Combine(type, fromValue, toValue, (a, b) => a + ((b - a) * progress));

        protected override string? AddOne(CssComponentValue underlying, CssValue? underlyingValue, CssComponentValue value, CssValue? valueValue, bool accumulate)
            => type == DataType.Color
                ? underlyingValue is CssColor a && valueValue is CssColor b ? Animations.Interpolator.AddColors(a, b).ToString() : null
                : NumericValues.Combine(type, underlyingValue, valueValue, static (a, b) => a + b);

        private static double Px(CssLength length, CssResolutionContext context)
            => length.Unit.IsAbsolute() ? length.Unit.AbsoluteToPx(length.Value) : length.Value;

        // §2.4: a <url> computes to an absolute URL. One that does not parse
        // against the base keeps its text.
        private static string? AbsoluteUrl(CssComponentValue item, Starling.Url.Url? baseUrl)
        {
            CssValue value;
            try
            {
                value = CssValueParser.Parse([item]);
            }
            catch (FormatException)
            {
                return null;
            }

            return value is CssUrl url && Starling.Url.UrlParser.Parse(url.Value, baseUrl) is { IsOk: true } parsed
                ? ComputedStyle.ToCssText(new CssUrl(parsed.Value.ToString()))
                : null;
        }

        // The function keeps its authored name; its lengths become absolute.
        private static string TransformFunction(CssComponentValue item, CssFunctionValue function, CssResolutionContext context)
        {
            var name = item is CssFunction authored ? authored.Name : function.Name;
            var arguments = function.Arguments.Select(argument => argument switch
            {
                CssLength length => Format(Px(length, context)) + "px",
                CssNumber number => Format(number.Value),
                CssPercentage percentage => Format(percentage.Value) + "%",
                CssAngle angle => Format(angle.InDegrees) + "deg",
                _ => ComputedStyle.ToCssText(argument),
            });
            return $"{name}({string.Join(", ", arguments)})";
        }

        private static bool IsType(DataType type, CssComponentValue item)
        {
            if (type == DataType.CustomIdent)
            {
                return item is CssTokenValue { Token: { Type: CssTokenType.Ident } token } && !IsReservedIdent(token.Value);
            }

            if (type == DataType.Integer && item is CssTokenValue { Token.Type: CssTokenType.Number } number)
            {
                return number.Token.IsInteger;
            }

            CssValue value;
            try
            {
                value = CssValueParser.Parse([item]);
            }
            catch (FormatException)
            {
                return false;
            }

            return type switch
            {
                DataType.Length => value is CssLength or CssNumber { Value: 0 } || IsCalc(value, NumericType.Length),
                DataType.Number or DataType.Integer => value is CssNumber || IsCalc(value, NumericType.Number),
                DataType.Percentage => value is CssPercentage || IsCalc(value, NumericType.Percentage),
                DataType.LengthPercentage => value is CssLength or CssPercentage or CssNumber { Value: 0 }
                    || IsCalc(value, NumericType.Length) || IsCalc(value, NumericType.Percentage) || IsCalc(value, NumericType.LengthPercentage),
                DataType.Angle => value is CssAngle || IsCalc(value, NumericType.Angle),
                DataType.Time => value is CssTime || IsCalc(value, NumericType.Time),
                DataType.Resolution => value is CssResolution || IsCalc(value, NumericType.Resolution),
                DataType.Color => value is CssColor or CssKeyword { Name: "currentcolor" }
                    || (value is CssFunctionValue { Name: "light-dark" } && Properties.PropertyGrammar.IsColor(item)),
                DataType.Url => value is CssUrl,
                DataType.Image => value is CssUrl || value is CssFunctionValue function && ImageFunctions.Contains(function.Name),
                DataType.String => value is CssString,
                DataType.TransformFunction => value is CssFunctionValue function && TransformFunctions.Contains(function.Name),
                _ => false,
            };
        }

        private static bool IsCalc(CssValue value, NumericType numericType)
            => value is CssCalc calc && calc.Expression.Type == numericType;
    }

    /// <summary>Interpolation and addition of numeric items, which hold
    /// computed values: lengths in px, angles in deg, times in s and
    /// resolutions in dppx.</summary>
    private static class NumericValues
    {
        public static string? ComputedSum(CssCalc calc)
            => TrySplit(calc, out var px, out var percent, out var parts) ? LengthPercentage(px, percent, parts) : null;

        public static string? Combine(DataType type, CssValue? a, CssValue? b, Func<double, double, double> combine)
        {
            switch (type)
            {
                case DataType.Length when TryPx(a, out var x) && TryPx(b, out var y):
                    return Format(combine(x, y)) + "px";
                case DataType.Number when a is CssNumber x && b is CssNumber y:
                    return Format(combine(x.Value, y.Value));
                case DataType.Integer when a is CssNumber x && b is CssNumber y:
                    // §2.6: an integer rounds to the nearest, halves toward positive infinity.
                    return Format(Math.Floor(combine(x.Value, y.Value) + 0.5));
                case DataType.Percentage when a is CssPercentage x && b is CssPercentage y:
                    return Format(combine(x.Value, y.Value)) + "%";
                case DataType.LengthPercentage when TrySplit(a, out var ax, out var ap, out var aParts) && TrySplit(b, out var bx, out var bp, out var bParts):
                    return LengthPercentage(combine(ax, bx), combine(ap, bp), aParts | bParts);
                case DataType.Angle when a is CssAngle x && b is CssAngle y:
                    return Format(combine(x.InDegrees, y.InDegrees)) + "deg";
                case DataType.Time when a is CssTime x && b is CssTime y:
                    return Format(combine(x.InSeconds, y.InSeconds)) + "s";
                case DataType.Resolution when a is CssResolution x && b is CssResolution y:
                    return Format(combine(x.InDppx, y.InDppx)) + "dppx";
                default:
                    return null;
            }
        }

        [Flags]
        private enum Parts
        {
            None = 0,
            Length = 1,
            Percentage = 2,
        }

        // A sum keeps both parts in calc(), as CSS Values 4 §10.12 serializes it.
        private static string LengthPercentage(double px, double percent, Parts parts) => parts switch
        {
            Parts.Percentage => Format(percent) + "%",
            Parts.Length or Parts.None => Format(px) + "px",
            _ => px < 0
                ? $"calc({Format(percent)}% - {Format(-px)}px)"
                : $"calc({Format(percent)}% + {Format(px)}px)",
        };

        private static bool TryPx(CssValue? value, out double px)
        {
            switch (value)
            {
                case CssLength length when length.Unit.IsAbsolute():
                    px = length.Unit.AbsoluteToPx(length.Value);
                    return true;
                case CssNumber { Value: 0 }:
                    px = 0;
                    return true;
                default:
                    px = 0;
                    return false;
            }
        }

        // A computed <length-percentage> is a length, a percentage or their sum in calc().
        private static bool TrySplit(CssValue? value, out double px, out double percent, out Parts parts)
        {
            px = 0;
            percent = 0;
            parts = Parts.None;
            switch (value)
            {
                case CssPercentage percentage:
                    percent = percentage.Value;
                    parts = Parts.Percentage;
                    return true;
                case CssCalc calc:
                    return TrySplit(calc.Expression, 1, ref px, ref percent, ref parts);
                default:
                    parts = Parts.Length;
                    return TryPx(value, out px);
            }
        }

        private static bool TrySplit(CalcNode node, double sign, ref double px, ref double percent, ref Parts parts)
        {
            switch (node)
            {
                case CalcLength length when length.Unit.IsAbsolute():
                    px += sign * length.Unit.AbsoluteToPx(length.Value);
                    parts |= Parts.Length;
                    return true;
                case CalcPercentage percentage:
                    percent += sign * percentage.Value;
                    parts |= Parts.Percentage;
                    return true;
                case CalcNumber { Value: 0 }:
                    return true;
                case CalcNegate negate:
                    return TrySplit(negate.Operand, -sign, ref px, ref percent, ref parts);
                case CalcBinary { Op: CalcOperator.Add or CalcOperator.Subtract } binary:
                    return TrySplit(binary.Left, sign, ref px, ref percent, ref parts)
                        && TrySplit(binary.Right, binary.Op == CalcOperator.Add ? sign : -sign, ref px, ref percent, ref parts);
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Interpolation and addition of computed transform functions. Lists
    /// whose functions pair up by name and argument kinds interpolate per
    /// argument and keep their names; other lists interpolate as the
    /// <c>transform</c> property does (CSS Transforms 1 §10).
    /// </summary>
    private static class TransformItems
    {
        public static string? Interpolate(CssComponentValue[] from, CssComponentValue[] to, double progress)
        {
            if (TryPairwise(from, to, (a, b) => a + ((b - a) * progress)) is { } pairwise)
            {
                return pairwise;
            }

            return AsList(from) is { } a && AsList(to) is { } b
                ? TransformInterpolation.InterpolateTransform(a, b, progress)?.ToString()
                : null;
        }

        public static string? Add(CssComponentValue[] underlying, CssComponentValue[] value, bool accumulate)
        {
            if (!accumulate)
            {
                // CSS Transforms 2 §16: addition appends the lists.
                return string.Join(" ", underlying.Concat(value).Select(AsSpecified));
            }

            return AsList(underlying) is { } a && AsList(value) is { } b
                ? TransformInterpolation.AccumulateTransform(a, b)?.ToString()
                : null;
        }

        private static string? TryPairwise(CssComponentValue[] from, CssComponentValue[] to, Func<double, double, double> combine)
        {
            if (from.Length != to.Length)
            {
                return null;
            }

            var functions = new string[from.Length];
            for (var i = 0; i < from.Length; i++)
            {
                if (from[i] is not CssFunction a || to[i] is not CssFunction b
                    || !a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase)
                    || Arguments(a) is not { } aArguments || Arguments(b) is not { } bArguments
                    || aArguments.Count != bArguments.Count)
                {
                    return null;
                }

                var arguments = new string[aArguments.Count];
                for (var k = 0; k < arguments.Length; k++)
                {
                    if (CombineArgument(aArguments[k], bArguments[k], combine) is not { } argument)
                    {
                        return null;
                    }

                    arguments[k] = argument;
                }

                functions[i] = $"{a.Name}({string.Join(", ", arguments)})";
            }

            return string.Join(" ", functions);
        }

        private static IReadOnlyList<CssValue>? Arguments(CssFunction function)
        {
            try
            {
                return CssValueParser.Parse([function]) is CssFunctionValue parsed ? parsed.Arguments : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static string? CombineArgument(CssValue a, CssValue b, Func<double, double, double> combine) => (a, b) switch
        {
            (CssLength x, CssLength y) when x.Unit.IsAbsolute() && y.Unit.IsAbsolute()
                => Format(combine(x.Unit.AbsoluteToPx(x.Value), y.Unit.AbsoluteToPx(y.Value))) + "px",
            (CssNumber x, CssNumber y) => Format(combine(x.Value, y.Value)),
            (CssPercentage x, CssPercentage y) => Format(combine(x.Value, y.Value)) + "%",
            (CssAngle x, CssAngle y) => Format(combine(x.InDegrees, y.InDegrees)) + "deg",
            _ => null,
        };

        private static CssValue? AsList(CssComponentValue[] items)
        {
            try
            {
                return TransformParser.ToComputedValue(Properties.PropertyId.Transform, CssValueParser.Parse(items));
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
