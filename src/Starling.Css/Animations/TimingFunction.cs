using Starling.Css.Values;

namespace Starling.Css.Animations;

/// <summary>
/// CSS Easing timing functions. <see cref="Evaluate(double)"/> maps a linear
/// progress value to an eased progress, which the
/// transition / animation engine then feeds back into per-property
/// interpolation. The five named curves (`ease`, `linear`,
/// `ease-in`/`out`/`in-out`) plus `cubic-bezier(x1, y1, x2, y2)` and
/// `steps(n, jumpterm)` are supported.
/// </summary>
public abstract partial record TimingFunction
{
    public static TimingFunction Linear { get; } = new LinearTimingFunction();

    // Spec defaults: CSS Easing 1 §3.1 — keyword to cubic-bezier mapping.
    public static TimingFunction Ease { get; } = new CubicBezierTimingFunction(0.25, 0.1, 0.25, 1.0);
    public static TimingFunction EaseIn { get; } = new CubicBezierTimingFunction(0.42, 0.0, 1.0, 1.0);
    public static TimingFunction EaseOut { get; } = new CubicBezierTimingFunction(0.0, 0.0, 0.58, 1.0);
    public static TimingFunction EaseInOut { get; } = new CubicBezierTimingFunction(0.42, 0.0, 0.58, 1.0);

    /// <summary>Evaluate eased progress. A preceding easing can extrapolate beyond [0, 1].</summary>
    public abstract double Evaluate(double t);

    internal virtual double Evaluate(double t, bool before) => Evaluate(t);

    /// <summary>
    /// Parse a <see cref="CssValue"/> in the position of
    /// <c>transition-timing-function</c>. Returns <see cref="Ease"/> if the
    /// value cannot be interpreted — matches the spec's "compute the initial
    /// value" fallback for invalid declarations.
    /// </summary>
    public static TimingFunction FromCss(CssValue? value)
    {
        switch (value)
        {
            case CssKeyword k:
                return k.Name.ToLowerInvariant() switch
                {
                    "linear" => Linear,
                    "ease" => Ease,
                    "ease-in" => EaseIn,
                    "ease-out" => EaseOut,
                    "ease-in-out" => EaseInOut,
                    // step-start / step-end are shorthand for steps(1, jump-start|jump-end)
                    "step-start" => new StepsTimingFunction(1, StepPosition.JumpStart),
                    "step-end" => new StepsTimingFunction(1, StepPosition.JumpEnd),
                    _ => Ease,
                };

            case CssFunctionValue f when string.Equals(f.Name, "cubic-bezier", StringComparison.OrdinalIgnoreCase):
                if (f.Arguments.Count == 4
                    && TryAsNumber(f.Arguments[0], out var x1)
                    && TryAsNumber(f.Arguments[1], out var y1)
                    && TryAsNumber(f.Arguments[2], out var x2)
                    && TryAsNumber(f.Arguments[3], out var y2))
                {
                    // Computed math values clamp to the control-point range.
                    x1 = Math.Clamp(x1, 0.0, 1.0);
                    x2 = Math.Clamp(x2, 0.0, 1.0);
                    return new CubicBezierTimingFunction(x1, y1, x2, y2);
                }
                return Ease;

            case CssFunctionValue f when string.Equals(f.Name, "steps", StringComparison.OrdinalIgnoreCase):
                if (f.Arguments.Count >= 1 && TryAsNumber(f.Arguments[0], out var n))
                {
                    var pos = StepPosition.JumpEnd;
                    if (f.Arguments.Count >= 2 && f.Arguments[1] is CssKeyword posKw)
                    {
                        pos = posKw.Name.ToLowerInvariant() switch
                        {
                            "jump-start" or "start" => StepPosition.JumpStart,
                            "jump-end" or "end" => StepPosition.JumpEnd,
                            "jump-none" => StepPosition.JumpNone,
                            "jump-both" => StepPosition.JumpBoth,
                            _ => StepPosition.JumpEnd,
                        };
                    }
                    var minimum = pos == StepPosition.JumpNone ? 2 : 1;
                    var count = (int)Math.Clamp(Math.Floor(n + 0.5), minimum, int.MaxValue);
                    return new StepsTimingFunction(count, pos);
                }
                return Ease;

            case CssFunctionValue f when string.Equals(f.Name, "linear", StringComparison.OrdinalIgnoreCase):
                {
                    var points = ParseLinearStops(f.Arguments);
                    return points is { Count: >= 2 } ? new LinearEasingFunction(points) : Linear;
                }
        }
        return Ease;
    }

