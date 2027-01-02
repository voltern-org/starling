// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

/// <summary>
/// The resolved presentation state that cascades down the SVG render tree:
/// fill and stroke paints, the stroke parameters, the fill rule, and the
/// opacity channels. A node's style is its parent's with the node's
/// <see cref="SvgStyleDelta"/> applied. A resolved style is never changed
/// once a node caches it.
/// </summary>
internal sealed class SvgStyle
{
    /// <summary>Fill paint, or null when <c>fill="none"</c>.</summary>
    public Color? Fill { get; set; } = Color.Black;

    /// <summary>The paint server id from <c>fill="url(#id)"</c>; it takes
    /// precedence over <see cref="Fill"/>.</summary>
    public string? FillRef { get; set; }

    /// <summary>The fallback from <c>fill="url(#id) &lt;color&gt;"</c>, used
    /// when <see cref="FillRef"/> names no paint server.</summary>
    public Color? FillFallback { get; set; }

    /// <summary>Stroke paint, or null when there is no stroke.</summary>
    public Color? Stroke { get; set; }

    /// <summary>The paint server id from <c>stroke="url(#id)"</c>.</summary>
    public string? StrokeRef { get; set; }

    /// <summary>In user units.</summary>
    public float StrokeWidth { get; set; } = 1f;

    public bool FillEvenOdd { get; set; }

    public float Opacity { get; set; } = 1f;

    public float FillOpacity { get; set; } = 1f;

    public float StrokeOpacity { get; set; } = 1f;

    /// <summary>The <c>opacity</c> a group composites its children at.</summary>
    public float GroupOpacity { get; set; } = 1f;

    /// <summary>Dash lengths in user units, even in count; null strokes solid.</summary>
    public float[]? StrokeDashArray { get; set; }

    /// <summary>In user units.</summary>
    public float StrokeDashOffset { get; set; }

    public LineCap StrokeLineCap { get; set; } = LineCap.Butt;

    public LineJoin StrokeLineJoin { get; set; } = LineJoin.Miter;

    public double StrokeMiterLimit { get; set; } = 4.0;

    /// <summary>The inherited <c>currentColor</c> (CSS <c>color</c>).</summary>
    public Color CurrentColor { get; set; } = Color.Black;

    /// <summary><c>display: none</c>, which removes the subtree. Not inherited.</summary>
    public bool DisplayNone { get; set; }

    /// <summary><c>visibility</c>: false hides the element's own geometry. Inherited.</summary>
    public bool Visible { get; set; } = true;

    /// <summary><c>paint-order</c> that starts with <c>stroke</c>. Inherited.</summary>
    public bool PaintOrderStrokeFirst { get; set; }

    /// <summary>[Spec] SVG 2 §13.6 <c>vector-effect: non-scaling-stroke</c>:
    /// the stroke width is in the host's units. Not inherited.</summary>
    public bool NonScalingStroke { get; set; }

    /// <summary><c>mix-blend-mode</c> of the element and its subtree. Not inherited.</summary>
    public BlendMode BlendMode { get; set; } = BlendMode.Normal;

    /// <summary><c>background-color</c> of the root SVG viewport, or null.</summary>
    public Color? BackgroundColor { get; set; }

    /// <summary>Marker ids for <c>marker-start</c>, <c>-mid</c> and <c>-end</c>. Inherited.</summary>
    public string? MarkerStart { get; set; }

    public string? MarkerMid { get; set; }

    public string? MarkerEnd { get; set; }

    public SvgStyle Clone() => new()
    {
        Fill = Fill,
        FillRef = FillRef,
        FillFallback = FillFallback,
        Stroke = Stroke,
        StrokeRef = StrokeRef,
        StrokeWidth = StrokeWidth,
        FillEvenOdd = FillEvenOdd,
        Opacity = Opacity,
        FillOpacity = FillOpacity,
        StrokeOpacity = StrokeOpacity,
        GroupOpacity = GroupOpacity,
        StrokeDashArray = StrokeDashArray,
        StrokeDashOffset = StrokeDashOffset,
        StrokeLineCap = StrokeLineCap,
        StrokeLineJoin = StrokeLineJoin,
        StrokeMiterLimit = StrokeMiterLimit,
        CurrentColor = CurrentColor,
        Visible = Visible,
        PaintOrderStrokeFirst = PaintOrderStrokeFirst,
        MarkerStart = MarkerStart,
        MarkerMid = MarkerMid,
        MarkerEnd = MarkerEnd,
    };

