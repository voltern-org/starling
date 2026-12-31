namespace Starling.Css.Values;

/// <summary>
/// Parses the CSS Images 3 <c>&lt;gradient&gt;</c> functions from the generic
/// <see cref="CssFunctionValue"/> produced by <see cref="CssValueParser"/> into
/// a typed <see cref="CssGradient"/>. Fail-soft: any unrecognised syntax returns <c>null</c> so the caller leaves
/// the property unset (CSS Images 3 §3, invalid gradient → not painted).
/// <para>
/// <see cref="CssValueParser"/> splits gradient arguments on top-level commas,
/// so each entry is either a single value (e.g. <c>red</c>, <c>90deg</c>) or a
/// <see cref="CssValueList"/> of whitespace-separated values (e.g.
/// <c>red 10%</c>, <c>to top right</c>, <c>circle at center</c>).
/// </para>
/// </summary>
public static class CssGradientParser
{
    public static bool TryParse(CssValue value, out CssGradient gradient)
    {
        // Idempotent: the animation interpolator emits typed CssGradient
        // intermediates; pass them straight through.
        if (value is CssGradient typed)
        {
            gradient = typed;
            return true;
        }
        gradient = null!;
        if (value is not CssFunctionValue fn)
        {
            return false;
        }

        return TryParseFunction(fn, out gradient);
    }

    public static bool TryParseFunction(CssFunctionValue fn, out CssGradient gradient)
    {
        gradient = null!;
        var name = fn.Name.ToLowerInvariant();
        var repeating = name.StartsWith("repeating-", StringComparison.Ordinal);
        var bare = repeating ? name["repeating-".Length..] : name;

        return bare switch
        {
            "linear-gradient" => TryParseLinear(SplitPrelude(fn.Arguments), repeating, out gradient),
            "radial-gradient" => TryParseRadial(SplitPrelude(fn.Arguments), repeating, out gradient),
            "conic-gradient" => TryParseConic(SplitPrelude(fn.Arguments), repeating, out gradient),
            _ => false,
        };
    }

