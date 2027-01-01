// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using Starling.Common.Image;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

/// <summary>The reference box <c>transform-box</c> selects for an SVG element.
/// <c>content-box</c> and <c>border-box</c> map to <see cref="FillBox"/> and
/// <see cref="StrokeBox"/> because SVG elements have no CSS layout box.</summary>
internal enum SvgTransformBox
{
    ViewBox = 0,
    FillBox,
    StrokeBox,
}

/// <summary>
/// One node of a retained SVG render tree. The markup front end builds the
/// tree from an SVG document and <see cref="InlineSvgScene"/> from the DOM
/// and computed styles of an inline svg. Every value is parsed when it is
/// set, so drawing and hit testing read typed fields only. The cases are a
/// closed set: each holds only its own data.
/// </summary>
internal abstract class SvgNode
{
    private List<SvgNode> _children = [];
    private Dom.Element? _element;

    private SvgNode()
    {
    }

    /// <summary>The DOM element an inline node stands for; null in an SVG image.</summary>
    public Dom.Element? Element { get => _element; init => _element = value; }

    // Sync replaces parsed values rather than mutating them. Only the tree
    // links and hit-test indexes can lead back to live nodes or the DOM.
    public SvgNode CopyForDraw()
    {
        var copy = (SvgNode)MemberwiseClone();
        copy._element = null;
        copy._children = new List<SvgNode>(_children.Count);
        copy.Parent = null;
        copy.HitIndex = null;
        copy.HitExtent = null;
        return copy;
    }

    public SvgNode? Parent { get; private set; }

    public IReadOnlyList<SvgNode> Children => _children;

    /// <summary>The <c>id</c> attribute, which references name.</summary>
    public string? Id { get; set; }

    /// <summary>The presentation properties the element declares.</summary>
    public SvgStyleDelta Declared
    {
        get;
        set
        {
            field = value;
            ForgetStyle();
        }
    } = new();

    public bool NonScalingStroke
    {
        get;
        set
        {
            field = value;
            ForgetStyle();
        }
    }

    public SvgTransform Transform { get; set; } = SvgTransform.None.Instance;

    public (double Depth, CssValue Origin)? Perspective { get; set; }

    /// <summary><c>transform-origin</c>, or null for 0 0.</summary>
    public CssValue? TransformOrigin { get; set; }

    /// <summary>The <c>transform-box</c> reference box.</summary>
    public SvgTransformBox TransformBox { get; set; } = SvgTransformBox.ViewBox;

    /// <summary>The CSS <c>translate</c> property, or null for <c>none</c>.</summary>
    public TranslateValue? Translate { get; set; }

    /// <summary>The CSS <c>rotate</c> property, or null for <c>none</c>.</summary>
    public RotateValue? Rotate { get; set; }

    /// <summary>The CSS <c>scale</c> property, or null for <c>none</c>.</summary>
    public ScaleValue? Scale { get; set; }

    /// <summary>The ids that <c>clip-path</c>, <c>mask</c> and <c>filter</c> reference.</summary>
    public string? ClipPathRef { get; set; }

    public string? MaskRef { get; set; }

    public string? FilterRef { get; set; }

    /// <summary><c>clip-rule</c>: true for evenodd, false for nonzero, null when not declared.</summary>
    public bool? ClipEvenOdd { get; set; }

    /// <summary>The declared <c>font-family</c> list, or null.</summary>
    public string? FontFamily { get; set; }

    /// <summary>The declared <c>font-size</c> in user units, or null.</summary>
    public float? FontSize { get; set; }

    public SvgPointerEvents PointerEvents { get; set; }

    /// <summary>False when a conditional processing attribute fails, so a
    /// <c>&lt;switch&gt;</c> skips the element.</summary>
    public bool PassesConditions { get; set; } = true;

    // The style resolved in place, for the parent style object it was resolved under.
    private SvgStyle? _styleParent;
    private SvgStyle? _style;

    /// <summary>The node's style under <paramref name="parent"/>. Resolving
    /// again under the same parent style object returns the same object.</summary>
    public SvgStyle StyleUnder(SvgStyle parent)
    {
        if (!ReferenceEquals(parent, _styleParent) || _style is null)
        {
            _style = Declared.ApplyTo(parent, NonScalingStroke);
            _styleParent = parent;
        }

        return _style;
    }