    /// <summary>The fill color with fill-opacity and opacity folded into its
    /// alpha, or null when there is no fill or it is fully transparent.</summary>
    public Color? EffectiveFill()
        => Apply(Fill, FillOpacity * Opacity);

    /// <summary>The stroke color with its opacities folded in, or null.</summary>
    public Color? EffectiveStroke()
        => Apply(Stroke, StrokeOpacity * Opacity);

    /// <summary>How far the painted stroke reaches past the outline, in user
    /// units: a miter join reaches miterlimit half stroke widths, and caps and
    /// other joins reach less.</summary>
    public float StrokeReach => (float)Math.Max(4, StrokeMiterLimit) * StrokeWidth / 2f;

    private static Color? Apply(Color? c, float alphaScale)
    {
        if (c is null)
        {
            return null;
        }

        var px = c.Value.ToPixel<SixLabors.ImageSharp.PixelFormats.Rgba32>();
        float a = px.A / 255f * Math.Clamp(alphaScale, 0f, 1f);
        if (a <= 0f)
        {
            return null;
        }

        px.A = (byte)Math.Clamp((int)Math.Round(a * 255f), 0, 255);
        return Color.FromPixel(px);
    }
}

/// <summary>A paint as declared: <c>none</c>, a color, <c>currentColor</c>,
/// or a paint server reference with an optional fallback.</summary>
internal abstract record SvgPaintValue
{
    private SvgPaintValue()
    {
    }

    public sealed record None : SvgPaintValue
    {
        public static readonly None Instance = new();
    }

    public sealed record Solid(Color Color) : SvgPaintValue;

    public sealed record Current : SvgPaintValue
    {
        public static readonly Current Instance = new();
    }

    /// <summary><c>url(#id)</c>; <paramref name="Fallback"/> is null, <see cref="None"/>,
    /// <see cref="Solid"/> or <see cref="Current"/>.</summary>
    public sealed record Server(string Id, SvgPaintValue? Fallback) : SvgPaintValue;

    /// <summary>The paint of <paramref name="value"/>, or null when it is not one.</summary>
    public static SvgPaintValue? Parse(string value)
    {
        if (SvgStyleDelta.TryFuncIri(value, out var id, out var fallbackText))
        {
            return new Server(id, fallbackText is null ? null : Parse(fallbackText) switch
            {
                Server => null,
                var other => other,
            });
        }

        if (value.Trim().Equals("currentColor", StringComparison.OrdinalIgnoreCase))
        {
            return Current.Instance;
        }

        return SvgColor.TryParse(value, Color.Black, out var color, out var none)
            ? none ? None.Instance : new Solid(color)
            : null;
    }
}

/// <summary>
/// The presentation properties one SVG element declares, through style sheet
/// rules, presentation attributes or its <c>style</c> attribute, parsed.
/// Null fields leave the inherited or initial value.
/// </summary>
internal sealed class SvgStyleDelta : IEquatable<SvgStyleDelta>
{
    public SvgPaintValue? Color { get; set; }

    public SvgPaintValue? Fill { get; set; }

    public SvgPaintValue? Stroke { get; set; }

    public float? StrokeWidth { get; set; }

    public bool? FillEvenOdd { get; set; }

    public float? Opacity { get; set; }

    public float? FillOpacity { get; set; }

    public float? StrokeOpacity { get; set; }

    /// <summary>Set when the element declares a dash array; its value, null for <c>none</c>.</summary>
    public bool DeclaresDashArray { get; set; }

    public float[]? StrokeDashArray { get; set; }

    public float? StrokeDashOffset { get; set; }