    // CSS Easing §2.2.1. Each stop has one output and up to two input
    // positions. The percentages form a group on either side of the output.
    private static List<(double Input, double Output)>? ParseLinearStops(IReadOnlyList<CssValue> args)
    {
        if (args.Count < 2)
        {
            return null;
        }

        var points = new List<(double Input, double Output)>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case CssNumber output:
                    points.Add((double.NaN, NumberOrZero(output)));
                    break;
                case CssValueList { Values: [CssNumber output, CssPercentage input] }:
                    points.Add((input.Value / 100, NumberOrZero(output)));
                    break;
                case CssValueList { Values: [CssPercentage input, CssNumber output] }:
                    points.Add((input.Value / 100, NumberOrZero(output)));
                    break;
                case CssValueList { Values: [CssNumber output, CssPercentage first, CssPercentage second] }:
                    points.Add((first.Value / 100, NumberOrZero(output)));
                    points.Add((second.Value / 100, NumberOrZero(output)));
                    break;
                case CssValueList { Values: [CssPercentage first, CssPercentage second, CssNumber output] }:
                    points.Add((first.Value / 100, NumberOrZero(output)));
                    points.Add((second.Value / 100, NumberOrZero(output)));
                    break;
                default:
                    return null;
            }
        }

        Span<double> positions = points.Count <= 64 ? stackalloc double[points.Count] : new double[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            positions[i] = points[i].Input;
        }
        DistributePositions(positions);
        for (var i = 0; i < points.Count; i++)
        {
            points[i] = (positions[i], points[i].Output);
        }
        return points;

        static double NumberOrZero(CssNumber number) => double.IsNaN(number.Value) ? 0 : number.Value;
    }

    private static void DistributePositions(Span<double> positions)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryAnimationSample(positions, 5))
        {
            return;
        }
#endif
        if (double.IsNaN(positions[0]))
        {
            positions[0] = 0;
        }
        if (double.IsNaN(positions[^1]))
        {
            positions[^1] = 1;
        }

        var left = 0;
        for (var right = 1; right < positions.Length; right++)
        {
            if (double.IsNaN(positions[right]))
            {
                continue;
            }
            var lo = positions[left];
            var hi = Math.Max(lo, positions[right]);
            positions[right] = hi;
            for (var i = left + 1; i < right; i++)
            {
                positions[i] = lo + (hi - lo) * (i - left) / (right - left);
            }
            left = right;
        }
    }

    private static bool TryAsNumber(CssValue v, out double n)
    {
        switch (v)
        {
            case CssNumber num: n = num.Value; return true;
            case CssPercentage pct: n = pct.Value / 100.0; return true;
            default: n = 0; return false;
        }
    }
}

internal sealed record LinearTimingFunction : TimingFunction
{
    public override double Evaluate(double t) => t;
}

/// <summary>
/// CSS Easing 2 §2.2 <c>linear()</c> — a piecewise-linear easing defined by
/// (input, output) control points. <see cref="Evaluate(double)"/> finds the segment
/// bracketing the input progress and linearly interpolates the output (a
/// zero-width input segment is a discontinuity that jumps to the later output).
/// </summary>
public sealed record LinearEasingFunction : TimingFunction
{
    private readonly IReadOnlyList<(double Input, double Output)> _points;

    public LinearEasingFunction(IReadOnlyList<(double Input, double Output)> points) => _points = points;

    /// <summary>The control points, with every input position resolved.</summary>
    public IReadOnlyList<(double Input, double Output)> Points => _points;

    public override double Evaluate(double t) => Evaluate(t, before: false);

    internal override double Evaluate(double t, bool before)
    {
        var count = _points.Count;
        if (count == 0)
        {
            return t;
        }
        if (count == 1 || (before && t == _points[0].Input))
        {
            return _points[0].Output;
        }

        // CSS Easing 2 §2.2. At a discontinuity use the last matching
        // control point. Beyond the stops, extend the nearest segment.
        var right = 0;
        while (right < count && _points[right].Input <= t)
        {
            right++;
        }

        if (right > 0 && _points[right - 1].Input == t)
        {
            return _points[right - 1].Output;
        }

        right = Math.Clamp(right, 1, count - 1);
        var a = _points[right - 1];
        var b = _points[right];
        if (a.Input == b.Input)
        {
            return t < a.Input ? a.Output : b.Output;
        }

        var fraction = (t - a.Input) / (b.Input - a.Input);
        return a.Output + fraction * (b.Output - a.Output);
    }

