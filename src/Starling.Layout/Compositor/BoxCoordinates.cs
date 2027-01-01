// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Scroll;

namespace Starling.Layout.Compositor;

/// <summary>
/// The rules that place a box in its parent's coordinate space, shared by
/// paint, hit testing and script geometry. Paint and hit testing apply them
/// top-down; <see cref="Map(Box.Box, Box.Box?, TransformInputs, ScrollStateStore?, bool)"/>
/// applies them bottom-up. One step from a box to its parent is: the box's
/// transform about its border box, its frame offset, its sticky shift, the
/// parent's border and padding, and the parent's scroll offset. An
/// ancestor's scroll offset and overflow clip apply only when the ancestor is
/// in the box's containing block chain (CSS Overflow 3 §3, CSS Position 3
/// §3.1), so an absolutely positioned box skips scrollers below its
/// containing block and a viewport-fixed box skips every scroller.
/// </summary>
public static class BoxCoordinates
{
    /// <summary>True for <c>position: sticky</c>.</summary>
    public static bool IsSticky(ComputedStyle? style)
        => style?.Get(PropertyId.Position) is CssKeyword { Name: var name }
           && name.Equals("sticky", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when either overflow axis allows programmatic scrolling,
    /// so the box translates its content by its scroll offset.</summary>
    public static bool ScrollsOverflow(ComputedStyle? style)
        => style is not null && (IsScrollKeyword(style.Get(PropertyId.OverflowX)) || IsScrollKeyword(style.Get(PropertyId.OverflowY)));

    internal static bool ScrollsContents(Box.Box box, ComputedStyle? style)
        => ScrollsOverflow(style) || box.ScrollsInput;

    /// <summary>True when either overflow axis is not <c>visible</c>, so the
    /// box clips its content to its border box.</summary>
    public static bool ClipsOverflow(ComputedStyle? style)
        => style is not null && (ClipsAxis(style.Get(PropertyId.OverflowX)) || ClipsAxis(style.Get(PropertyId.OverflowY)));

    /// <summary>True when overflow or paint containment clips the descendants of the box.</summary>
    public static bool ClipsContents(Box.Box box, ComputedStyle style)
        => ClipsOverflow(style) || box.HasPaintContainment(style);

    /// <summary>
    /// True when <paramref name="ancestor"/>, an ancestor of
    /// <paramref name="box"/>, lies strictly between the box and its
    /// containing block, so the ancestor's scroll offset and clip do not
    /// apply to the box. A box whose containing block is the initial
    /// containing block or the viewport escapes every element ancestor.
    /// </summary>
    public static bool Escapes(Box.Box box, Box.Box ancestor)
    {
        var containingBlock = box.ContainingBlockBox;
        if (ReferenceEquals(containingBlock, box.Parent))
        {
            return false;
        }

        if (containingBlock is null)
        {
            return true;
        }

        if (ReferenceEquals(ancestor, containingBlock))
        {
            return false;
        }

        for (var b = ancestor.Parent; b is not null; b = b.Parent)
        {
            if (ReferenceEquals(b, containingBlock))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The border-box origin of <paramref name="box"/> in the unscrolled
    /// layout, from the root's origin, before sticky shifts and transforms.
    /// A viewport-fixed box's origin is its offset from the viewport.
    /// </summary>
    public static (double X, double Y) LayoutOrigin(Box.Box box)
    {
        var x = 0d;
        var y = 0d;
        for (var current = box; ;)
        {
            x += current.Frame.X;
            y += current.Frame.Y;
            if (current.Parent is not { } parent)
            {
                return (x, y);
            }

            x += parent.Border.Left + parent.Padding.Left;
            y += parent.Border.Top + parent.Padding.Top;
            current = parent;
        }
    }

    /// <summary>
    /// Maps the border-box space of <paramref name="box"/> to the viewport,
    /// or to the border-box space of <paramref name="ancestor"/> when it is
    /// given. The ancestor's own scroll offset applies when it is in the box's
    /// containing block chain. Without an ancestor, the root scroll offset
    /// applies unless the chain is anchored to the viewport. The walk is
    /// proportional to depth, allocates nothing and multiplies matrices only
    /// at transformed boxes.
    /// </summary>
    public static BoxMap Map(Box.Box box, Box.Box? ancestor, TransformInputs inputs, ScrollStateStore? scroll)
        => Map(box, ancestor, inputs, scroll, ignoreSticky: false);

    /// <summary>Maps as <see cref="Map(Box.Box, Box.Box?, TransformInputs, ScrollStateStore?)"/>
    /// does, leaving out sticky shifts when <paramref name="ignoreSticky"/> is true.</summary>
    public static BoxMap Map(Box.Box box, Box.Box? ancestor, TransformInputs inputs, ScrollStateStore? scroll, bool ignoreSticky)
        => MapWithin(box, ancestor, inputs, scroll, excludeSharedScroll: false, ignoreSticky: ignoreSticky);

    // Anchors and positioned boxes move together inside the containing
    // block's own scrollport. Only intervening scroll offsets apply there.
    internal static BoxMap MapWithin(Box.Box box, Box.Box? ancestor, TransformInputs inputs, ScrollStateStore? scroll,
        bool excludeSharedScroll, bool ignoreSticky)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        var styleOf = inputs.StyleOf;
        var map = new BoxMapBuilder();
        var sticky = !ignoreSticky && scroll is { HasStickyEntries: true } ? scroll : null;
        var nextInChain = box.ContainingBlockBox;
        var inChain = true;
        var anchoredToViewport = box.FixedToViewport;
        for (var current = box; ;)
        {
            if (BoxTransform.TryGetLocalMatrix(current, inputs) is { } matrix)
            {
                map.Transform(matrix);
            }

            map.Translate(current.Frame.X, current.Frame.Y);
            if (inChain && sticky is not null && current.Element is { } element && IsSticky(styleOf(current)))
            {
                var (sx, sy) = sticky.GetStickyShift(element);
                map.Translate(sx, sy);
            }

            if (current.Parent is not { } parent)
            {
                break;
            }

            map.Translate(parent.Border.Left + parent.Padding.Left, parent.Border.Top + parent.Padding.Top);
            inChain = ReferenceEquals(parent, nextInChain);
            if (inChain)
            {
                if (scroll is not null && (!excludeSharedScroll || !ReferenceEquals(parent, ancestor))
                    && parent.Element is { } scroller && ScrollsContents(parent, styleOf(parent)))
                {
                    var (ox, oy) = scroll.GetOffset(scroller);
                    map.Translate(-ox, -oy);
                }

                nextInChain = parent.ContainingBlockBox;
                anchoredToViewport = parent.FixedToViewport;
            }

            if (ReferenceEquals(parent, ancestor))
            {
                return map.Build();
            }

            if ((parent.Element is not null || parent.Generated is not null)
                && !BoxTransform.UsesPreserveThreeD(parent, inputs))
            {
                map.Flatten();
            }

            current = parent;
        }

        if (ancestor is null && !anchoredToViewport && scroll is not null && !excludeSharedScroll)
        {
            var root = scroll.Root;
            map.Translate(-root.OffsetX, -root.OffsetY);
        }

        return map.Build();
    }

    internal static bool IsScrollKeyword(CssValue? value)
        => value is CssKeyword { Name: var n }
           && (n.Equals("scroll", StringComparison.OrdinalIgnoreCase) || n.Equals("auto", StringComparison.OrdinalIgnoreCase)
               || n.Equals("hidden", StringComparison.OrdinalIgnoreCase));

    private static bool ClipsAxis(CssValue? value)
        => value is CssKeyword { Name: var n }
           && (IsScrollKeyword(value)
               || n.Equals("clip", StringComparison.OrdinalIgnoreCase));

    /// <summary>Accumulates translations until the first transform, then a 3D matrix until flattening drops depth.</summary>
    private struct BoxMapBuilder
    {
        private static readonly Css.Transforms.TransformMatrix Flattened = Css.Transforms.TransformMatrix.Scale(1, 1, 0);
        private double _dx;
        private double _dy;
        private Css.Transforms.TransformMatrix? _matrix;

        public void Translate(double x, double y)
        {
            if (_matrix is { } matrix)
            {
                _matrix = Css.Transforms.TransformMatrix.Translate(x, y, 0).Multiply(matrix);
            }
            else
            {
                _dx += x;
                _dy += y;
            }
        }

        public void Transform(in Css.Transforms.TransformMatrix matrix)
        {
            _matrix = _matrix is { } current
                ? matrix.Multiply(current)
                : matrix.Multiply(Css.Transforms.TransformMatrix.Translate(_dx, _dy, 0));
            _dx = 0;
            _dy = 0;
        }

        public void Flatten()
        {
            if (_matrix is { } matrix)
            {
                _matrix = Flattened.Multiply(matrix);
            }
        }

        public readonly BoxMap Build() => _matrix is { } matrix ? new BoxMap(PlaneMap.FromMatrix(matrix)) : new BoxMap(_dx, _dy);
    }
}

/// <summary>
/// A map from a box's border-box space to the space
/// <see cref="BoxCoordinates.Map(Box.Box, Box.Box?, TransformInputs, ScrollStateStore?, bool)"/>
/// targeted: a translation when no box on the way is transformed, else a plane map.
/// </summary>
public readonly struct BoxMap
{
    private readonly double _dx;
    private readonly double _dy;
    private readonly PlaneMap _plane;

    internal BoxMap(double dx, double dy)
    {
        _dx = dx;
        _dy = dy;
        IsTranslation = true;
    }

    internal BoxMap(PlaneMap plane)
    {
        _plane = plane;
        IsTranslation = false;
    }

    /// <summary>True when the map only translates.</summary>
    public bool IsTranslation { get; }

    /// <summary>The image of (<paramref name="x"/>, <paramref name="y"/>);
    /// false when the point lies behind the viewer.</summary>
    public bool TryMapPoint(double x, double y, out double mappedX, out double mappedY)
    {
        if (IsTranslation)
        {
            mappedX = x + _dx;
            mappedY = y + _dy;
            return true;
        }

        var (px, py, w) = _plane.Apply(x, y);
        mappedX = px / w;
        mappedY = py / w;
        return w > 0 && double.IsFinite(mappedX) && double.IsFinite(mappedY);
    }

    /// <summary>The point of the box's border-box space that maps to
    /// (<paramref name="x"/>, <paramref name="y"/>). False when the box is
    /// seen edge-on there.</summary>
    public bool TryMapBack(double x, double y, out double localX, out double localY)
    {
        if (IsTranslation)
        {
            localX = x - _dx;
            localY = y - _dy;
            return true;
        }

        return _plane.TryInvert(x, y, out localX, out localY);
    }

    /// <summary>
    /// The axis-aligned bounds of the image of <paramref name="rect"/>. Parts
    /// of a perspective quad behind the viewer are cut off at the viewer's
    /// plane. A rect wholly behind the viewer maps to an empty rect at the
    /// image of its origin's direction, which is zero.
    /// </summary>
    public Rect MapBounds(Rect rect)
    {
        if (IsTranslation)
        {
            return new Rect(rect.X + _dx, rect.Y + _dy, rect.Width, rect.Height);
        }

        Span<(double X, double Y, double W)> corners = stackalloc (double, double, double)[4];
        corners[0] = _plane.Apply(rect.X, rect.Y);
        corners[1] = _plane.Apply(rect.X + rect.Width, rect.Y);
        corners[2] = _plane.Apply(rect.X + rect.Width, rect.Y + rect.Height);
        corners[3] = _plane.Apply(rect.X, rect.Y + rect.Height);

        // Sutherland–Hodgman against W ≥ ε: each edge adds at most one vertex.
        const double nearW = 1e-6;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < 4; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) & 3];
            if (a.W >= nearW)
            {
                Include(a.X / a.W, a.Y / a.W);
            }

            if ((a.W >= nearW) != (b.W >= nearW))
            {
                var t = (nearW - a.W) / (b.W - a.W);
                Include((a.X + (t * (b.X - a.X))) / nearW, (a.Y + (t * (b.Y - a.Y))) / nearW);
            }
        }

        return double.IsPositiveInfinity(minX) ? default : new Rect(minX, minY, Extent(maxX - minX), Extent(maxY - minY));

        // Composed rotations can leave an integral extent one representable value off.
        static double Extent(double value)
        {
            var integer = Math.Round(value);
            return Math.Abs(value - integer) <= Math.BitIncrement(value) - value ? integer : value;
        }

        void Include(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                return;
            }

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
    }
}