    public LineCap? StrokeLineCap { get; set; }

    public LineJoin? StrokeLineJoin { get; set; }

    public double? StrokeMiterLimit { get; set; }

    public bool? DisplayNone { get; set; }

    public bool? Visible { get; set; }

    public bool? PaintOrderStrokeFirst { get; set; }

    public BlendMode? BlendMode { get; set; }

    public Color? BackgroundColor { get; set; }

    /// <summary>Each marker is unset, or declared with an id or null for <c>none</c>.</summary>
    public (bool Declared, string? Id) MarkerStart { get; set; }

    public (bool Declared, string? Id) MarkerMid { get; set; }

    public (bool Declared, string? Id) MarkerEnd { get; set; }

    /// <summary>
    /// Takes in one <c>property: value</c> declaration. Unknown properties and
    /// values that do not parse are ignored, so an earlier one still holds.
    /// </summary>
    public void Declare(string property, string value)
    {
        value = value.Trim();
        switch (property.Trim().ToLowerInvariant())
        {
            case "fill":
                Fill = SvgPaintValue.Parse(value) ?? Fill;
                break;
            case "stroke":
                Stroke = SvgPaintValue.Parse(value) is { } stroke ? stroke is SvgPaintValue.Server server ? server with { Fallback = null } : stroke : Stroke;
                break;
            case "stroke-width":
                StrokeWidth = TryLength(value, out var sw) ? sw : StrokeWidth;
                break;
            case "fill-rule":
                FillEvenOdd = value.Equals("evenodd", StringComparison.OrdinalIgnoreCase);
                break;
            case "opacity":
                Opacity = TryNumber(value, out var o) ? Math.Clamp(o, 0f, 1f) : Opacity;
                break;
            case "fill-opacity":
                FillOpacity = TryNumber(value, out var fo) ? Math.Clamp(fo, 0f, 1f) : FillOpacity;
                break;
            case "stroke-opacity":
                StrokeOpacity = TryNumber(value, out var so) ? Math.Clamp(so, 0f, 1f) : StrokeOpacity;
                break;
            case "color":
                Color = SvgPaintValue.Parse(value) is SvgPaintValue.Solid or SvgPaintValue.Current ? SvgPaintValue.Parse(value) : Color;
                break;
            case "stroke-dasharray":
                DeclaresDashArray = true;
                StrokeDashArray = ParseDashArray(value);
                break;
            case "stroke-dashoffset":
                StrokeDashOffset = TryLength(value, out var sdo) ? sdo : StrokeDashOffset;
                break;
            case "stroke-linecap":
                StrokeLineCap = value.ToLowerInvariant() switch
                {
                    "round" => LineCap.Round,
                    "square" => LineCap.Square,
                    _ => LineCap.Butt,
                };
                break;
            case "stroke-linejoin":
                StrokeLineJoin = value.ToLowerInvariant() switch
                {
                    "round" => LineJoin.Round,
                    "bevel" => LineJoin.Bevel,
                    _ => LineJoin.Miter,
                };
                break;
            case "stroke-miterlimit":
                StrokeMiterLimit = TryNumber(value, out var ml) ? Math.Max(1.0, ml) : StrokeMiterLimit;
                break;
            case "display":
                DisplayNone = value.Equals("none", StringComparison.OrdinalIgnoreCase);
                break;
            case "visibility":
                if (value.Equals("hidden", StringComparison.OrdinalIgnoreCase) || value.Equals("collapse", StringComparison.OrdinalIgnoreCase))
                {
                    Visible = false;
                }
                else if (value.Equals("visible", StringComparison.OrdinalIgnoreCase))
                {
                    Visible = true;
                }

                break;
            case "marker-start":
                MarkerStart = (true, MarkerRef(value));
                break;
            case "marker-mid":
                MarkerMid = (true, MarkerRef(value));
                break;
            case "marker-end":
                MarkerEnd = (true, MarkerRef(value));
                break;
            case "marker":
                MarkerStart = MarkerMid = MarkerEnd = (true, MarkerRef(value));
                break;
            case "mix-blend-mode":
                BlendMode = BlendModes.FromKeyword(value.ToLowerInvariant());
                break;
            case "paint-order":
                // Only the first painted layer matters to a fill and stroke model.
                PaintOrderStrokeFirst = value.StartsWith("stroke", StringComparison.OrdinalIgnoreCase);
                break;
            case "background-color":
                if (SvgColor.TryParse(value, SixLabors.ImageSharp.Color.Black, out var backgroundColor, out var transparent))
                {
                    BackgroundColor = transparent ? null : backgroundColor;
                }

                break;
        }
    }

