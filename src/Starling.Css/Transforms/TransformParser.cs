// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Transforms;

/// <summary>
/// The grammar of CSS Transforms 1 and 2: the <c>transform</c> function list
/// and the <c>translate</c>, <c>scale</c>, <c>rotate</c> and
/// <c>perspective</c> properties. Input is the generic value tree from
/// <see cref="CssValueParser"/>. An invalid value is rejected whole; a valid
/// one always produces a model.
/// </summary>
public static class TransformParser
{
    /// <summary>
    /// The declaration check for the transform properties. A value that holds
    /// <c>var()</c>, <c>env()</c> or <c>attr()</c> passes; it is checked again
    /// after substitution, at computed-value time.
    /// </summary>
    public static bool IsValidDeclaration(PropertyId property, CssValue value)
    {
        if (ContainsSubstitution(value)
            || value is CssKeyword { Name: "inherit" or "initial" or "unset" or "revert" or "revert-layer" or "revert-rule" })
        {
            return true;
        }

        // Check the shape and units of each transform before the target
        // element is known. The declaration keeps its unresolved numbers.
        if (property is PropertyId.Transform or PropertyId.Scale or PropertyId.Rotate or PropertyId.Translate or PropertyId.Perspective)
        {
            value = TreeCounting.Bind(value, null);
        }
        return property switch
        {
            PropertyId.Transform => IsNone(value) || TryParseList(value, out _),
            PropertyId.Translate => IsNone(value) || TryParseTranslate(value, out _),
            PropertyId.Scale => IsNone(value) || TryParseScale(value, out _),
            PropertyId.Rotate => IsNone(value) || TryParseRotate(value, out _),
            PropertyId.Perspective => IsNone(value) || TryLength(value, out _),
            PropertyId.TransformStyle => value is CssKeyword { Name: "flat" or "preserve-3d" },
            PropertyId.BackfaceVisibility => value is CssKeyword { Name: "visible" or "hidden" },
            PropertyId.TransformBox => value is CssKeyword { Name: "content-box" or "border-box" or "fill-box" or "stroke-box" or "view-box" },
            _ => true,
        };
    }

    /// <summary>
    /// The computed value of <paramref name="property"/> from a value whose
    /// references are substituted and whose lengths are absolute, or null when
    /// the value is invalid for the property.
    /// </summary>
    public static CssValue? ToComputedValue(PropertyId property, CssValue value)
    {
        if (IsNone(value) || value is TransformList or TranslateValue or ScaleValue or RotateValue)
        {
            return value;
        }

        return property switch
        {
            PropertyId.Transform => TryParseList(value, out var list) ? list : null,
            PropertyId.Translate => TryParseTranslate(value, out var translate) ? translate : null,
            PropertyId.Scale => TryParseScale(value, out var scale) ? scale : null,
            PropertyId.Rotate => TryParseRotate(value, out var rotate) ? rotate : null,
            _ => value,
        };
    }

    // Keyframe and transition endpoints reach paint and interpolation as raw
    // values every frame; each instance is parsed once.
    private static readonly ConditionalWeakTable<CssValue, TransformList?> RawLists = new();

    /// <summary>The function list of a <c>transform</c> value, or null for <c>none</c> or an invalid value.</summary>
    public static TransformList? AsList(CssValue? value)
    {
        switch (value)
        {
            case TransformList list:
                return list;
            case null:
                return null;
            case CssKeyword:
                return null;
        }

        if (RawLists.TryGetValue(value, out var cached))
        {
            return cached;
        }

        var parsed = TryParseList(value, out var result) ? result : null;
        RawLists.AddOrUpdate(value, parsed);
        return parsed;
    }

    /// <summary>The <c>translate</c> value, or null for <c>none</c> or an invalid value.</summary>
    public static TranslateValue? AsTranslate(CssValue? value) => value switch
    {
        TranslateValue translate => translate,
        null => null,
        _ when IsNone(value) => null,
        _ => TryParseTranslate(value, out var parsed) ? parsed : null,
    };

