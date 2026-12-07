// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;

namespace Starling.Paint.DisplayList;

/// <summary>The shape a box that clips its overflow clips its content to, shared by paint and hit testing.</summary>
public static class OverflowClipShape
{
    /// <summary>
    /// The clip of <paramref name="box"/>, whose border box is at
    /// (<paramref name="frameX"/>, <paramref name="frameY"/>). Overflow that
    /// hides or scrolls clips at the padding edge, its corners the inner
    /// border radii (CSS Overflow 3 §3.1, CSS Backgrounds 3 §5.2), so content
    /// never covers the box's border. A replaced element clips at its border
    /// box. <c>overflow: clip</c> clips at its <see cref="OverflowClipEdge"/>, on
    /// its clipped axes only. With both axes clipped, its corners follow the
    /// border radii moved to the reference box, then outset by the margin
    /// (CSS Backgrounds 3 §5.2, CSS Overflow 4 §3.2).
    /// </summary>
    public static (Rect Bounds, CornerRadii Radii) Of(Box box, ComputedStyle style, double frameX, double frameY)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(style);
        var border = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);
        var radii = CornerRadii.FromStyle(style, border.Width, border.Height);
        if (OverflowClipEdge.Of(box, style, frameX, frameY) is not { } edge)
        {
            if (box.Kind is BoxKind.Replaced)
            {
                return (border, radii);
            }

            var padding = new Rect(
                frameX + box.Border.Left,
                frameY + box.Border.Top,
                Math.Max(0, box.Frame.Width - box.Border.Left - box.Border.Right),
                Math.Max(0, box.Frame.Height - box.Border.Top - box.Border.Bottom));
            return (padding, Inset(radii, box.Border.Left, box.Border.Top, box.Border.Right, box.Border.Bottom, outset: 0));
        }

        if (!edge.ClipsX || !edge.ClipsY || radii.IsZero)
        {
            return (edge.ToRect(), CornerRadii.None);
        }

        double left = 0, top = 0, right = 0, bottom = 0;
        if (edge.Reference is not OverflowClipBox.BorderBox)
        {
            (left, top, right, bottom) = (box.Border.Left, box.Border.Top, box.Border.Right, box.Border.Bottom);
        }

        if (edge.Reference is OverflowClipBox.ContentBox)
        {
            left += box.Padding.Left;
            top += box.Padding.Top;
            right += box.Padding.Right;
            bottom += box.Padding.Bottom;
        }

        return (edge.ToRect(), Inset(radii, left, top, right, bottom, edge.Margin));
    }

    /// <summary>
    /// The union of the fragment overflow clips in the space of the specified
    /// border-box origin. Returns null for a box without block fragments.
    /// </summary>
    public static ClipShape? ForFragments(Box box, ComputedStyle style, double frameX, double frameY)
    {
        if (box.BlockFragments is not { } fragments)
        {
            return null;
        }

        var edge = OverflowClipEdge.Of(box, style, frameX, frameY);
        var reference = edge?.Reference ?? OverflowClipBox.PaddingBox;
        var clipMargin = edge?.Margin ?? 0;
        var margin = new Edges(clipMargin, clipMargin, clipMargin, clipMargin);
        var clone = style.Get(PropertyId.BoxDecorationBreak) is CssKeyword { Name: "clone" };
        var parts = new List<ClipShape>(fragments.Count);
        foreach (var fragment in fragments)
        {
            var bounds = fragment.BorderBox.Translate(frameX, frameY);
            var border = clone ? box.Border : fragment.SliceEdges(box.Border);
            var padding = clone ? box.Padding : fragment.SliceEdges(box.Padding);
            var outset = fragment.SliceEdges(margin);
            var insets = reference switch
            {
                OverflowClipBox.BorderBox => Edges.Zero,
                OverflowClipBox.ContentBox => new Edges(border.Top + padding.Top, border.Right + padding.Right,
                    border.Bottom + padding.Bottom, border.Left + padding.Left),
                _ => border,
            };
            var left = edge is { ClipsX: false } ? -OverflowClipEdge.Unbounded : bounds.X + insets.Left - outset.Left;
            var right = edge is { ClipsX: false } ? OverflowClipEdge.Unbounded : bounds.Right - insets.Right + outset.Right;
            var top = edge is { ClipsY: false } ? -OverflowClipEdge.Unbounded : bounds.Y + insets.Top - outset.Top;
            var bottom = edge is { ClipsY: false } ? OverflowClipEdge.Unbounded : bounds.Bottom - insets.Bottom + outset.Bottom;

            if (right > left && bottom > top)
            {
                var radii = edge is { ClipsX: false } or { ClipsY: false }
                    ? CornerRadii.None
                    : Inset(CornerRadii.FromBlockFragment(style, fragment),
                        insets.Left, insets.Top, insets.Right, insets.Bottom, clipMargin);
                parts.Add(new ClipShape.RoundedBox(new Rect(left, top, right - left, bottom - top), radii));
            }
        }

        return parts.Count switch
        {
            0 => ClipShape.Empty.Instance,
            1 => parts[0],
            _ => new ClipShape.Union(parts),
        };
    }

    /// <summary>
    /// The border radii moved in by each side's inset, then out by
    /// <paramref name="outset"/> where a corner stays rounded.
    /// </summary>
    private static CornerRadii Inset(CornerRadii radii, double left, double top, double right, double bottom, double outset)
    {
        double Adjust(double radius, double inset)
        {
            var inner = Math.Max(0, radius - inset);
            return inner > 0 ? inner + outset : 0;
        }

        return new CornerRadii(
            Adjust(radii.TopLeftX, left), Adjust(radii.TopLeftY, top),
            Adjust(radii.TopRightX, right), Adjust(radii.TopRightY, top),
            Adjust(radii.BottomRightX, right), Adjust(radii.BottomRightY, bottom),
            Adjust(radii.BottomLeftX, left), Adjust(radii.BottomLeftY, bottom));
    }
}
