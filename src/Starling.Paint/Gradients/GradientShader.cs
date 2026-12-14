// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Paint.Gradients;

/// <summary>
/// Evaluates a CSS gradient (CSS Images 3 §3, CSS Images 4 §3) at a point of
/// its image, the gradient box of <see cref="Width"/> by <see cref="Height"/>
/// CSS px. The colors along the gradient line are baked once into a ramp of
/// premultiplied samples, about one per device pixel of the line.
/// </summary>
internal sealed class GradientShader
{
    private const int MaxRampSize = 4096;

    // The "arbitrary very small number" of the degenerate radial cases, in CSS px.
    private const double DegenerateRadius = 1e-6;

    private readonly CssGradientKind _kind;
    private readonly bool _repeating;

    // Linear: the start point and the unit direction scaled by 1 / line length.
    // Radial: the centre and 1 / radius per axis. Conic: the centre and start angle.
    private readonly double _x0;
    private readonly double _y0;
    private readonly double _ax;
    private readonly double _ay;
    private readonly double _fromTurns;

    private readonly double _first;
    private readonly double _span;
    private readonly PremultipliedColor[] _ramp;

    // The colors before the first stop and after the last, which differ from
    // the ramp ends when stops share the end positions.
    private readonly PremultipliedColor _before;
    private readonly PremultipliedColor _after;

    // Conic only: whether samples are box-filtered along the arc, the turns
    // one device pixel spans at a radius of 1 CSS px, and the running sums of
    // the ramp, four channels per entry.
    private readonly bool _filtersArc;
    private readonly double _pixelTurns;
    private readonly double[] _prefix = [];

    // Conic only: _jumps[i] counts the color jumps between ramp entries before
    // entry i. A footprint that spans no jump averages to its centre color, so
    // only footprints across a jump, an end of the stops or the seam are filtered.
    private readonly int[]? _jumps;

    // Conic only: the stop integral at turn 0, and the integral over a whole turn.
    private readonly double[] _turnOrigin = new double[4];
    private readonly double[] _turnTotal = new double[4];

    private GradientShader(CssGradientKind kind, bool repeating, double x0, double y0, double ax, double ay, double fromTurns,
        double first, double span, PremultipliedColor[] ramp, (PremultipliedColor Before, PremultipliedColor After) ends,
        double width, double height, double deviceScale)
    {
        _kind = kind;
        _repeating = repeating;
        _x0 = x0;
        _y0 = y0;
        _ax = ax;
        _ay = ay;
        _fromTurns = fromTurns;
        _first = first;
        _span = span;
        _ramp = ramp;
        (_before, _after) = ends;
        Width = width;
        Height = height;
        // A one-color ramp (a repeating gradient of no length) has no edges.
        if (kind == CssGradientKind.Conic && ramp.Length > 1)
        {
            _filtersArc = true;
            _pixelTurns = 1 / (Math.Max(1e-6, deviceScale) * 2 * Math.PI);
            if (span > 0)
            {
                _prefix = PrefixSums(ramp);
                _jumps = JumpCounts(ramp);
                StopIntegral(-_first / _span, _turnOrigin);
            }

            OneTurnIntegral(1, _turnTotal);
        }
    }

    /// <summary>Width in CSS px of the gradient box.</summary>
    public double Width { get; }

    /// <summary>Height in CSS px of the gradient box.</summary>
    public double Height { get; }

    internal GradientRamp ExportRamp()
    {
        // Guard texels preserve the outside colors even for coincident stops.
        var rgba = new byte[(_ramp.Length + 2) * 4];
        Write(0, _before);
        for (int i = 0; i < _ramp.Length; i++)
        {
            Write(i + 1, _ramp[i]);
        }

        Write(_ramp.Length + 1, _after);
        return new GradientRamp((_x0, _y0), (_ax, _ay), _fromTurns, _first, _span, rgba);

        void Write(int i, PremultipliedColor color)
        {
            rgba[i * 4] = (byte)MathF.Round(color.R * 255);
            rgba[i * 4 + 1] = (byte)MathF.Round(color.G * 255);
            rgba[i * 4 + 2] = (byte)MathF.Round(color.B * 255);
            rgba[i * 4 + 3] = (byte)MathF.Round(color.A * 255);
        }
    }