    /// <summary>Takes in each declaration of a <c>style</c> attribute, in order.</summary>
    public void DeclareAll(string? style)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            return;
        }

        foreach (var decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon > 0)
            {
                Declare(decl[..colon], decl[(colon + 1)..]);
            }
        }
    }

    /// <summary>
    /// The style of an element with these declarations under
    /// <paramref name="parent"/>. <c>color</c> applies first, so
    /// <c>currentColor</c> reads the element's own color.
    /// </summary>
    public SvgStyle ApplyTo(SvgStyle parent, bool nonScalingStroke)
    {
        var style = parent.Clone();
        if (Color is SvgPaintValue.Solid { Color: var current })
        {
            style.CurrentColor = current;
        }

        switch (Fill)
        {
            case SvgPaintValue.None:
                (style.Fill, style.FillRef, style.FillFallback) = (null, null, null);
                break;
            case SvgPaintValue.Solid { Color: var fill }:
                (style.Fill, style.FillRef, style.FillFallback) = (fill, null, null);
                break;
            case SvgPaintValue.Current:
                (style.Fill, style.FillRef, style.FillFallback) = (style.CurrentColor, null, null);
                break;
            case SvgPaintValue.Server { Id: var id, Fallback: var fallback }:
                style.FillRef = id;
                style.FillFallback = fallback switch
                {
                    SvgPaintValue.Solid { Color: var c } => c,
                    SvgPaintValue.Current => style.CurrentColor,
                    _ => null,
                };
                break;
        }

        switch (Stroke)
        {
            case SvgPaintValue.None:
                (style.Stroke, style.StrokeRef) = (null, null);
                break;
            case SvgPaintValue.Solid { Color: var stroke }:
                (style.Stroke, style.StrokeRef) = (stroke, null);
                break;
            case SvgPaintValue.Current:
                (style.Stroke, style.StrokeRef) = (style.CurrentColor, null);
                break;
            case SvgPaintValue.Server { Id: var id }:
                style.StrokeRef = id;
                break;
        }

        style.StrokeWidth = StrokeWidth ?? style.StrokeWidth;
        style.FillEvenOdd = FillEvenOdd ?? style.FillEvenOdd;
        if (Opacity is { } opacity)
        {
            style.Opacity = opacity;
            style.GroupOpacity = opacity;
        }

        style.FillOpacity = FillOpacity ?? style.FillOpacity;
        style.StrokeOpacity = StrokeOpacity ?? style.StrokeOpacity;
        if (DeclaresDashArray)
        {
            style.StrokeDashArray = StrokeDashArray;
        }

        style.StrokeDashOffset = StrokeDashOffset ?? style.StrokeDashOffset;
        style.StrokeLineCap = StrokeLineCap ?? style.StrokeLineCap;
        style.StrokeLineJoin = StrokeLineJoin ?? style.StrokeLineJoin;
        style.StrokeMiterLimit = StrokeMiterLimit ?? style.StrokeMiterLimit;
        style.DisplayNone = DisplayNone ?? false;
        style.Visible = Visible ?? style.Visible;
        style.PaintOrderStrokeFirst = PaintOrderStrokeFirst ?? style.PaintOrderStrokeFirst;
        style.BlendMode = BlendMode ?? Starling.Paint.DisplayList.BlendMode.Normal;
        style.MarkerStart = MarkerStart.Declared ? MarkerStart.Id : style.MarkerStart;
        style.MarkerMid = MarkerMid.Declared ? MarkerMid.Id : style.MarkerMid;
        style.MarkerEnd = MarkerEnd.Declared ? MarkerEnd.Id : style.MarkerEnd;
        style.BackgroundColor = BackgroundColor;
        style.NonScalingStroke = nonScalingStroke;
        return style;
    }

    public bool Equals(SvgStyleDelta? other)
        => other is not null
            && Equals(Color, other.Color) && Equals(Fill, other.Fill) && Equals(Stroke, other.Stroke)
            && StrokeWidth == other.StrokeWidth && FillEvenOdd == other.FillEvenOdd && Opacity == other.Opacity
            && FillOpacity == other.FillOpacity && StrokeOpacity == other.StrokeOpacity
            && DeclaresDashArray == other.DeclaresDashArray
            && (StrokeDashArray ?? []).AsSpan().SequenceEqual(other.StrokeDashArray ?? [])
            && (StrokeDashArray is null) == (other.StrokeDashArray is null)
            && StrokeDashOffset == other.StrokeDashOffset && StrokeLineCap == other.StrokeLineCap
            && StrokeLineJoin == other.StrokeLineJoin && StrokeMiterLimit == other.StrokeMiterLimit
            && DisplayNone == other.DisplayNone && Visible == other.Visible
            && PaintOrderStrokeFirst == other.PaintOrderStrokeFirst && BlendMode == other.BlendMode
            && Equals(BackgroundColor, other.BackgroundColor)
            && MarkerStart == other.MarkerStart && MarkerMid == other.MarkerMid && MarkerEnd == other.MarkerEnd;

    public override bool Equals(object? obj) => Equals(obj as SvgStyleDelta);

    public override int GetHashCode() => HashCode.Combine(Fill, Stroke, StrokeWidth, Opacity);

    /// <summary>A marker reference: <c>url(#id)</c> gives the id, anything else null.</summary>
    private static string? MarkerRef(string value)
        => TryFuncIri(value, out var id, out _) ? id : null;

    private static bool TryNumber(string v, out float value)
        => float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>
    /// A CSS <c>url(#id)</c>, optionally quoted, as its fragment id. Text after
    /// the closing parenthesis is the fallback paint.
    /// </summary>
    internal static bool TryFuncIri(string value, out string id, out string? fallback)
    {
        id = string.Empty;
        fallback = null;
        var v = value.TrimStart();
        if (!v.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int close = v.IndexOf(')');
        if (close < 0)
        {
            return false;
        }

        var inner = v[4..close].Trim().Trim('"', '\'').Trim();
        if (!inner.StartsWith('#'))
        {
            return false;
        }

        inner = inner[1..].Trim();
        if (inner.Length == 0)
        {
            return false;
        }

        id = inner;
        var tail = v[(close + 1)..].Trim();
        if (tail.Length > 0)
        {
            fallback = tail;
        }

        return true;
    }

    // A length with an optional px suffix; other units count as plain numbers.
    private static bool TryLength(string v, out float value)
    {
        v = v.Trim();
        if (v.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            v = v[..^2].Trim();
        }

        return TryNumber(v, out value);
    }

    /// <summary>[Spec] SVG 2 §13.5.6: a list of lengths, repeated once when odd
    /// in count. Null for <c>none</c> or a list with no valid length.</summary>
    private static float[]? ParseDashArray(string v)
    {
        if (v.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = v.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
        var vals = new List<float>(parts.Length);
        foreach (var p in parts)
        {
            var t = p.Trim();
            if (t.EndsWith('%'))
            {
                continue;
            }

            int end = t.Length;
            while (end > 0 && char.IsLetter(t[end - 1]))
            {
                end--;
            }

            if (float.TryParse(t.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f >= 0)
            {
                vals.Add(f);
            }
        }

        if (vals.Count == 0)
        {
            return null;
        }

        if (vals.Count % 2 != 0)
        {
            vals.AddRange(vals.ToArray());
        }

        return vals.ToArray();
    }
}