    // Records compare by value; compare the control points element-wise.
    public bool Equals(LinearEasingFunction? other)
        => other is not null && _points.SequenceEqual(other._points);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var p in _points)
        {
            hash.Add(p);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// CSS Easing 1 §2 cubic-bezier. The parametric curve <c>B(s)</c> traces
/// <c>(x(s), y(s))</c> with control points <c>(0,0), (x1,y1), (x2,y2), (1,1)</c>.
/// We need <c>y</c> as a function of <c>x</c>; solve <c>x(s) = t</c> for
/// parameter <c>s</c> by Newton-Raphson with a bisection fallback when the
/// derivative is too small (matches Blink/WebKit's <c>UnitBezier</c>).
/// </summary>
public sealed record CubicBezierTimingFunction(double X1, double Y1, double X2, double Y2) : TimingFunction
{
    public override double Evaluate(double t)
    {
        if (t is 0 or 1)
        {
            return t;
        }

#if STARLING_BLOOD_ENGINE
        Span<double> sample = stackalloc double[] { t, X1, Y1, X2, Y2 };
        if (Starling.Codecs.BloodNative.TryAnimationSample(sample, 1))
        {
            return sample[0];
        }
#endif
        // A coincident control point has no slope, so try the next one.
        // True vertical tangents hold the endpoint for out-of-range input.
        if (t < 0)
        {
            return X1 > 0 ? t * Y1 / X1 : Y1 == 0 && X2 > 0 ? t * Y2 / X2 : 0;
        }
        if (t > 1)
        {
            return X2 < 1 ? 1 + (t - 1) * (1 - Y2) / (1 - X2)
                : Y2 == 1 && X1 < 1 ? 1 + (t - 1) * (1 - Y1) / (1 - X1) : 1;
        }

        return SampleCurveY(SolveCurveX(t));
    }

    private double SolveCurveX(double x)
    {
        // Keep the root bracketed. On a flat part of the curve a small
        // x error alone does not bound the error in the result.
        double lo = 0, hi = 1;
        var s = x;
        for (var i = 0; i < 56; i++)
        {
            var error = SampleCurveX(s) - x;
            if (error == 0 || hi - lo < 1e-13)
            {
                break;
            }
            if (error < 0)
            {
                lo = s;
            }
            else
            {
                hi = s;
            }

            var slope = SampleCurveDerivativeX(s);
            if (i < 8 && slope > 1e-12)
            {
                var delta = error / slope;
                if (Math.Abs(delta) < 1e-13)
                {
                    break;
                }

                var next = s - delta;
                if (next > lo && next < hi)
                {
                    s = next;
                    continue;
                }
            }

            s = (lo + hi) * 0.5;
        }
        return s;
    }

    // For the cubic Bezier with endpoints (0,0) and (1,1), the polynomial
    // coefficients simplify to: cx = 3*X1, bx = 3*(X2-X1) - cx, ax = 1 - cx - bx.
    // Returning B(s) = ((ax*s + bx)*s + cx)*s is Horner's form.
    private double SampleCurveX(double s)
    {
        var cx = 3 * X1;
        var bx = 3 * (X2 - X1) - cx;
        var ax = 1 - cx - bx;
        return ((ax * s + bx) * s + cx) * s;
    }

    private double SampleCurveY(double s)
    {
        var cy = 3 * Y1;
        var by = 3 * (Y2 - Y1) - cy;
        var ay = 1 - cy - by;
        return ((ay * s + by) * s + cy) * s;
    }

    private double SampleCurveDerivativeX(double s)
    {
        var cx = 3 * X1;
        var bx = 3 * (X2 - X1) - cx;
        var ax = 1 - cx - bx;
        return (3 * ax * s + 2 * bx) * s + cx;
    }
}

/// <summary>
/// CSS Easing 1 §3.3 step-position values. Names match the spec; the legacy
/// keywords <c>start</c>/<c>end</c> are aliased to <c>JumpStart</c>/<c>JumpEnd</c>
/// at parse time.
/// </summary>
public enum StepPosition { JumpStart, JumpEnd, JumpNone, JumpBoth }

/// <summary>
/// <c>steps(n, position)</c> — quantises progress to <paramref name="StepCount"/>
/// discrete output levels per the spec table in §3.3. <c>jump-start</c>
/// outputs 1/n at t=0; <c>jump-end</c> outputs 0; <c>jump-none</c> only emits
/// n-1 levels with the final level reached just before t=1; <c>jump-both</c>
/// emits n+1 levels including both 0 and 1.
/// </summary>
public sealed record StepsTimingFunction(int StepCount, StepPosition Position) : TimingFunction
{
    public override double Evaluate(double t) => Evaluate(t, before: false);

    internal override double Evaluate(double t, bool before)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> sample = stackalloc double[] { t, StepCount, (int)Position, before ? 1 : 0 };
        if (Starling.Codecs.BloodNative.TryAnimationSample(sample, 2))
        {
            return sample[0];
        }
#endif
        var n = Math.Max(1, StepCount);
        var scaled = t * n;
        var step = Math.Floor(scaled);
        if (Position is StepPosition.JumpStart or StepPosition.JumpBoth)
        {
            step++;
        }

        if (before && double.IsInteger(scaled))
        {
            step--;
        }

        if (t >= 0 && step < 0)
        {
            step = 0;
        }

        var divisor = Position == StepPosition.JumpBoth ? n + 1.0
            : Position == StepPosition.JumpNone ? Math.Max(1, n - 1)
            : n;
        if (t <= 1 && step > divisor)
        {
            step = divisor;
        }

        return step / divisor;
    }
}