    /// <summary>
    /// Prepares <paramref name="gradient"/> for a gradient box of
    /// <paramref name="width"/> by <paramref name="height"/> CSS px painted at
    /// <paramref name="deviceScale"/> device pixels per CSS px. Returns null
    /// when the box is empty or the gradient has fewer than two color stops.
    /// </summary>
    public static GradientShader? Create(CssGradient gradient, double width, double height, double deviceScale)
    {
        if (!(width > 0) || !(height > 0) || gradient.Stops.Count(static s => !s.IsHint) < 2)
        {
            return null;
        }

        double x0, y0, ax, ay, fromTurns = 0, lineLength, rate;
        switch (gradient.Kind)
        {
            case CssGradientKind.Linear:
                {
                    // CSS Images 3 §3.1.1: the gradient line passes through the
                    // centre, and its length makes the corners in the gradient
                    // direction touch the 0% and 100% lines.
                    var angle = LinearAngle(gradient.Line, width, height) * Math.PI / 180;
                    var dx = Math.Sin(angle);
                    var dy = -Math.Cos(angle);
                    lineLength = Math.Abs(width * dx) + Math.Abs(height * dy);
                    x0 = (width / 2) - (dx * lineLength / 2);
                    y0 = (height / 2) - (dy * lineLength / 2);
                    ax = dx / lineLength;
                    ay = dy / lineLength;
                    rate = 1 / lineLength;
                    break;
                }

            case CssGradientKind.Radial:
                {
                    (x0, y0) = Center(gradient.Position, width, height);
                    var (rx, ry) = RadialRadii(gradient.Shape, x0, y0, width, height);

                    // [Spec] CSS Images 3 §3.2.3: a zero-radius circle stays a
                    // tiny circle; a zero-width ending shape becomes a very
                    // narrow, very tall ellipse, and a zero-height one a very
                    // wide, very flat ellipse.
                    if (rx <= 0 && ry <= 0 && gradient.Shape is CssRadialShape.Circle or CssRadialShape.CircleExtent)
                    {
                        (rx, ry) = (DegenerateRadius, DegenerateRadius);
                    }
                    else if (rx <= 0)
                    {
                        (rx, ry) = (DegenerateRadius, 1 / DegenerateRadius);
                    }
                    else if (ry <= 0)
                    {
                        (rx, ry) = (1 / DegenerateRadius, DegenerateRadius);
                    }

                    lineLength = rx;
                    ax = 1 / rx;
                    ay = 1 / ry;
                    rate = Math.Max(ax, ay);
                    break;
                }

            default:
                {
                    (x0, y0) = Center(gradient.Position, width, height);
                    ax = 0;
                    ay = 0;
                    fromTurns = (gradient.Line?.AngleDegrees ?? 0) / 360;
                    lineLength = Math.PI * Math.Max(width, height);
                    rate = 0;
                    break;
                }
        }

        var positions = ResolveStopPositions(gradient.Stops, gradient.Kind == CssGradientKind.Conic ? 1 : lineLength);
        var first = positions[FirstReal(gradient.Stops)];
        var last = positions[LastReal(gradient.Stops)];
        var span = last - first;
        var space = gradient.Interpolation?.ColorSpace ?? GradientColorSpace.Srgb;
        var hue = gradient.Interpolation?.HueMethod ?? HueInterpolationMethod.Shorter;
        var stops = PrepareStops(gradient.Stops, positions, space);

        PremultipliedColor[] ramp;
        // [Spec] CSS Images 3 §3.5.1: a repeating gradient whose stops are
        // closer than a device pixel paints its average color. Conic stops
        // are angles, so only their zero-length case applies.
        var unrenderable = gradient.Repeating && rate > 0 && span / rate * Math.Max(1, deviceScale) < 1;
        if (!(span > 1e-9) || unrenderable)
        {
            // A plain gradient with no length switches from the first to the
            // last color.
            ramp = gradient.Repeating ? [Average(stops, space)] : [stops[0].ToSrgb(space), stops[^1].ToSrgb(space)];
            span = 0;
        }
        else
        {
            var size = (int)Math.Clamp(Math.Ceiling(span * lineLength * Math.Max(1, deviceScale)) + 1, 2, MaxRampSize);
            ramp = new PremultipliedColor[size];
            for (var i = 0; i < size; i++)
            {
                ramp[i] = SampleStops(stops, first + (span * i / (size - 1)), space, hue);
            }
        }

        return new GradientShader(gradient.Kind, gradient.Repeating, x0, y0, ax, ay, fromTurns, first, span, ramp,
            (stops[0].ToSrgb(space), stops[^1].ToSrgb(space)), width, height, Math.Max(1, deviceScale));
    }