    /// <summary>The <c>scale</c> value, or null for <c>none</c> or an invalid value.</summary>
    public static ScaleValue? AsScale(CssValue? value) => value switch
    {
        ScaleValue scale => scale,
        null => null,
        _ when IsNone(value) => null,
        _ => TryParseScale(value, out var parsed) ? parsed : null,
    };

    /// <summary>The <c>rotate</c> value, or null for <c>none</c> or an invalid value.</summary>
    public static RotateValue? AsRotate(CssValue? value) => value switch
    {
        RotateValue rotate => rotate,
        null => null,
        _ when IsNone(value) => null,
        _ => TryParseRotate(value, out var parsed) ? parsed : null,
    };

    public static bool IsNone(CssValue? value) => value is CssKeyword { Name: "none" };

    /// <summary>Parses <c>&lt;transform-list&gt;</c>: one function or a space-separated list.</summary>
    public static bool TryParseList(CssValue value, [NotNullWhen(true)] out TransformList? list)
    {
        list = null;
        if (value is TransformList typed)
        {
            list = typed;
            return true;
        }

        IReadOnlyList<CssValue> items = value is CssValueList values ? values.Values : [value];
        if (items.Count == 0)
        {
            return false;
        }

        var functions = new TransformFunction[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not CssFunctionValue function || !TryParseFunction(function, out var parsed))
            {
                return false;
            }

            functions[i] = parsed;
        }