    /// <summary>The node's style in its own place in a tree whose root style is <paramref name="rootStyle"/>.</summary>
    public SvgStyle InPlaceStyle(SvgStyle rootStyle) => StyleUnder(Parent is null ? rootStyle : Parent.InPlaceStyle(rootStyle));

    public void ForgetStyle()
    {
        _style = null;
        _styleParent = null;
    }

    /// <summary>The painted bounds a full draw found, in root user space, or null.</summary>
    public SvgRetainedBounds? Retained { get; set; }

    /// <summary>The hit extent last found for this node, with the style and viewport it was found for.</summary>
    public (SvgStyle Style, Vector2 Viewport, SvgHitExtent Extent)? HitExtent { get; set; }

    /// <summary>The index over the children's hit extents, for a container.</summary>
    public SvgHitIndex? HitIndex { get; set; }

    /// <summary>
    /// Forgets the retained bounds of this node and its descendants, and the
    /// hit extents and indexes of this node and its ancestors, after a change
    /// to the node's own fields or children.
    /// </summary>
    public void ForgetBounds()
    {
        ForgetRetained();
        for (var current = this; current is not null; current = current.Parent)
        {
            current.HitExtent = null;
            current.HitIndex = null;
        }
    }

    private void ForgetRetained()
    {
        Retained = null;
        foreach (var child in _children)
        {
            child.ForgetRetained();
        }
    }

    /// <summary>Replaces the children with <paramref name="children"/>, in
    /// order. A child that had another parent leaves it.</summary>
    public void SetChildren(IReadOnlyList<SvgNode> children)
    {
        foreach (var old in _children)
        {
            if (ReferenceEquals(old.Parent, this))
            {
                old.Parent = null;
            }
        }

        _children.Clear();
        foreach (var child in children)
        {
            if (child.Parent is { } previous && !ReferenceEquals(previous, this))
            {
                previous._children.Remove(child);
            }

            child.Parent = this;
            _children.Add(child);
        }
    }

    public void AddChild(SvgNode child)
    {
        child.Parent = this;
        _children.Add(child);
    }