    /// <summary>The premultiplied color at (<paramref name="x"/>, <paramref name="y"/>) CSS px from the box origin.</summary>
    public PremultipliedColor Sample(double x, double y)
    {
        double t;
        switch (_kind)
        {
            case CssGradientKind.Linear:
                t = ((x - _x0) * _ax) + ((y - _y0) * _ay);
                break;
            case CssGradientKind.Radial:
                {
                    var dx = (x - _x0) * _ax;
                    var dy = (y - _y0) * _ay;
                    t = double.IsNaN(dx) || double.IsNaN(dy) ? double.PositiveInfinity : Math.Sqrt((dx * dx) + (dy * dy));
                    break;
                }

            default:
                {
                    var dx = x - _x0;
                    var dy = y - _y0;
                    t = Turns(dx, -dy) - _fromTurns;
                    t -= Math.Floor(t);
                    if (_filtersArc)
                    {
                        var footprint = _pixelTurns / Math.Sqrt((dx * dx) + (dy * dy));
                        if (!SpansNoJump(t, footprint))
                        {
                            return ConicCoverage(t, footprint);
                        }
                    }

                    break;
                }
        }

        if (_span == 0)
        {
            return _ramp.Length == 1 || t < _first ? _ramp[0] : _ramp[^1];
        }

        var u = (t - _first) / _span;
        if (_repeating)
        {
            u -= Math.Floor(u);
        }
        else if (u < 0)
        {
            return _before;
        }
        else if (u > 1)
        {
            return _after;
        }

        return _ramp[(int)((u * (_ramp.Length - 1)) + 0.5)];
    }

    // Whether the turns t ± half of width lie within one turn and one period
    // of the stops and cross no color jump.
    private bool SpansNoJump(double t, double width)
    {
        if (_jumps is not { } jumps || !(width < 1))
        {
            return false;
        }

        var lo = t - (width / 2);
        var hi = t + (width / 2);
        if (lo < 0 || hi >= 1)
        {
            return false;
        }

        var ulo = (lo - _first) / _span;
        var uhi = (hi - _first) / _span;
        if (_repeating)
        {
            var period = Math.Floor(ulo);
            if (Math.Floor(uhi) != period)
            {
                return false;
            }

            ulo -= period;
            uhi -= period;
        }
        else if (uhi < 0 || ulo > 1)
        {
            return true;
        }
        else if (ulo < 0 || uhi > 1)
        {
            return false;
        }

        var steps = _ramp.Length - 1;
        return jumps[(int)((uhi * steps) + 0.5)] == jumps[(int)((ulo * steps) + 0.5)];
    }

    // _jumps of a ramp: neighbours that differ by more than two 8-bit levels
    // in any channel count as a jump.
    private static int[] JumpCounts(PremultipliedColor[] ramp)
    {
        const float Threshold = 2f / 255;
        var counts = new int[ramp.Length];
        for (var i = 1; i < ramp.Length; i++)
        {
            var (a, b) = (ramp[i - 1], ramp[i]);
            var jump = Math.Abs(a.R - b.R) > Threshold || Math.Abs(a.G - b.G) > Threshold
                || Math.Abs(a.B - b.B) > Threshold || Math.Abs(a.A - b.A) > Threshold;
            counts[i] = counts[i - 1] + (jump ? 1 : 0);
        }

        return counts;
    }

    /// <summary>
    /// The angle of (<paramref name="y"/>, <paramref name="x"/>) in turns, in
    /// (-0.5, 0.5], as <c>Math.Atan2(y, x) / 2π</c> within 2e-6 turns.
    /// </summary>
    internal static double Turns(double y, double x)
    {
        var ax = Math.Abs(x);
        var ay = Math.Abs(y);
        var max = Math.Max(ax, ay);
        if (max == 0)
        {
            return 0;
        }

        // Minimax odd polynomial for atan on [0, 1].
        var z = Math.Min(ax, ay) / max;
        var z2 = z * z;
        var a = z * (0.99997726 + (z2 * (-0.33262347 + (z2 * (0.19354346 + (z2 * (-0.11643287 + (z2 * (0.05265332 + (z2 * -0.01172120))))))))));
        if (ay > ax)
        {
            a = (Math.PI / 2) - a;
        }

        if (x < 0)
        {
            a = Math.PI - a;
        }

        return (y < 0 ? -a : a) / (2 * Math.PI);
    }