    // CSS Images 4 §3. The interpolation method may precede or follow
    // the geometry within the first comma-separated argument.
    private static IReadOnlyList<CssValue> SplitPrelude(IReadOnlyList<CssValue> args)
    {
        if (args.Count == 0 || args[0] is not CssValueList { Values: { Count: >= 3 } tokens })
        {
            return args;
        }

        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i] is not CssKeyword { Name: "in" })
            {
                continue;
            }
            var count = i + 3 < tokens.Count && tokens[i + 3] is CssKeyword { Name: "hue" } ? 4 : 2;
            if (count == tokens.Count || (i > 0 && i + count != tokens.Count))
            {
                return args;
            }

            var split = new CssValue[args.Count + 1];
            split[0] = Section(tokens, i, count);
            split[1] = Section(tokens, i == 0 ? count : 0, tokens.Count - count);
            for (var n = 1; n < args.Count; n++)
            {
                split[n + 1] = args[n];
            }
            return split;
        }
        return args;

        static CssValue Section(IReadOnlyList<CssValue> values, int start, int length)
        {
            if (length == 1)
            {
                return values[start];
            }
            var items = new CssValue[length];
            for (var i = 0; i < length; i++)
            {
                items[i] = values[start + i];
            }
            return new CssValueList(items);
        }
    }

    private static bool TryParseLinear(IReadOnlyList<CssValue> args, bool repeating, out CssGradient gradient)
    {
        gradient = null!;
        if (args.Count == 0)
        {
            return false;
        }

        var idx = 0;

        TryParseInterpolationPrelude(args, ref idx, out var interp);

        CssGradientLine? line = null;

        // Next argument may be the gradient line: an <angle> or `to <side>`.
        if (idx < args.Count && TryParseLine(args[idx], out var parsedLine))
        {
            line = parsedLine;
            idx++;
        }

        if (!TryParseStops(args, idx, out var stops))
        {
            return false;
        }

        gradient = new CssGradient(CssGradientKind.Linear, repeating, stops, Line: line, Interpolation: interp);
        return true;
    }

    private static bool TryParseRadial(IReadOnlyList<CssValue> args, bool repeating, out CssGradient gradient)
    {
        gradient = null!;
        if (args.Count == 0)
        {
            return false;
        }

        var idx = 0;

        // CSS Color 4: optional `in <colorspace>` prelude.
        GradientInterpolationMethod? interp = null;
        TryParseInterpolationPrelude(args, ref idx, out interp);

        var shape = CssRadialShape.Default;
        BackgroundPosition? position = null;

        // `[<ending-shape> || <size>]? [at <position>]?` must consume its whole
        // argument when it is there; a stop list starts with a color.
        if (idx < args.Count && !LooksLikeColorStop(args[idx]))
        {
            if (!TryParseRadialPrelude(args[idx], out shape, out position))
            {
                return false;
            }

            idx++;
        }

        if (!TryParseStops(args, idx, out var stops))
        {
            return false;
        }

        gradient = new CssGradient(CssGradientKind.Radial, repeating, stops, Position: position, Interpolation: interp) { Shape = shape };
        return true;
    }

    private static bool TryParseConic(IReadOnlyList<CssValue> args, bool repeating, out CssGradient gradient)
    {
        gradient = null!;
        if (args.Count == 0)
        {
            return false;
        }

        var idx = 0;

        // CSS Color 4: optional `in <colorspace>` prelude (appears before `from`).
        GradientInterpolationMethod? interp = null;
        TryParseInterpolationPrelude(args, ref idx, out interp);

        // First remaining argument may be the conic prelude: `[from <angle>] [at <position>]`.
        // The `from` angle is stored on Line (clockwise from straight up) and the
        // `at` position on Position, mirroring the linear/radial value shape.
        CssGradientLine? line = null;
        BackgroundPosition? position = null;
        if (idx < args.Count && TryParseConicPrelude(args[idx], out line, out position))
        {
            idx++;
        }

        if (!TryParseStops(args, idx, out var stops))
        {
            return false;
        }

        gradient = new CssGradient(CssGradientKind.Conic, repeating, stops, Line: line, Position: position, Interpolation: interp);
        return true;
    }

    // --- CSS Color 4 §12.3 interpolation prelude: `in <colorspace> [<hue-method> hue]` ---

    /// <summary>
    /// Tries to parse a CSS Color 4 <c>in &lt;colorspace&gt; [&lt;hue-method&gt; hue]</c>
    /// prelude from <paramref name="args"/> starting at <paramref name="idx"/>.
    /// Advances <paramref name="idx"/> past the consumed arg(s) on success.
    /// The prelude is a single arg that starts with the keyword <c>in</c>.
    /// CSS Images 4 §3.1 — the interpolation method is the first optional part
    /// of a gradient function before the direction/stops.
    /// </summary>
    private static bool TryParseInterpolationPrelude(IReadOnlyList<CssValue> args, ref int idx, out GradientInterpolationMethod? method)
    {
        method = null;
        if (idx >= args.Count)
        {
            return false;
        }

        // The interp prelude is a whitespace-separated token list starting with `in`
        // inside a single comma-arg. It is either:
        //   CssKeyword("in") → single keyword arg (the colorspace must be next arg, unusual)
        //   CssValueList([in, colorspace, ...]) → most common form
        // CssValueParser splits on top-level commas, so `in oklch` arrives as one
        // CssValueList (or two separate scalar args if authored `in,oklch` — rare, skip).

        var arg = args[idx];

        IReadOnlyList<CssValue> tokens = arg switch
        {
            CssValueList list => list.Values,
            CssKeyword { Name: "in" } => [arg],
            _ => [],
        };

        if (tokens.Count == 0)
        {
            return false;
        }

        if (tokens[0] is not CssKeyword { Name: "in" })
        {
            return false;
        }

        if (tokens.Count < 2)
        {
            return false;
        }

        if (tokens[1] is not CssKeyword csKw)
        {
            return false;
        }

        if (!TryParseColorSpace(csKw.Name, out var cs))
        {
            return false;
        }

        // Optional hue interpolation method: `<method> hue` (two tokens: keyword + "hue").
        var hue = HueInterpolationMethod.Shorter;
        if (tokens.Count >= 4
            && tokens[2] is CssKeyword { Name: var hueName }
            && tokens[3] is CssKeyword { Name: "hue" }
            && TryParseHueMethod(hueName, out var hm))
        {
            hue = hm;
        }

        method = new GradientInterpolationMethod(cs, hue);
        idx++;
        return true;
    }

    private static bool TryParseColorSpace(string name, out GradientColorSpace cs)
    {
        cs = name switch
        {
            "srgb" => GradientColorSpace.Srgb,
            "srgb-linear" => GradientColorSpace.SrgbLinear,
            "oklab" => GradientColorSpace.Oklab,
            "oklch" => GradientColorSpace.Oklch,
            "hsl" => GradientColorSpace.Hsl,
            "hwb" => GradientColorSpace.Hwb,
            "lab" => GradientColorSpace.Lab,
            "lch" => GradientColorSpace.Lch,
            "display-p3" => GradientColorSpace.DisplayP3,
            "a98-rgb" => GradientColorSpace.A98Rgb,
            "prophoto-rgb" => GradientColorSpace.ProphotoRgb,
            "rec2020" => GradientColorSpace.Rec2020,
            "xyz-d50" => GradientColorSpace.XyzD50,
            "xyz-d65" or "xyz" => GradientColorSpace.XyzD65,
            _ => default,
        };
        return name is "srgb" or "srgb-linear" or "oklab" or "oklch" or "hsl" or "hwb"
            or "lab" or "lch" or "display-p3" or "a98-rgb" or "prophoto-rgb"
            or "rec2020" or "xyz-d50" or "xyz-d65" or "xyz";
    }

    private static bool TryParseHueMethod(string name, out HueInterpolationMethod hm)
    {
        hm = name switch
        {
            "shorter" => HueInterpolationMethod.Shorter,
            "longer" => HueInterpolationMethod.Longer,
            "increasing" => HueInterpolationMethod.Increasing,
            "decreasing" => HueInterpolationMethod.Decreasing,
            _ => default,
        };
        return name is "shorter" or "longer" or "increasing" or "decreasing";
    }

    private static bool TryParseConicPrelude(CssValue value, out CssGradientLine? line, out BackgroundPosition? position)
    {
        line = null;
        position = null;

        // A bare color (stop) is not a prelude.
        if (LooksLikeColorStop(value))
        {
            return false;
        }

        var tokens = value switch
        {
            CssValueList list => list.Values,
            _ => new[] { value },
        };

        var i = 0;
        var matched = false;

        if (i < tokens.Count && tokens[i] is CssKeyword { Name: "from" })
        {
            i++;
            if (i >= tokens.Count || !TryConicAngle(tokens[i], out var deg))
            {
                return false; // `from` with no angle is invalid syntax.
            }

            line = CssGradientLine.FromAngle(deg);
            i++;
            matched = true;
        }

        if (i < tokens.Count && tokens[i] is CssKeyword { Name: "at" })
        {
            if (!TryParseGradientPosition(tokens, i + 1, out var pos))
            {
                return false;
            }

            position = pos;
            i = tokens.Count;
            matched = true;
        }

        // Every prelude token must be consumed — a leftover token means this
        // wasn't a prelude we understand, so fail soft.
        return matched && i >= tokens.Count;
    }

    private static bool TryConicAngle(CssValue value, out double degrees)
    {
        switch (value)
        {
            case CssAngle a:
                degrees = a.InDegrees;
                return true;
            case CssNumber { Value: 0 }:
                degrees = 0;
                return true;
            default:
                degrees = 0;
                return false;
        }
    }

    // --- gradient line ---

    private static bool TryParseLine(CssValue value, out CssGradientLine line)
    {
        line = null!;
        switch (value)
        {
            case CssAngle angle:
                line = CssGradientLine.FromAngle(angle.InDegrees);
                return true;
            case CssNumber n when n.Value == 0:
                line = CssGradientLine.FromAngle(0);
                return true;
            case CssValueList list when IsToSide(list.Values, out var sx, out var sy):
                line = CssGradientLine.FromSide(sx, sy);
                return true;
            default:
                return false;
        }
    }

    private static bool IsToSide(IReadOnlyList<CssValue> values, out CssGradientSideX sx, out CssGradientSideY sy)
    {
        sx = CssGradientSideX.None;
        sy = CssGradientSideY.None;
        if (values.Count < 2)
        {
            return false;
        }

        if (values[0] is not CssKeyword { Name: "to" })
        {
            return false;
        }

        for (var i = 1; i < values.Count; i++)
        {
            if (values[i] is not CssKeyword kw)
            {
                return false;
            }

            switch (kw.Name)
            {
                case "left": sx = CssGradientSideX.Left; break;
                case "right": sx = CssGradientSideX.Right; break;
                case "top": sy = CssGradientSideY.Top; break;
                case "bottom": sy = CssGradientSideY.Bottom; break;
                default: return false;
            }
        }
        return sx != CssGradientSideX.None || sy != CssGradientSideY.None;
    }

    // --- radial prelude: shape / size / position ---

    /// <summary>
    /// [Spec] CSS Images 3 §3.2.1: <c>[&lt;ending-shape&gt; || &lt;size&gt;]?
    /// [at &lt;position&gt;]?</c>. A lone length is a circle and two
    /// length-percentages an ellipse; a circle takes neither a percentage nor
    /// two radii, and no radius is negative.
    /// </summary>
    private static bool TryParseRadialPrelude(CssValue value, out CssRadialShape shape, out BackgroundPosition? position)
    {
        shape = CssRadialShape.Default;
        position = null;
        IReadOnlyList<CssValue> tokens = value is CssValueList list ? list.Values : [value];

        bool? circle = null;
        CssRadialExtent? extent = null;
        var radii = new List<(LinearLengthPercentage Value, bool HasPercent)>(2);
        var i = 0;
        for (; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token is CssKeyword { Name: "at" })
            {
                break;
            }

            if (token is CssKeyword { Name: "circle" or "ellipse" } shapeKeyword && circle is null)
            {
                circle = shapeKeyword.Name == "circle";
                continue;
            }

            if (token is CssKeyword keyword && extent is null && radii.Count == 0 && TryParseExtent(keyword.Name, out var parsedExtent))
            {
                extent = parsedExtent;
                continue;
            }

            // The radii are one contiguous group.
            var contiguous = radii.Count == 0 || tokens[i - 1] is not CssKeyword;
            if (extent is null && radii.Count < 2 && contiguous
                && CssBackground.TryLength(token, out var radius)
                && radius.Px >= 0 && radius.Percent >= 0)
            {
                radii.Add((radius, radius.Percent != 0 || token is CssPercentage));
                continue;
            }

            return false;
        }

        if (i < tokens.Count)
        {
            if (!TryParseGradientPosition(tokens, i + 1, out var parsed))
            {
                return false;
            }

            position = parsed;
        }
        else if (circle is null && extent is null && radii.Count == 0)
        {
            return false;
        }

        switch (radii.Count)
        {
            case 1 when circle != false && !radii[0].HasPercent:
                shape = new CssRadialShape.Circle(radii[0].Value.Px);
                return true;
            case 1:
                return false;
            case 2 when circle != true:
                shape = new CssRadialShape.Ellipse(radii[0].Value, radii[1].Value);
                return true;
            case 2:
                return false;
        }

        var keywordExtent = extent ?? CssRadialExtent.FarthestCorner;
        shape = circle == true
            ? new CssRadialShape.CircleExtent(keywordExtent)
            : new CssRadialShape.EllipseExtent(keywordExtent);
        return true;
    }

    private static bool TryParseExtent(string name, out CssRadialExtent extent)
    {
        extent = name switch
        {
            "closest-side" => CssRadialExtent.ClosestSide,
            "closest-corner" => CssRadialExtent.ClosestCorner,
            "farthest-side" => CssRadialExtent.FarthestSide,
            _ => CssRadialExtent.FarthestCorner,
        };
        return name is "closest-side" or "closest-corner" or "farthest-side" or "farthest-corner";
    }

    /// <summary>
    /// [Spec] CSS Values 4 §9.5 <c>&lt;position&gt;</c>: one, two or four
    /// components. Unlike <c>&lt;bg-position&gt;</c> it has no three-value form.
    /// </summary>
    private static bool TryParseGradientPosition(IReadOnlyList<CssValue> tokens, int start, out BackgroundPosition position)
    {
        position = default;
        var count = tokens.Count - start;
        if (count is not (1 or 2 or 4))
        {
            return false;
        }

        var components = new CssValue[count];
        for (var i = 0; i < count; i++)
        {
            components[i] = tokens[start + i];
        }

        return CssBackground.TryParsePosition(components, out position);
    }

    // --- color stops ---

    private static bool TryParseStops(IReadOnlyList<CssValue> args, int start, out IReadOnlyList<CssColorStop> stops)
    {
        var result = new List<CssColorStop>(Math.Max(0, args.Count - start));
        for (var i = start; i < args.Count; i++)
        {
            if (!TryParseStop(args[i], result)
                || (result[^1].IsHint && (result.Count == 1 || result[^2].IsHint)))
            {
                return Fail(out stops);
            }
        }

        // CSS Images 4 §3.4 allows a single color stop. Each transition
        // hint still needs a color stop on either side.
        if (result.Count == 0 || result[^1].IsHint)
        {
            return Fail(out stops);
        }

        stops = result;
        return true;

        static bool Fail(out IReadOnlyList<CssColorStop> s)
        {
            s = [];
            return false;
        }
    }

    private static bool TryParseStop(CssValue arg, List<CssColorStop> into)
    {
        switch (arg)
        {
            case CssColor color:
                into.Add(new CssColorStop(color));
                return true;
            case CssValueList list:
                {
                    CssColor? color = null;
                    CssGradientStopPosition? firstPos = null;
                    CssGradientStopPosition? secondPos = null;
                    foreach (var item in list.Values)
                    {
                        switch (item)
                        {
                            case CssColor c when color is null:
                                color = c;
                                break;
                            // [Spec] CSS Values 4 §6.1: a unitless zero is a valid <length>.
                            case CssLength or CssPercentage or CssAngle or CssCalc or CssNumber { Value: 0 } when TryStopPosition(item, out var p):
                                if (firstPos is null)
                                {
                                    firstPos = p;
                                }
                                else
                                {
                                    secondPos = p;
                                }

                                break;
                            case CssLength:
                                // Relative-unit position we can't resolve at parse
                                // time — keep the stop but drop the position (auto).
                                break;
                            default:
                                return false;
                        }
                    }
                    if (color is null)
                    {
                        return false;
                    }
                    // CSS Images 4 two-position color-stop shorthand: `red 10% 40%`
                    // expands to two stops with the same color.
                    into.Add(new CssColorStop(color, firstPos));
                    if (secondPos is not null)
                    {
                        into.Add(new CssColorStop(color, secondPos));
                    }

                    return true;
                }
            // CSS Images 4 §3.4 — transition hint: a bare <percentage> or absolute
            // <length-percentage> between two color stops. The hint shifts the interpolation
            // midpoint toward or away from one of the surrounding stops.
            case CssPercentage or CssAngle or CssLength or CssCalc when TryStopPosition(arg, out var pos):
                into.Add(CssTransitionHint.Create(pos));
                return true;
            default:
                return false;
        }
    }

    private static bool TryStopPosition(CssValue value, out CssGradientStopPosition position)
    {
        switch (value)
        {
            case CssAngle ang:
                // Conic color-stop angle: a full turn (360deg) is 100% of the
                // gradient, so store it as the equivalent percentage.
                position = CssGradientStopPosition.Percent(ang.InDegrees / 360.0 * 100.0);
                return true;
            case var other when CssBackground.TryLength(other, out var offset):
                position = new CssGradientStopPosition(offset);
                return true;
            default:
                position = default;
                return false;
        }
    }

    private static bool LooksLikeColorStop(CssValue value)
        => value switch
        {
            CssColor => true,
            CssValueList list => list.Values.Count > 0 && list.Values[0] is CssColor,
            _ => false,
        };
}