    /// <summary>True when the children are <paramref name="children"/>, in order.</summary>
    public bool HasChildren(IReadOnlyList<SvgNode> children)
    {
        if (children.Count != _children.Count)
        {
            return false;
        }

        for (var i = 0; i < children.Count; i++)
        {
            if (!ReferenceEquals(children[i], _children[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True for content that draws only where something references it.</summary>
    public bool InResource
    {
        get
        {
            for (var current = Parent; current is not null; current = current.Parent)
            {
                if (current is Group { Kind: SvgGroupKind.Defs or SvgGroupKind.Symbol } or PaintServer or ClipPath or Mask or Marker or Filter)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The topmost ancestor, or this node.</summary>
    public SvgNode Root
    {
        get
        {
            var node = this;
            while (node.Parent is { } parent)
            {
                node = parent;
            }

            return node;
        }
    }

    /// <summary>The outermost <c>&lt;svg&gt;</c>, whose children draw in its viewport.</summary>
    public sealed class OuterSvg : SvgNode
    {
        public (double X, double Y, double Width, double Height)? ViewBox { get; set; }

        public string? PreserveAspectRatio { get; set; }

        /// <summary>The absolute <c>width</c> and <c>height</c>, which are the natural size.</summary>
        public double? Width { get; set; }

        public double? Height { get; set; }
    }

    /// <summary><c>g</c>, <c>a</c>, <c>switch</c>, <c>defs</c>, <c>symbol</c>
    /// and elements this renderer does not know, which draw their children.</summary>
    public sealed class Group(SvgGroupKind kind) : SvgNode
    {
        public SvgGroupKind Kind { get; } = kind;
    }

    /// <summary>A basic shape or path, drawn from <see cref="Geometry"/>.</summary>
    public sealed class Shape(SvgGeometry geometry) : SvgNode
    {
        private (Vector2 Viewport, IPath? Path)? _path;

        public SvgGeometry Geometry
        {
            get;
            set
            {
                field = value;
                _path = null;
            }
        } = geometry;

        /// <summary>The outline in user space for a viewport of
        /// <paramref name="viewport"/>, or null when it draws nothing.</summary>
        public IPath? PathFor(Vector2 viewport)
        {
            if (_path is { } cached && (cached.Viewport == viewport || !Geometry.UsesViewport))
            {
                return cached.Path;
            }

            var path = Geometry.Build(viewport);
            _path = (viewport, path);
            return path;
        }

        private (IPath Path, bool EvenOdd, ClipShape Region)? _fill;
        private (IPath Path, SvgStyle Pen, ClipShape Region)? _stroke;

        /// <summary>The fill area of <paramref name="path"/>, this shape's outline, in its user space.</summary>
        public ClipShape FillRegion(IPath path, bool evenOdd)
        {
            if (_fill is not { } cached || !ReferenceEquals(cached.Path, path) || cached.EvenOdd != evenOdd)
            {
                cached = (path, evenOdd, SvgRenderer.Region(path, evenOdd, Matrix3x2.Identity));
                _fill = cached;
            }

            return cached.Region;
        }

        /// <summary>
        /// The area <paramref name="pen"/> strokes along <paramref name="path"/>,
        /// this shape's outline, in its user space: the same outline for hit
        /// testing and <c>isPointInStroke</c>, kept while the pen is unchanged.
        /// </summary>
        public ClipShape StrokeRegion(IPath path, SvgStyle pen)
        {
            if (_stroke is not { } cached || !ReferenceEquals(cached.Path, path) || !SamePen(cached.Pen, pen))
            {
                cached = (path, pen, SvgRenderer.Region(SvgRenderer.StrokeOutline(path, pen), evenOdd: false, Matrix3x2.Identity));
                _stroke = cached;
            }

            return cached.Region;
        }

        private static bool SamePen(SvgStyle a, SvgStyle b)
            => ReferenceEquals(a, b)
                || (a.StrokeWidth == b.StrokeWidth && a.StrokeLineCap == b.StrokeLineCap && a.StrokeLineJoin == b.StrokeLineJoin
                    && a.StrokeMiterLimit == b.StrokeMiterLimit && a.StrokeDashOffset == b.StrokeDashOffset
                    && (a.StrokeDashArray ?? []).AsSpan().SequenceEqual(b.StrokeDashArray ?? []));

        /// <summary>Lines, polylines, polygons and paths take markers.</summary>
        public bool TakesMarkers => Geometry is SvgGeometry.Line or SvgGeometry.Poly or SvgGeometry.PathData;
    }

    /// <summary>A <c>&lt;text&gt;</c>: its children are <see cref="TextChunk"/>
    /// and <see cref="TextSpan"/> nodes.</summary>
    public sealed class Text : SvgNode
    {
        public SvgLength? X { get; set; }

        public SvgLength? Y { get; set; }
    }

    /// <summary>A <c>&lt;tspan&gt;</c> in a text; its children are <see cref="TextChunk"/> nodes.</summary>
    public sealed class TextSpan : SvgNode
    {
        public SvgLength? X { get; set; }

        public SvgLength? Y { get; set; }

        public float? Dx { get; set; }

        public float? Dy { get; set; }
    }

    /// <summary>The character data of a text or tspan.</summary>
    public sealed class TextChunk(string data) : SvgNode
    {
        public string Data { get; set; } = data;
    }

    /// <summary>An <c>&lt;image&gt;</c>, hit in its viewport.</summary>
    public sealed class Image : SvgNode
    {
        public ImageSource? Source { get; set; }

        public string? PreserveAspectRatio { get; set; }

        public bool ClipOverflow { get; set; }

        public string ObjectFit { get; set; } = "fill";

        public CssValue? ObjectPosition { get; set; }

        public SvgLength? X { get; set; }

        public SvgLength? Y { get; set; }

        public SvgLength? Width { get; set; }

        public SvgLength? Height { get; set; }
    }

    /// <summary>A <c>&lt;use&gt;</c>, which draws the element it references.</summary>
    public sealed class Use : SvgNode
    {
        /// <summary>The id a same-document <c>href</c> names, or null.</summary>
        public string? Href { get; set; }

        public SvgLength? X { get; set; }

        public SvgLength? Y { get; set; }
    }

    /// <summary>A nested <c>&lt;svg&gt;</c>, which establishes a viewport.</summary>
    public sealed class Viewport : SvgNode
    {
        public SvgLength? X { get; set; }

        public SvgLength? Y { get; set; }

        public SvgLength? Width { get; set; }

        public SvgLength? Height { get; set; }

        public (double X, double Y, double Width, double Height)? ViewBox { get; set; }

        public string? PreserveAspectRatio { get; set; }

        public Vector2 UserSize(Vector2 outer) => ViewBox is { } box
            ? new Vector2((float)box.Width, (float)box.Height)
            : new Vector2(Width?.Resolve(outer.X) ?? outer.X, Height?.Resolve(outer.Y) ?? outer.Y);
    }

    /// <summary>A gradient or pattern, which shapes paint with by reference.</summary>
    public abstract class PaintServer : SvgNode
    {
        private PaintServer()
        {
        }

        /// <summary>A <c>&lt;linearGradient&gt;</c> or <c>&lt;radialGradient&gt;</c>;
        /// its children are <see cref="Stop"/> nodes. A value left null comes
        /// from the gradient <see cref="Href"/> names.</summary>
        public abstract class Gradient : PaintServer
        {
            private Gradient()
            {
            }

            public string? Href { get; set; }

            /// <summary>True for objectBoundingBox units.</summary>
            public bool? BoundingBoxUnits { get; set; }

            public TransformMatrix? GradientTransform { get; set; }

            public GradientRepetitionMode? Spread { get; set; }

            public sealed class Linear : Gradient
            {
                public SvgLength? X1 { get; set; }

                public SvgLength? Y1 { get; set; }

                public SvgLength? X2 { get; set; }

                public SvgLength? Y2 { get; set; }
            }

            public sealed class Radial : Gradient
            {
                public SvgLength? Cx { get; set; }

                public SvgLength? Cy { get; set; }

                public SvgLength? R { get; set; }
            }
        }

        /// <summary>A <c>&lt;pattern&gt;</c>, whose children draw one tile.</summary>
        public sealed class Pattern : PaintServer
        {
            /// <summary>True for objectBoundingBox <c>patternUnits</c>, the initial value.</summary>
            public bool BoundingBoxUnits { get; set; } = true;

            public float? X { get; set; }

            public float? Y { get; set; }

            public float? Width { get; set; }

            public float? Height { get; set; }

            /// <summary>The <c>patternTransform</c> attribute, which maps the pattern onto the referencing element's user space.</summary>
            public TransformMatrix? PatternTransform { get; set; }
        }
    }

    /// <summary>A gradient <c>&lt;stop&gt;</c>.</summary>
    public sealed class Stop : SvgNode
    {
        /// <summary>The offset as declared, clamped to 0 to 1.</summary>
        public float Offset { get; set; }

        /// <summary><c>stop-color</c> with <c>stop-opacity</c> folded into its alpha.</summary>
        public Color Color { get; set; } = Color.Black;
    }

    /// <summary>A <c>&lt;clipPath&gt;</c>.</summary>
    public sealed class ClipPath : SvgNode
    {
        public bool BoundingBoxUnits { get; set; }
    }

    /// <summary>A <c>&lt;mask&gt;</c>, a luminance mask of its children.</summary>
    public sealed class Mask : SvgNode
    {
        public bool UserSpaceUnits { get; set; }

        public SvgLength? X { get; set; }

        public SvgLength? Y { get; set; }

        public SvgLength? Width { get; set; }

        public SvgLength? Height { get; set; }
    }

    /// <summary>A <c>&lt;marker&gt;</c>.</summary>
    public sealed class Marker : SvgNode
    {
        public float? RefX { get; set; }

        public float? RefY { get; set; }

        /// <summary>False for the initial <c>strokeWidth</c> units, which scale by the stroke width.</summary>
        public bool UserSpaceUnits { get; set; }
    }

    /// <summary>A <c>&lt;filter&gt;</c>; its children are <see cref="FilterPrimitive"/> nodes.</summary>
    public sealed class Filter : SvgNode
    {
    }

    /// <summary>One filter primitive with its inputs and result name.</summary>
    public sealed class FilterPrimitive(SvgFilterEffect effect) : SvgNode
    {
        public SvgFilterEffect Effect { get; set; } = effect;

        public string? In { get; set; }

        public string? In2 { get; set; }

        public string? Result { get; set; }
    }
}

/// <summary>Which container a <see cref="SvgNode.Group"/> stands for.</summary>
internal enum SvgGroupKind
{
    /// <summary>An element this renderer does not know; its children draw.</summary>
    Unknown = 0,
    G,
    Anchor,
    Switch,
    Defs,
    Symbol,
}

/// <summary>A length that may be a percentage of a viewport extent.</summary>
internal readonly record struct SvgLength(float Value, bool Percent)
{
    private CssCalc? Calculation { get; init; }

    public bool UsesViewport => Percent || Calculation is not null;

    public static SvgLength? FromComputed(CssValue value) => value switch
    {
        CssLength length => new SvgLength((float)length.Value, false),
        CssPercentage percentage => new SvgLength((float)percentage.Value, true),
        CssNumber { Value: 0 } => new SvgLength(0, false),
        CssCalc calc => new SvgLength { Calculation = calc },
        _ => null,
    };

    public float Resolve(float basis)
    {
        if (Calculation is { } calc)
        {
            var resolved = CssCalcResolver.Resolve(calc, CssResolutionContext.Default with { PercentageBasisPx = basis });
            return resolved is CssLength length ? (float)length.Value : 0;
        }

        return Percent ? (float)(Value * (double)basis / 100) : Value;
    }

    /// <summary>A number with an optional unit, which counts as user units,
    /// or a percentage. Null when absent or invalid.</summary>
    public static SvgLength? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var t = text.Trim();
        if (t.EndsWith('%'))
        {
            return float.TryParse(t.AsSpan(0, t.Length - 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct)
                ? new SvgLength(pct, Percent: true)
                : null;
        }

        return ParseNumber(t) is { } value ? new SvgLength(value, Percent: false) : null;
    }

    /// <summary>A number with an optional unit suffix, which counts as user
    /// units; null for a percentage, an absent or an invalid value.</summary>
    public static float? ParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var v = text.AsSpan().Trim();
        if (v.EndsWith("%"))
        {
            return null;
        }

        var end = v.Length;
        while (end > 0 && char.IsLetter(v[end - 1]))
        {
            end--;
        }

        return float.TryParse(v[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;
    }
}

/// <summary>An element's local transform as declared.</summary>
internal abstract record SvgTransform
{
    private SvgTransform()
    {
    }

    /// <summary>No transform, or <c>transform: none</c>.</summary>
    public sealed record None : SvgTransform
    {
        public static readonly None Instance = new();
    }

    /// <summary>The <c>transform</c> attribute.</summary>
    public sealed record Attribute(TransformMatrix Matrix) : SvgTransform;

    /// <summary>A CSS <c>transform</c> list, which may hold percentages of the reference box.</summary>
    public sealed record Css(TransformList List) : SvgTransform;
}

/// <summary>What one filter primitive does.</summary>
internal abstract record SvgFilterEffect
{
    private SvgFilterEffect()
    {
    }

    /// <summary>A primitive this renderer skips.</summary>
    public sealed record Unsupported : SvgFilterEffect
    {
        public static readonly Unsupported Instance = new();
    }

    /// <summary><c>feGaussianBlur</c>; the deviation is in user units.</summary>
    public sealed record Blur(float StdDeviation) : SvgFilterEffect;

    /// <summary><c>feOffset</c>, in user units.</summary>
    public sealed record Offset(float Dx, float Dy) : SvgFilterEffect;

    /// <summary><c>feFlood</c> with its opacity folded in.</summary>
    public sealed record Flood(Color Color) : SvgFilterEffect;

    /// <summary><c>feBlend</c>.</summary>
    public sealed record Blend(BlendMode Mode) : SvgFilterEffect;
}

/// <summary>A basic shape's or path's geometry, with lengths as declared.</summary>
internal abstract record SvgGeometry
{
    private SvgGeometry()
    {
    }

    /// <summary>True when a percentage makes the outline depend on the viewport.</summary>
    public abstract bool UsesViewport { get; }

    /// <summary>The outline in user space, or null when the geometry draws nothing.</summary>
    public abstract IPath? Build(Vector2 viewport);

    public sealed record Rect(SvgLength? X, SvgLength? Y, SvgLength? Width, SvgLength? Height, SvgLength? Rx, SvgLength? Ry) : SvgGeometry
    {
        public override bool UsesViewport => X?.UsesViewport == true || Y?.UsesViewport == true || Width?.UsesViewport == true
            || Height?.UsesViewport == true || Rx?.UsesViewport == true || Ry?.UsesViewport == true;

        public (float X, float Y) Radii(Vector2 viewport, float width, float height)
        {
            var x = Rx?.Resolve(viewport.X);
            var y = Ry?.Resolve(viewport.Y);
            var rx = MathF.Min(x ?? y ?? 0, width / 2);
            var ry = MathF.Min(y ?? x ?? 0, height / 2);
            return rx > 0 && ry > 0 ? (rx, ry) : default;
        }

        public override IPath? Build(Vector2 viewport)
        {
            var x = X?.Resolve(viewport.X) ?? 0;
            var y = Y?.Resolve(viewport.Y) ?? 0;
            var w = Width?.Resolve(viewport.X) ?? 0;
            var h = Height?.Resolve(viewport.Y) ?? 0;
            if (w <= 0 || h <= 0)
            {
                return null;
            }

            var (rx, ry) = Radii(viewport, w, h);
            if (rx > 0)
            {
                return RoundedRect(x, y, w, h, rx, ry);
            }

            return new RectanglePolygon(x, y, w, h);
        }

        // Each corner is a quarter ellipse traced as one cubic Bézier.
        private static IPath RoundedRect(float x, float y, float w, float h, float rx, float ry)
        {
            const float k = 0.5522847498f;
            var pb = new PathBuilder();
            pb.MoveTo(new PointF(x + rx, y));
            pb.LineTo(new PointF(x + w - rx, y));
            pb.AddCubicBezier(new PointF(x + w - rx, y), new PointF(x + w - rx + rx * k, y), new PointF(x + w, y + ry - ry * k), new PointF(x + w, y + ry));
            pb.LineTo(new PointF(x + w, y + h - ry));
            pb.AddCubicBezier(new PointF(x + w, y + h - ry), new PointF(x + w, y + h - ry + ry * k), new PointF(x + w - rx + rx * k, y + h), new PointF(x + w - rx, y + h));
            pb.LineTo(new PointF(x + rx, y + h));
            pb.AddCubicBezier(new PointF(x + rx, y + h), new PointF(x + rx - rx * k, y + h), new PointF(x, y + h - ry + ry * k), new PointF(x, y + h - ry));
            pb.LineTo(new PointF(x, y + ry));
            pb.AddCubicBezier(new PointF(x, y + ry), new PointF(x, y + ry - ry * k), new PointF(x + rx - rx * k, y), new PointF(x + rx, y));
            pb.CloseFigure();
            return pb.Build();
        }
    }

    // SVG 2 §§10.3–10.4: the equivalent path starts at three o'clock and runs clockwise.
    private static IPath? Oval(float cx, float cy, float rx, float ry)
    {
        if (rx <= 0 || ry <= 0)
        {
            return null;
        }

        const float k = 0.5522847498f;
        var right = new PointF(cx + rx, cy);
        var bottom = new PointF(cx, cy + ry);
        var left = new PointF(cx - rx, cy);
        var top = new PointF(cx, cy - ry);
        var path = new PathBuilder();
        path.MoveTo(right);
        path.AddCubicBezier(right, new PointF(right.X, cy + ry * k), new PointF(cx + rx * k, bottom.Y), bottom);
        path.AddCubicBezier(bottom, new PointF(cx - rx * k, bottom.Y), new PointF(left.X, cy + ry * k), left);
        path.AddCubicBezier(left, new PointF(left.X, cy - ry * k), new PointF(cx - rx * k, top.Y), top);
        path.AddCubicBezier(top, new PointF(cx + rx * k, top.Y), new PointF(right.X, cy - ry * k), right);
        path.CloseFigure();
        return path.Build();
    }

    public sealed record Circle(SvgLength? Cx, SvgLength? Cy, SvgLength? R) : SvgGeometry
    {
        public override bool UsesViewport => Cx?.UsesViewport == true || Cy?.UsesViewport == true || R?.UsesViewport == true;

        public override IPath? Build(Vector2 viewport)
        {
            var cx = Cx?.Resolve(viewport.X) ?? 0;
            var cy = Cy?.Resolve(viewport.Y) ?? 0;
            // SVG 1.1 §10.4: a percentage r is of the normalized viewport diagonal.
            var r = R?.Resolve(MathF.Sqrt(((viewport.X * viewport.X) + (viewport.Y * viewport.Y)) / 2f)) ?? 0;
            return Oval(cx, cy, r, r);
        }
    }

    public sealed record Ellipse(SvgLength? Cx, SvgLength? Cy, SvgLength? Rx, SvgLength? Ry) : SvgGeometry
    {
        public override bool UsesViewport => Cx?.UsesViewport == true || Cy?.UsesViewport == true || Rx?.UsesViewport == true || Ry?.UsesViewport == true;

        public override IPath? Build(Vector2 viewport)
        {
            var cx = Cx?.Resolve(viewport.X) ?? 0;
            var cy = Cy?.Resolve(viewport.Y) ?? 0;
            var rx = Rx?.Resolve(viewport.X) ?? Ry?.Resolve(viewport.Y) ?? 0;
            var ry = Ry?.Resolve(viewport.Y) ?? rx;
            return Oval(cx, cy, rx, ry);
        }
    }

    public sealed record Line(SvgLength? X1, SvgLength? Y1, SvgLength? X2, SvgLength? Y2) : SvgGeometry
    {
        public override bool UsesViewport => X1?.Percent == true || Y1?.Percent == true || X2?.Percent == true || Y2?.Percent == true;

        public override IPath? Build(Vector2 viewport)
        {
            var pb = new PathBuilder();
            pb.AddLine(
                new PointF(X1?.Resolve(viewport.X) ?? 0, Y1?.Resolve(viewport.Y) ?? 0),
                new PointF(X2?.Resolve(viewport.X) ?? 0, Y2?.Resolve(viewport.Y) ?? 0));
            return pb.Build();
        }
    }

    /// <summary>A polyline, or a polygon when <paramref name="Closed"/>.</summary>
    public sealed record Poly(PointF[] Points, bool Closed) : SvgGeometry
    {
        public override bool UsesViewport => false;

        public override IPath? Build(Vector2 viewport)
        {
            if (Points.Length < 2)
            {
                return null;
            }

            var pb = new PathBuilder();
            pb.AddLines(Points);
            if (Closed)
            {
                pb.CloseFigure();
            }

            return pb.Build();
        }

        /// <summary>The coordinate pairs of a <c>points</c> attribute; an odd last number is dropped.</summary>
        public static PointF[] ParsePoints(string? s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return [];
            }

            var list = new List<PointF>();
            var nums = s.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < nums.Length; i += 2)
            {
                if (float.TryParse(nums[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && float.TryParse(nums[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                {
                    list.Add(new PointF(x, y));
                }
            }

            return [.. list];
        }
    }

    /// <summary>A <c>&lt;path&gt;</c>'s parsed <c>d</c>, null when it draws nothing.</summary>
    public sealed record PathData(IPath? Path, Vector2? Start) : SvgGeometry
    {
        public override bool UsesViewport => false;

        public override IPath? Build(Vector2 viewport) => Path;

        public static PathData Parse(string? d)
        {
            var (path, start) = SvgPathParser.ParseGeometry(d);
            return new PathData(path, start);
        }
    }
}

/// <summary>A shape's painted bounds in root user space, for a root viewport of <see cref="Viewport"/>.</summary>
internal sealed record SvgRetainedBounds(RectangleF Root, Vector2 Viewport);