    /// <summary>
    /// The mean color over the turns <paramref name="t"/> ± half of
    /// <paramref name="width"/>: the arc one device pixel covers at the
    /// sample's radius. Box-filtering along the arc antialiases hard stops
    /// and the seam at the start angle, and leaves smooth stretches as they are.
    /// </summary>
    private PremultipliedColor ConicCoverage(double t, double width)
    {
        if (!(width < 1))
        {
            width = 1;
        }

        var lo = t - (width / 2);
        var hi = t + (width / 2);
        Span<double> a = stackalloc double[4];
        Span<double> b = stackalloc double[4];
        TurnIntegral(lo, a);
        TurnIntegral(hi, b);
        var inverse = 1 / width;
        return new PremultipliedColor(
            (float)((b[0] - a[0]) * inverse),
            (float)((b[1] - a[1]) * inverse),
            (float)((b[2] - a[2]) * inverse),
            (float)((b[3] - a[3]) * inverse));
    }

    // The integral of the conic color from turn 0 to turn t, which may lie
    // outside one turn: the color repeats every turn.
    private void TurnIntegral(double t, Span<double> into)
    {
        var turns = Math.Floor(t);
        OneTurnIntegral(t - turns, into);
        for (var c = 0; c < 4; c++)
        {
            into[c] += turns * _turnTotal[c];
        }
    }

    // The integral of the conic color over [0, s] for s in [0, 1].
    private void OneTurnIntegral(double s, Span<double> into)
    {
        if (_span == 0)
        {
            // The first color up to the stop position, the last after it.
            var edge = Math.Clamp(_first, 0, 1);
            var before = Math.Min(s, edge);
            var after = Math.Max(0, s - edge);
            var (first, last) = (_ramp[0], _ramp[^1]);
            into[0] = (first.R * before) + (last.R * after);
            into[1] = (first.G * before) + (last.G * after);
            into[2] = (first.B * before) + (last.B * after);
            into[3] = (first.A * before) + (last.A * after);
            return;
        }

        StopIntegral((s - _first) / _span, into);
        for (var c = 0; c < 4; c++)
        {
            into[c] = (into[c] - _turnOrigin[c]) * _span;
        }
    }

    // The integral of the ramp color over [0, u] in units of the stop span,
    // holding the end colors outside it or repeating it.
    private void StopIntegral(double u, Span<double> into)
    {
        if (_repeating)
        {
            var periods = Math.Floor(u);
            RampIntegral(1, into);
            Span<double> part = stackalloc double[4];
            RampIntegral(u - periods, part);
            for (var c = 0; c < 4; c++)
            {
                into[c] = (periods * into[c]) + part[c];
            }

            return;
        }

        if (u < 0)
        {
            Load(_before, into, u);
            return;
        }

        if (u > 1)
        {
            RampIntegral(1, into);
            var last = _after;
            var extra = u - 1;
            into[0] += last.R * extra;
            into[1] += last.G * extra;
            into[2] += last.B * extra;
            into[3] += last.A * extra;
            return;
        }

        RampIntegral(u, into);

        static void Load(PremultipliedColor color, Span<double> into, double scale)
        {
            into[0] = color.R * scale;
            into[1] = color.G * scale;
            into[2] = color.B * scale;
            into[3] = color.A * scale;
        }
    }

    // The integral over [0, u], u in [0, 1], of the ramp read as nearest
    // sample: sample i covers u within half a step of i / (n - 1).
    private void RampIntegral(double u, Span<double> into)
    {
        var steps = _ramp.Length - 1;
        var x = (u * steps) + 0.5;
        var i = Math.Min((int)x, steps);
        var f = x - i;
        var prefix = _prefix;
        var sample = _ramp[i];
        var first = _ramp[0];
        into[0] = (prefix[(i * 4) + 0] + (f * sample.R) - (0.5 * first.R)) / steps;
        into[1] = (prefix[(i * 4) + 1] + (f * sample.G) - (0.5 * first.G)) / steps;
        into[2] = (prefix[(i * 4) + 2] + (f * sample.B) - (0.5 * first.B)) / steps;
        into[3] = (prefix[(i * 4) + 3] + (f * sample.A) - (0.5 * first.A)) / steps;
    }

