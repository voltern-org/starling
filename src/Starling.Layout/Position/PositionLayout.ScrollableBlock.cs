// SPDX-License-Identifier: Apache-2.0
using Starling.Layout.Block;
using Starling.Layout.Compositor;
using Starling.Layout.Scroll;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    // CSS Position 4 §2. The containing block covers the scroll container's
    // in-flow content and floats, before relative shifts or transforms.
    // Overflow from positioned boxes cannot feed back into their sizing.
    private static Rect ScrollableBlock(Box.Box? container, Box.Box root, Rect local)
    {
        if (container is null)
        {
            var frame = NaturalFrameOf(root);
            var left = Math.Min(local.X, frame.X - root.Margin.Left);
            var top = Math.Min(local.Y, frame.Y - root.Margin.Top);
            var right = Math.Max(local.Right, frame.Right + root.Margin.Right);
            var bottom = Math.Max(local.Bottom, frame.Bottom + root.Margin.Bottom);
            return new Rect(left, top, right - left, bottom - top);
        }
        if (!BoxCoordinates.ScrollsOverflow(container.Style))
        {
            return local;
        }

        var (reverseX, reverseY) = ScrollOverflowMeasurer.ReversedAxes(container);
        var flags = (reverseX ? 1 : 0) | (reverseY ? 2 : 0);
        Span<double> edges = stackalloc double[68];
        edges[0] = 0;
        edges[1] = 0;
        edges[2] = local.Width;
        edges[3] = local.Height;
        var count = 4;
        foreach (var child in container.Children)
        {
            if (child is Box.TextBox || BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }
            var frame = NaturalFrameOf(child);
            edges[count++] = frame.X - ScrollOverflowMeasurer.LeftMargin(container, child);
            edges[count++] = frame.Y - child.Margin.Top;
            edges[count++] = frame.Right + child.Margin.Right + container.Padding.Horizontal;
            edges[count++] = frame.Bottom + ScrollOverflowMeasurer.BottomMargin(child) + container.Padding.Vertical;
            if (count == edges.Length)
            {
                Extend(edges, flags);
                count = 4;
            }
        }
        if (count > 4)
        {
            Extend(edges[..count], flags);
        }
        return new Rect(local.X + edges[0], local.Y + edges[1], edges[2] - edges[0], edges[3] - edges[1]);
    }

    private static void Extend(Span<double> edges, int flags)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.AnchorScroll(flags, edges) == true)
        {
            return;
        }
#endif
        for (var i = 4; i < edges.Length; i += 4)
        {
            if ((flags & 1) != 0)
            {
                edges[0] = Math.Min(edges[0], edges[i]);
            }
            else
            {
                edges[2] = Math.Max(edges[2], edges[i + 2]);
            }
            if ((flags & 2) != 0)
            {
                edges[1] = Math.Min(edges[1], edges[i + 1]);
            }
            else
            {
                edges[3] = Math.Max(edges[3], edges[i + 3]);
            }
        }
    }
}