        list = new TransformList(functions);
        return true;
    }

    /// <summary>Parses one <c>&lt;transform-function&gt;</c>.</summary>
    public static bool TryParseFunction(CssFunctionValue function, [NotNullWhen(true)] out TransformFunction? result)
    {
        ArgumentNullException.ThrowIfNull(function);
        result = null;
        var a = function.Arguments;
        switch (function.Name.ToLowerInvariant())
        {
            case "matrix" when a.Count == 6:
                {
                    Span<double> m = stackalloc double[6];
                    for (var i = 0; i < 6; i++)
                    {
                        if (!TryNumber(a[i], out m[i]))
                        {
                            return false;
                        }
                    }

                    result = new TransformFunction.Matrix(new Matrix2D(m[0], m[1], m[2], m[3], m[4], m[5]));
                    return true;
                }

            case "matrix3d" when a.Count == 16:
                {
                    Span<double> m = stackalloc double[16];
                    for (var i = 0; i < 16; i++)
                    {
                        if (!TryNumber(a[i], out m[i]))
                        {
                            return false;
                        }
                    }

                    result = new TransformFunction.Matrix3D(TransformMatrix.FromColumnMajor(m));
                    return true;
                }

            case "translate" when a.Count is 1 or 2:
                {
                    if (!TryLengthPercentage(a[0], out var x))
                    {
                        return false;
                    }

                    var y = LengthPercentage.Zero;
                    if (a.Count == 2 && !TryLengthPercentage(a[1], out y))
                    {
                        return false;
                    }

                    result = new TransformFunction.Translate(x, y);
                    return true;
                }

            case "translatex" when a.Count == 1 && TryLengthPercentage(a[0], out var tx):
                result = new TransformFunction.Translate(tx, LengthPercentage.Zero);
                return true;
            case "translatey" when a.Count == 1 && TryLengthPercentage(a[0], out var ty):
                result = new TransformFunction.Translate(LengthPercentage.Zero, ty);
                return true;
            case "translatez" when a.Count == 1 && TryLength(a[0], out var tz):
                result = new TransformFunction.Translate3D(LengthPercentage.Zero, LengthPercentage.Zero, tz);
                return true;
            case "translate3d" when a.Count == 3
                && TryLengthPercentage(a[0], out var x3) && TryLengthPercentage(a[1], out var y3) && TryLength(a[2], out var z3):
                result = new TransformFunction.Translate3D(x3, y3, z3);
                return true;

            case "scale" when a.Count is 1 or 2:
                {
                    if (!TryScale(a[0], out var sx))
                    {
                        return false;
                    }

                    var sy = sx;
                    if (a.Count == 2 && !TryScale(a[1], out sy))
                    {
                        return false;
                    }

                    result = new TransformFunction.Scale(sx, sy);
                    return true;
                }

            case "scalex" when a.Count == 1 && TryScale(a[0], out var scaleX):
                result = new TransformFunction.Scale(scaleX, 1);
                return true;
            case "scaley" when a.Count == 1 && TryScale(a[0], out var scaleY):
                result = new TransformFunction.Scale(1, scaleY);
                return true;
            case "scalez" when a.Count == 1 && TryScale(a[0], out var scaleZ):
                result = new TransformFunction.Scale3D(1, 1, scaleZ);
                return true;
            case "scale3d" when a.Count == 3 && TryScale(a[0], out var s3x) && TryScale(a[1], out var s3y) && TryScale(a[2], out var s3z):
                result = new TransformFunction.Scale3D(s3x, s3y, s3z);
                return true;

            case "rotate" when a.Count == 1 && TryAngleOrZero(a[0], out var angle):
                result = new TransformFunction.Rotate(angle);
                return true;
            case "rotatex" when a.Count == 1 && TryAngleOrZero(a[0], out var rx):
                result = new TransformFunction.Rotate3D(1, 0, 0, rx);
                return true;
            case "rotatey" when a.Count == 1 && TryAngleOrZero(a[0], out var ry):
                result = new TransformFunction.Rotate3D(0, 1, 0, ry);
                return true;
            case "rotatez" when a.Count == 1 && TryAngleOrZero(a[0], out var rz):
                result = new TransformFunction.Rotate3D(0, 0, 1, rz);
                return true;
            case "rotate3d" when a.Count == 4
                && TryNumber(a[0], out var ax) && TryNumber(a[1], out var ay) && TryNumber(a[2], out var az)
                && TryAngleOrZero(a[3], out var r3):
                result = new TransformFunction.Rotate3D(ax, ay, az, r3);
                return true;

            case "skew" when a.Count is 1 or 2:
                {
                    if (!TryAngleOrZero(a[0], out var kx))
                    {
                        return false;
                    }

                    var ky = new CssAngle(0, CssAngleUnit.Degrees);
                    if (a.Count == 2 && !TryAngleOrZero(a[1], out ky))
                    {
                        return false;
                    }

                    result = new TransformFunction.Skew(kx, ky);
                    return true;
                }

            case "skewx" when a.Count == 1 && TryAngleOrZero(a[0], out var skx):
                result = new TransformFunction.SkewX(skx);
                return true;
            case "skewy" when a.Count == 1 && TryAngleOrZero(a[0], out var sky):
                result = new TransformFunction.SkewY(sky);
                return true;

            case "perspective" when a.Count == 1:
                if (IsNone(a[0]))
                {
                    result = new TransformFunction.Perspective(null);
                    return true;
                }

                if (TryLength(a[0], out var depth) && depth.Value >= 0)
                {
                    result = new TransformFunction.Perspective(depth);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>Parses <c>translate: &lt;length-percentage&gt; [&lt;length-percentage&gt; &lt;length&gt;?]?</c>.</summary>
    public static bool TryParseTranslate(CssValue value, [NotNullWhen(true)] out TranslateValue? result)
    {
        result = null;
        IReadOnlyList<CssValue> items = value is CssValueList list ? list.Values : [value];
        if (items.Count is < 1 or > 3 || !TryLengthPercentage(items[0], out var x))
        {
            return false;
        }

        var y = LengthPercentage.Zero;
        if (items.Count >= 2 && !TryLengthPercentage(items[1], out y))
        {
            return false;
        }

        var z = CssLength.Zero;
        if (items.Count == 3 && !TryLength(items[2], out z))
        {
            return false;
        }

        result = new TranslateValue(x, y, z);
        return true;
    }

    /// <summary>Parses <c>scale: [&lt;number&gt; | &lt;percentage&gt;]{1,3}</c>.</summary>
    public static bool TryParseScale(CssValue value, [NotNullWhen(true)] out ScaleValue? result)
    {
        result = null;
        IReadOnlyList<CssValue> items = value is CssValueList list ? list.Values : [value];
        if (items.Count is < 1 or > 3 || !TryScale(items[0], out var x))
        {
            return false;
        }

        var y = x;
        if (items.Count >= 2 && !TryScale(items[1], out y))
        {
            return false;
        }

        var z = 1d;
        if (items.Count == 3 && !TryScale(items[2], out z))
        {
            return false;
        }

        result = new ScaleValue(x, y, z);
        return true;
    }

    /// <summary>Parses <c>rotate: &lt;angle&gt; | [x | y | z | &lt;number&gt;{3}] &amp;&amp; &lt;angle&gt;</c>.</summary>
    public static bool TryParseRotate(CssValue value, [NotNullWhen(true)] out RotateValue? result)
    {
        result = null;
        IReadOnlyList<CssValue> items = value is CssValueList list ? list.Values : [value];
        if (items.Count == 1)
        {
            if (!TryAngle(items[0], out var bare))
            {
                return false;
            }

            result = new RotateValue(0, 0, 1, bare);
            return true;
        }

        // The angle comes first or last; the rest names the axis.
        int angleIndex;
        CssAngle? angle;
        if (TryAngle(items[^1], out angle))
        {
            angleIndex = items.Count - 1;
        }
        else if (TryAngle(items[0], out angle))
        {
            angleIndex = 0;
        }
        else
        {
            return false;
        }

        var axisStart = angleIndex == 0 ? 1 : 0;
        var axisCount = items.Count - 1;
        if (axisCount == 1)
        {
            (double X, double Y, double Z)? axis = items[axisStart] switch
            {
                CssKeyword { Name: "x" } => (1, 0, 0),
                CssKeyword { Name: "y" } => (0, 1, 0),
                CssKeyword { Name: "z" } => (0, 0, 1),
                _ => null,
            };
            if (axis is not { } named)
            {
                return false;
            }

            result = new RotateValue(named.X, named.Y, named.Z, angle);
            return true;
        }

        if (axisCount == 3
            && TryNumber(items[axisStart], out var vx) && TryNumber(items[axisStart + 1], out var vy) && TryNumber(items[axisStart + 2], out var vz))
        {
            result = new RotateValue(vx, vy, vz, angle);
            return true;
        }

        return false;
    }

    private static bool ContainsSubstitution(CssValue value)
    {
        switch (value)
        {
            case CssVarReference or CssEnvReference or CssAttrReference or CssPendingSubstitution or CssUnsubstitutedMath:
                return true;
            case CssValueList list:
                foreach (var item in list.Values)
                {
                    if (ContainsSubstitution(item))
                    {
                        return true;
                    }
                }

                return false;
            case CssFunctionValue function:
                foreach (var argument in function.Arguments)
                {
                    if (ContainsSubstitution(argument))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool TryNumber(CssValue value, out double number)
    {
        switch (value)
        {
            case CssNumber n:
                number = n.Value;
                return true;
            case CssCalc { Expression.Type: NumericType.Number } calc
                when CssCalcResolver.Resolve(calc, CssResolutionContext.Default) is CssNumber resolved:
                number = resolved.Value;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    // CSS Transforms 2: the scale functions and the scale property take a number or a percentage.
    private static bool TryScale(CssValue value, out double number)
    {
        if (value is CssCalc { Expression.Type: NumericType.Percentage } calc)
        {
            value = CssCalcResolver.Resolve(calc, CssResolutionContext.Default);
        }

        if (value is CssPercentage percentage)
        {
            number = percentage.Value / 100;
            return true;
        }

        return TryNumber(value, out number);
    }

    private static bool TryLengthPercentage(CssValue value, [NotNullWhen(true)] out LengthPercentage? result)
    {
        switch (value)
        {
            case CssLength length:
                result = length.Value == 0 && length.Unit == CssLengthUnit.Px ? LengthPercentage.Zero : new LengthPercentage.Fixed(length);
                return true;
            case CssPercentage percentage:
                result = new LengthPercentage.Percent(percentage.Value);
                return true;
            case CssNumber { Value: 0 }:
                result = LengthPercentage.Zero;
                return true;
            case CssCalc { Expression.Type: NumericType.Length or NumericType.Percentage or NumericType.LengthPercentage } calc:
                result = new LengthPercentage.Mixed(calc);
                return true;
            default:
                result = null;
                return false;
        }
    }

    private static bool TryLength(CssValue value, [NotNullWhen(true)] out CssLength? result)
    {
        switch (value)
        {
            case CssLength length:
                result = length;
                return true;
            case CssNumber { Value: 0 }:
                result = CssLength.Zero;
                return true;
            case CssCalc { Expression.Type: NumericType.Length } calc
                when CssCalcResolver.Resolve(calc, CssResolutionContext.Default) is CssLength resolved:
                result = resolved;
                return true;
            default:
                result = null;
                return false;
        }
    }

    private static bool TryAngle(CssValue value, [NotNullWhen(true)] out CssAngle? result)
    {
        switch (value)
        {
            case CssAngle angle:
                result = angle;
                return true;
            case CssCalc { Expression.Type: NumericType.Angle } calc
                when CssCalcResolver.Resolve(calc, CssResolutionContext.Default) is CssAngle resolved:
                result = resolved;
                return true;
            default:
                result = null;
                return false;
        }
    }

    // CSS Transforms 1 allows a unitless zero angle inside the transform functions.
    private static bool TryAngleOrZero(CssValue value, [NotNullWhen(true)] out CssAngle? result)
    {
        if (value is CssNumber { Value: 0 })
        {
            result = new CssAngle(0, CssAngleUnit.Degrees);
            return true;
        }

        return TryAngle(value, out result);
    }

    /// <summary>
    /// The specified-value form of a transform property, or null when
    /// <paramref name="property"/> has no canonical transform spelling here.
    /// </summary>
    internal static string? CanonicalizeSpecified(string property, string text)
    {
        return property switch
        {
            "transform" => CanonicalizeTransformList(text, legacy: false),
            "-webkit-transform" => CanonicalizeTransformList(text, legacy: true),
            "translate" => CanonicalizeTranslate(text),
            "scale" => CanonicalizeScale(text),
            "rotate" => CanonicalizeRotate(text),
            "transform-origin" or "-webkit-transform-origin" => CanonicalizeOrigin(text, perspective: false),
            "perspective-origin" or "-webkit-perspective-origin" => CanonicalizeOrigin(text, perspective: true),
            "-webkit-perspective" => CanonicalizeWebkitPerspective(text),
            _ => null,
        };
    }

    private static string? CanonicalizeTransformList(string text, bool legacy)
    {
        var top = TopLevel(text);
        if (top.Count == 0)
        {
            return null;
        }

        var parts = new List<string>(top.Count);
        foreach (var component in top)
        {
            if (component is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } })
            {
                if (ident.Equals("none", StringComparison.OrdinalIgnoreCase) && top.Count == 1)
                {
                    return "none";
                }

                return null;
            }

            if (component is not CssFunction function)
            {
                return null;
            }

            var name = function.Name.ToLowerInvariant();
            var displayName = name.StartsWith("translate", StringComparison.Ordinal) ? function.Name : name;
            var arguments = SplitArguments(function.Values);
            var converted = new string[arguments.Count];
            for (var i = 0; i < arguments.Count; i++)
            {
                var argument = arguments[i];
                var argumentText = TextOf(argument);
                if (argument.Count == 1 && argument[0] is CssTokenValue { Token: var token })
                {
                    if (IsScaleFunction(name) && token.Type == CssTokenType.Percentage)
                    {
                        argumentText = CssValueSerializer.SerializeNumber(token.Number / 100);
                    }
                    else if (IsAngleFunction(name, i, arguments.Count) && token.Type == CssTokenType.Number && token.Number == 0)
                    {
                        argumentText = "0deg";
                    }
                    else if (legacy && name == "perspective" && token.Type == CssTokenType.Number && token.Number >= 0)
                    {
                        argumentText = CssNumber.WithUnit(token.Number, "px");
                    }
                }

                converted[i] = argumentText;
            }

            parts.Add(displayName + "(" + string.Join(", ", converted) + ")");
        }

        return string.Join(" ", parts);
    }

    private static bool IsScaleFunction(string name)
        => name is "scale" or "scalex" or "scaley" or "scalez" or "scale3d";

    private static bool IsAngleFunction(string name, int index, int count)
    {
        if (name == "rotate3d")
        {
            return index == count - 1;
        }

        return name is "rotate" or "rotatex" or "rotatey" or "rotatez" or "skew" or "skewx" or "skewy";
    }

    private static string? CanonicalizeTranslate(string text)
    {
        var top = TopLevel(text);
        if (top.Count is < 1 or > 3)
        {
            return null;
        }

        if (top.Count == 1)
        {
            if (top[0] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } && ident.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return "none";
            }
        }

        var parts = new List<(string Text, bool ZeroLength)>(top.Count);
        foreach (var component in top)
        {
            if (component is CssTokenValue { Token: var token })
            {
                if (token.Type == CssTokenType.Number)
                {
                    if (token.Number != 0)
                    {
                        return null;
                    }

                    parts.Add(("0px", true));
                    continue;
                }

                if (token.Type == CssTokenType.Dimension)
                {
                    parts.Add((CssomText.Verbatim([component]), token.Number == 0));
                    continue;
                }

                if (token.Type == CssTokenType.Percentage)
                {
                    parts.Add((CssomText.Verbatim([component]), false));
                    continue;
                }

                return null;
            }

            parts.Add((CssomText.Verbatim([component]), false));
        }

        if (parts.Count == 3 && parts[2].ZeroLength)
        {
            parts.RemoveAt(2);
        }

        if (parts.Count == 2 && parts[1].ZeroLength)
        {
            parts.RemoveAt(1);
        }

        var result = new string[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            result[i] = parts[i].Text;
        }

        return string.Join(" ", result);
    }

    private static string? CanonicalizeScale(string text)
    {
        var top = TopLevel(text);
        if (top.Count is < 1 or > 3)
        {
            return null;
        }

        if (top.Count == 1)
        {
            if (top[0] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } && ident.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return "none";
            }
        }

        var parts = new List<(string Text, bool Literal)>(top.Count);
        foreach (var component in top)
        {
            if (component is CssTokenValue { Token: var token })
            {
                if (token.Type == CssTokenType.Percentage)
                {
                    parts.Add((CssValueSerializer.SerializeNumber(token.Number / 100), true));
                    continue;
                }

                if (token.Type == CssTokenType.Number)
                {
                    parts.Add((CssValueSerializer.SerializeNumber(token.Number), true));
                    continue;
                }

                return null;
            }

            if (component is CssFunction)
            {
                parts.Add((CssomText.Verbatim([component]), false));
                continue;
            }

            return null;
        }

        if (parts.Count == 3 && parts[2].Literal && parts[2].Text == "1")
        {
            parts.RemoveAt(2);
        }

        if (parts.Count == 2 && parts[0].Literal && parts[1].Literal && parts[0].Text == parts[1].Text)
        {
            parts.RemoveAt(1);
        }

        var result = new string[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            result[i] = parts[i].Text;
        }

        return string.Join(" ", result);
    }

    private static string? CanonicalizeRotate(string text)
    {
        var top = TopLevel(text);
        if (top.Count == 0)
        {
            return null;
        }

        if (top.Count == 1)
        {
            if (top[0] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var only } } && only.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return "none";
            }

            return CssomText.Verbatim([top[0]]);
        }

        if (top.Count == 2)
        {
            string? keyword = null;
            CssComponentValue? angle = null;
            foreach (var component in top)
            {
                if (component is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }
                    && ident.Length == 1 && ident.ToLowerInvariant() is "x" or "y" or "z")
                {
                    keyword = ident.ToLowerInvariant();
                    continue;
                }

                if (angle is not null)
                {
                    return null;
                }

                angle = component;
            }

            if (keyword is null || angle is null)
            {
                return null;
            }

            var angleText = CssomText.Verbatim([angle]);
            return keyword == "z" ? angleText : keyword + " " + angleText;
        }

        if (top.Count == 4)
        {
            Span<double> axis = stackalloc double[3];
            var numbers = 0;
            CssComponentValue? angle = null;
            foreach (var component in top)
            {
                if (component is CssTokenValue { Token: { Type: CssTokenType.Number, Number: var number } })
                {
                    if (numbers == 3)
                    {
                        return null;
                    }

                    axis[numbers++] = number;
                    continue;
                }

                if (angle is not null)
                {
                    return null;
                }

                angle = component;
            }

            if (numbers != 3 || angle is null)
            {
                return null;
            }

            var angleText = CssomText.Verbatim([angle]);
            var x = axis[0];
            var y = axis[1];
            var z = axis[2];
            if (x == 0 && y == 0 && z == 0)
            {
                return "0 0 0 " + angleText;
            }

            if (x == 0 && y == 0)
            {
                if (z > 0)
                {
                    return angleText;
                }

                return NegateAngle(angle) is { } negated ? negated : null;
            }

            if (y == 0 && z == 0)
            {
                if (x > 0)
                {
                    return "x " + angleText;
                }

                return NegateAngle(angle) is { } negatedX ? "x " + negatedX : null;
            }

            if (x == 0 && z == 0)
            {
                if (y > 0)
                {
                    return "y " + angleText;
                }

                return NegateAngle(angle) is { } negatedY ? "y " + negatedY : null;
            }

            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{CssValueSerializer.SerializeNumber(x)} {CssValueSerializer.SerializeNumber(y)} {CssValueSerializer.SerializeNumber(z)} {angleText}");
        }

        return null;
    }

    private static string? NegateAngle(CssComponentValue? component)
    {
        if (component is CssTokenValue { Token: { Type: CssTokenType.Dimension, Number: var number, Unit: var unit } })
        {
            return CssValueSerializer.SerializeNumber(-number) + unit;
        }

        return null;
    }

    private static string? CanonicalizeOrigin(string text, bool perspective)
    {
        var top = TopLevel(text);
        if (top.Count is < 1 or > 4)
        {
            return null;
        }

        var parts = new List<(string Text, bool Keyword)>(top.Count);
        foreach (var component in top)
        {
            if (!TryOriginPart(component, out var part))
            {
                return null;
            }

            parts.Add(part);
        }

        if (perspective)
        {
            if (parts.Count > 4 || !SplitPositionParts(parts, out var x, out var y))
            {
                return null;
            }

            return string.Join(" ", x) + " " + string.Join(" ", y);
        }

        string? z = null;
        var position = parts;
        if (parts.Count == 3)
        {
            z = parts[2].Text;
            position = [parts[0], parts[1]];
        }

        if (position.Count is < 1 or > 2 || !SplitPositionParts(position, out var px, out var py))
        {
            return null;
        }

        var origin = string.Join(" ", px) + " " + string.Join(" ", py);
        return z is null || z == "0px" ? origin : origin + " " + z;
    }

    private static bool TryOriginPart(CssComponentValue component, out (string Text, bool Keyword) part)
    {
        part = default;
        if (component is CssTokenValue { Token: var token })
        {
            if (token.Type == CssTokenType.Ident)
            {
                part = (token.Value.ToLowerInvariant(), true);
                return true;
            }

            if (token.Type == CssTokenType.Number)
            {
                if (token.Number != 0)
                {
                    return false;
                }

                part = ("0px", false);
                return true;
            }

            if (token.Type is CssTokenType.Dimension or CssTokenType.Percentage)
            {
                part = (CssomText.Verbatim([component]), false);
                return true;
            }

            return false;
        }

        if (component is CssFunction)
        {
            part = (CssomText.Verbatim([component]), false);
            return true;
        }

        return false;
    }

    private static bool SplitPositionParts(List<(string Text, bool Keyword)> parts,
        out List<string> x, out List<string> y)
    {
        x = [];
        y = [];
        switch (parts.Count)
        {
            case 1:
                {
                    var p0 = parts[0];
                    if (p0.Keyword && p0.Text is "top" or "bottom")
                    {
                        x = ["center"];
                        y = [p0.Text];
                        return true;
                    }

                    if (!p0.Keyword || p0.Text is "left" or "right" or "center")
                    {
                        x = [p0.Text];
                        y = ["center"];
                        return true;
                    }

                    return false;
                }

            case 2:
                {
                    var a = parts[0];
                    var b = parts[1];
                    if ((a.Keyword && a.Text is "top" or "bottom") || (b.Keyword && b.Text is "left" or "right"))
                    {
                        (a, b) = (b, a);
                    }

                    var aOk = !a.Keyword || a.Text is "left" or "right" or "center";
                    var bOk = !b.Keyword || b.Text is "top" or "bottom" or "center";
                    if (!aOk || !bOk)
                    {
                        return false;
                    }

                    x = [a.Text];
                    y = [b.Text];
                    return true;
                }

            case 3:
            case 4:
                {
                    List<string>? xs = null;
                    List<string>? ys = null;
                    var centers = 0;
                    var i = 0;
                    while (i < parts.Count)
                    {
                        var p = parts[i];
                        var hasOffset = i + 1 < parts.Count && !parts[i + 1].Keyword;
                        var axis = new List<string>(hasOffset ? 2 : 1) { p.Text };
                        if (hasOffset)
                        {
                            axis.Add(parts[i + 1].Text);
                        }

                        if (!p.Keyword)
                        {
                            return false;
                        }

                        switch (p.Text)
                        {
                            case "left" or "right" when xs is null:
                                xs = axis;
                                break;
                            case "top" or "bottom" when ys is null:
                                ys = axis;
                                break;
                            case "center" when !hasOffset:
                                centers++;
                                break;
                            default:
                                return false;
                        }

                        i += axis.Count;
                    }

                    if (centers > 1 || (xs is null && ys is null) || (xs is not null && ys is not null && centers > 0))
                    {
                        return false;
                    }

                    x = xs ?? ["center"];
                    y = ys ?? ["center"];
                    return true;
                }

            default:
                return false;
        }
    }

    private static string? CanonicalizeWebkitPerspective(string text)
    {
        var top = TopLevel(text);
        if (top.Count == 1 && top[0] is CssTokenValue { Token: { Type: CssTokenType.Number, Number: var number } })
        {
            return CssValueSerializer.SerializeNumber(number) + "px";
        }

        return null;
    }

    private static List<CssComponentValue> TopLevel(string text)
    {
        var result = new List<CssComponentValue>();
        foreach (var component in new CssParser(text).ParseComponentValueList())
        {
            if (component is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                result.Add(component);
            }
        }

        return result;
    }

    private static List<List<CssComponentValue>> SplitArguments(IReadOnlyList<CssComponentValue> values)
    {
        var result = new List<List<CssComponentValue>>();
        var current = new List<CssComponentValue>();
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (value is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                result.Add(current);
                current = [];
                continue;
            }

            current.Add(value);
        }

        result.Add(current);
        return result;
    }

    private static string TextOf(IReadOnlyList<CssComponentValue> components) => CssomText.Verbatim(components).Trim();
}