    // prefix[i * 4 + c] is the sum of channel c over ramp[0..i).
    private static double[] PrefixSums(PremultipliedColor[] ramp)
    {
        var prefix = new double[(ramp.Length + 1) * 4];
        for (var i = 0; i < ramp.Length; i++)
        {
            var o = i * 4;
            prefix[o + 4] = prefix[o] + ramp[i].R;
            prefix[o + 5] = prefix[o + 1] + ramp[i].G;
            prefix[o + 6] = prefix[o + 2] + ramp[i].B;
            prefix[o + 7] = prefix[o + 3] + ramp[i].A;
        }

        return prefix;
    }

    /// <summary>
    /// The gradient angle in degrees clockwise from "to top". CSS Images 3
    /// §3.1.1: a corner keyword angles the line so the 50% line joins the two
    /// neighbouring corners.
    /// </summary>
    private static double LinearAngle(CssGradientLine? line, double width, double height)
    {
        if (line is null)
        {
            return 180;
        }

        if (line.AngleDegrees is { } angle)
        {
            return angle;
        }

        if (line.SideX == CssGradientSideX.None || line.SideY == CssGradientSideY.None)
        {
            return line.ToDegrees(width, height);
        }

        var corner = Math.Atan2(height, width) * 180 / Math.PI;
        return (line.SideX, line.SideY) switch
        {
            (CssGradientSideX.Right, CssGradientSideY.Top) => corner,
            (CssGradientSideX.Right, CssGradientSideY.Bottom) => 180 - corner,
            (CssGradientSideX.Left, CssGradientSideY.Bottom) => 180 + corner,
            _ => 360 - corner,
        };
    }

    private static (double X, double Y) Center(BackgroundPosition? position, double width, double height)
        => position is { } p ? (p.X.Resolve(width, 0), p.Y.Resolve(height, 0)) : (width / 2, height / 2);

    // [Spec] CSS Images 3 §3.2.2: the radii of the ending shape.
    private static (double Rx, double Ry) RadialRadii(CssRadialShape shape, double cx, double cy, double width, double height)
    {
        var left = Math.Abs(cx);
        var right = Math.Abs(width - cx);
        var top = Math.Abs(cy);
        var bottom = Math.Abs(height - cy);
        var closeX = Math.Min(left, right);
        var closeY = Math.Min(top, bottom);
        var farX = Math.Max(left, right);
        var farY = Math.Max(top, bottom);
        switch (shape)
        {
            case CssRadialShape.Circle circle:
                return (circle.Radius, circle.Radius);

            case CssRadialShape.Ellipse ellipse:
                return (Math.Max(0, ellipse.RadiusX.Resolve(width)), Math.Max(0, ellipse.RadiusY.Resolve(height)));

            case CssRadialShape.CircleExtent { Extent: var extent }:
                {
                    var r = extent switch
                    {
                        CssRadialExtent.ClosestSide => Math.Min(closeX, closeY),
                        CssRadialExtent.FarthestSide => Math.Max(farX, farY),
                        CssRadialExtent.ClosestCorner => Math.Sqrt((closeX * closeX) + (closeY * closeY)),
                        _ => Math.Sqrt((farX * farX) + (farY * farY)),
                    };
                    return (r, r);
                }

            case CssRadialShape.EllipseExtent { Extent: var extent }:
                return extent switch
                {
                    CssRadialExtent.ClosestSide => (closeX, closeY),
                    CssRadialExtent.FarthestSide => (farX, farY),
                    CssRadialExtent.ClosestCorner => CornerEllipse(closeX, closeY),
                    _ => CornerEllipse(farX, farY),
                };

            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }

        // The ellipse through the corner at (dx, dy) with the aspect ratio of
        // the matching side ellipse.
        static (double, double) CornerEllipse(double dx, double dy)
        {
            if (dx <= 0 || dy <= 0)
            {
                return (dx * Math.Sqrt(2), dy * Math.Sqrt(2));
            }

            var rx = dx * Math.Sqrt(2);
            return (rx, rx * dy / dx);
        }
    }

    private static int FirstReal(IReadOnlyList<CssColorStop> stops)
    {
        for (var i = 0; i < stops.Count; i++)
        {
            if (!stops[i].IsHint)
            {
                return i;
            }
        }

        return 0;
    }

    private static int LastReal(IReadOnlyList<CssColorStop> stops)
    {
        for (var i = stops.Count - 1; i >= 0; i--)
        {
            if (!stops[i].IsHint)
            {
                return i;
            }
        }

        return stops.Count - 1;
    }

    /// <summary>
    /// CSS Images 3 §3.5.3: stop positions as fractions of the gradient line,
    /// unclamped. A missing first or last position is 0 or 1, a position below
    /// an earlier one moves up to it, and runs of missing positions spread
    /// evenly between their neighbours.
    /// </summary>
    private static double[] ResolveStopPositions(IReadOnlyList<CssColorStop> stops, double lineLength)
    {
        var n = stops.Count;
        var positions = new double?[n];
        for (var i = 0; i < n; i++)
        {
            if (stops[i].Position is { } p)
            {
                positions[i] = p.ResolveFraction(lineLength);
            }
        }

        var first = FirstReal(stops);
        var last = LastReal(stops);
        positions[first] ??= 0;
        positions[last] ??= 1;

        var max = double.NegativeInfinity;
        for (var i = 0; i < n; i++)
        {
            if (positions[i] is { } p)
            {
                max = Math.Max(max, p);
                positions[i] = max;
            }
        }

        var result = new double[n];
        var start = 0;
        for (var i = 0; i < n; i++)
        {
            if (positions[i] is not { } p)
            {
                continue;
            }

            var gap = i - start;
            for (var k = start + 1; k < i; k++)
            {
                result[k] = result[start] + ((p - result[start]) * (k - start) / gap);
            }

            result[i] = p;
            start = i;
        }

        return result;
    }

    private readonly record struct SpaceStop(double Position, double C0, double C1, double C2, double Alpha, double? Hint)
    {
        public PremultipliedColor ToSrgb(GradientColorSpace space) => FromSpace(C0, C1, C2, Alpha, space);
    }

    // Converts each color stop into the interpolation space, premultiplied;
    // a transition hint attaches to the stop that follows it.
    private static SpaceStop[] PrepareStops(IReadOnlyList<CssColorStop> stops, double[] positions, GradientColorSpace space)
    {
        var result = new List<SpaceStop>(stops.Count);
        double? hint = null;
        for (var i = 0; i < stops.Count; i++)
        {
            if (stops[i].IsHint)
            {
                hint = result.Count > 0 ? positions[i] : null;
                continue;
            }

            var c = stops[i].Color.ToSrgb();
            var alpha = c.A / 255d;
            var (c0, c1, c2) = ToSpace(c.R / 255d, c.G / 255d, c.B / 255d, space);

            // CSS Color 4 §12.3: interpolate premultiplied; a hue is not premultiplied.
            c0 *= alpha;
            c1 *= alpha;
            if (!GradientInterpolation.IsPolarSpace(space))
            {
                c2 *= alpha;
            }

            result.Add(new SpaceStop(positions[i], c0, c1, c2, alpha, hint));
            hint = null;
        }

        return [.. result];
    }

    private static PremultipliedColor SampleStops(SpaceStop[] stops, double t, GradientColorSpace space, HueInterpolationMethod hueMethod)
    {
        if (t <= stops[0].Position)
        {
            return stops[0].ToSrgb(space);
        }

        for (var i = 1; i < stops.Length; i++)
        {
            var hi = stops[i];
            if (t > hi.Position && i < stops.Length - 1)
            {
                continue;
            }

            var lo = stops[i - 1];
            var span = hi.Position - lo.Position;
            if (!(span > 0))
            {
                return hi.ToSrgb(space);
            }

            var f = Math.Clamp((t - lo.Position) / span, 0, 1);

            // CSS Images 4 §3.5.3: a hint moves the midpoint of the transition
            // to its position.
            if (hi.Hint is { } hint)
            {
                var h = Math.Clamp((hint - lo.Position) / span, 0, 1);
                f = h <= 0 ? 1 : h >= 1 ? (f >= 1 ? 1 : 0) : Math.Pow(f, Math.Log(0.5) / Math.Log(h));
            }

            var alpha = lo.Alpha + ((hi.Alpha - lo.Alpha) * f);
            var c0 = lo.C0 + ((hi.C0 - lo.C0) * f);
            var c1 = lo.C1 + ((hi.C1 - lo.C1) * f);
            var c2 = GradientInterpolation.IsPolarSpace(space)
                ? GradientInterpolation.InterpolateHue(lo.C2, hi.C2, f, hueMethod)
                : lo.C2 + ((hi.C2 - lo.C2) * f);
            return FromSpace(c0, c1, c2, alpha, space);
        }

        return stops[^1].ToSrgb(space);
    }

    private static PremultipliedColor Average(SpaceStop[] stops, GradientColorSpace space)
    {
        double c0 = 0, c1 = 0, c2 = 0, alpha = 0;
        foreach (var s in stops)
        {
            c0 += s.C0;
            c1 += s.C1;
            c2 += s.C2;
            alpha += s.Alpha;
        }

        var n = stops.Length;
        return FromSpace(c0 / n, c1 / n, c2 / n, alpha / n, space);
    }

    // Polar spaces hold (lightness-like, chroma-like, hue) so that the hue is
    // always the third channel.
    private static (double, double, double) ToSpace(double r, double g, double b, GradientColorSpace space)
    {
        switch (space)
        {
            case GradientColorSpace.Oklch:
                {
                    var (l, a, bb) = GradientInterpolation.ToOklab(r, g, b);
                    return (l, Math.Sqrt((a * a) + (bb * bb)), Hue(a, bb));
                }

            case GradientColorSpace.Lch:
                {
                    var (l, a, bb) = GradientInterpolation.ToLab(r, g, b);
                    return (l, Math.Sqrt((a * a) + (bb * bb)), Hue(a, bb));
                }

            case GradientColorSpace.Hsl:
                {
                    var (h, s, l) = GradientInterpolation.RgbToHsl(r, g, b);
                    return (s, l, h);
                }

            case GradientColorSpace.Hwb:
                {
                    var (h, _, _) = GradientInterpolation.RgbToHsl(r, g, b);
                    return (Math.Min(r, Math.Min(g, b)), 1 - Math.Max(r, Math.Max(g, b)), h);
                }

            default:
                return GradientInterpolation.SrgbToSpace(r, g, b, space);
        }

        static double Hue(double a, double b)
        {
            var h = Math.Atan2(b, a) * 180 / Math.PI;
            return h < 0 ? h + 360 : h;
        }
    }

    private static PremultipliedColor FromSpace(double c0, double c1, double c2, double alpha, GradientColorSpace space)
    {
        if (!(alpha > 1e-9))
        {
            return default;
        }

        c0 /= alpha;
        c1 /= alpha;
        if (!GradientInterpolation.IsPolarSpace(space))
        {
            c2 /= alpha;
        }

        var (r, g, b) = space switch
        {
            GradientColorSpace.Oklch => GradientInterpolation.OklabToSrgb(c0, c1 * Math.Cos(c2 * Math.PI / 180), c1 * Math.Sin(c2 * Math.PI / 180)),
            GradientColorSpace.Lch => GradientInterpolation.LabToSrgb(c0, c1 * Math.Cos(c2 * Math.PI / 180), c1 * Math.Sin(c2 * Math.PI / 180)),
            GradientColorSpace.Hsl => GradientInterpolation.HslToRgb(c2, c0, c1),
            GradientColorSpace.Hwb => GradientInterpolation.HwbToRgb(c2, c0, c1),
            _ => GradientInterpolation.SpaceToSrgb(c0, c1, c2, space),
        };
        var a = Math.Clamp(alpha, 0, 1);
        return new PremultipliedColor(
            (float)(Math.Clamp(r, 0, 1) * a),
            (float)(Math.Clamp(g, 0, 1) * a),
            (float)(Math.Clamp(b, 0, 1) * a),
            (float)a);
    }
}

/// <summary>An sRGB color with its channels multiplied by alpha, each 0..1.</summary>
internal readonly record struct PremultipliedColor(float R, float G, float B, float A);
