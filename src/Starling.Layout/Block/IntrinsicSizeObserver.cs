// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

/// <summary>CSS Sizing 4 §5.2.1. The remembered size belongs to the element
/// and survives replacement of its principal box.</summary>
internal sealed class IntrinsicSizeObserver
{
    private sealed class Dimensions
    {
        internal double? Inline;
        internal double? Block;
        internal bool Offscreen;
    }

    private static readonly ConditionalWeakTable<Element, Dimensions> Sizes = new();
    private readonly HashSet<Element> _recorded = new(ReferenceEqualityComparer.Instance);

    internal bool HasSizes => _recorded.Count != 0;

    private static bool Automatic(CssValue? value)
        => value is CssValueList { Values: [CssKeyword { Name: "auto" }, _] };

    internal static double? Read(Box.Box box, bool horizontal)
    {
        if (box.Element is not null && Sizes.TryGetValue(box.Element, out var dimensions)
            && (box.SkipsContents(box.Style) || (dimensions.Offscreen && box.Style?.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" })))
        {
            return horizontal != IntrinsicSizes.VerticalInlineAxis(box) ? dimensions.Inline : dimensions.Block;
        }

        return null;
    }

    // Losing auto discards that axis. A disconnected element can retain its
    // dimensions until the next frame. A hidden ancestor can suppress the box
    // without disconnecting the element.
    internal void Prune(Dictionary<Element, Box.Box> boxes, bool rendering)
    {
        foreach (var element in _recorded)
        {
            if (boxes.TryGetValue(element, out var box) && box.Style is { } style)
            {
                var axes = ObservedAxes(box, style);
                if (Sizes.TryGetValue(element, out var size))
                {
                    if (!axes.Inline)
                    {
                        size.Inline = null;
                    }
                    if (!axes.Block)
                    {
                        size.Block = null;
                    }
                    if (size.Inline.HasValue || size.Block.HasValue)
                    {
                        continue;
                    }
                }
            }
            else if (!rendering || element.IsConnected)
            {
                continue;
            }

            Sizes.Remove(element);
            _recorded.Remove(element);
        }
    }

    internal bool Snapshot(Dictionary<Element, Box.Box> boxes, Func<Box.Box, bool> offscreen)
    {
        var refresh = false;
        Prune(boxes, rendering: true);
        foreach (var (element, box) in boxes)
        {
            if (box.Style is not { } style || box.SkipsContents(style))
            {
                continue;
            }

            var axes = ObservedAxes(box, style);
            if ((!axes.Inline && !axes.Block) || !IntrinsicSizes.ContainmentApplies(box))
            {
                continue;
            }

            var size = Sizes.GetOrCreateValue(element);
            _recorded.Add(element);
            var wasOffscreen = size.Offscreen;
            size.Offscreen = offscreen(box);
            if (style.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" } && wasOffscreen)
            {
                // The current layout still uses the remembered size. Measure
                // the fallback on the first fresh layout after re-entry.
                refresh |= !size.Offscreen;
                continue;
            }
            var (width, height) = UnfragmentedSize(box);
            width = Math.Max(0, width - box.Padding.Horizontal - box.Border.Horizontal);
            height = Math.Max(0, height - box.Padding.Vertical - box.Border.Vertical);
            var vertical = IntrinsicSizes.VerticalInlineAxis(box);
            size.Inline = axes.Inline ? (vertical ? height : width) : null;
            size.Block = axes.Block ? (vertical ? width : height) : null;
        }
        return refresh;
    }

    // The union of a fragmented box includes space between columns. Use
    // the original block offsets and the widest inline extent instead.
    private static (double Width, double Height) UnfragmentedSize(Box.Box box)
    {
        if (box.BlockFragments is not { Count: > 0 } fragments)
        {
            return (box.Frame.Width, box.Frame.Height);
        }

        var last = fragments[^1];
        var vertical = last.Axis != BlockFragmentAxis.TopToBottom;
        var inline = 0d;
        for (var i = 0; i < fragments.Count; i++)
        {
            var rect = fragments[i].BorderBox;
            inline = Math.Max(inline, vertical ? rect.Height : rect.Width);
        }
        return vertical ? (last.BlockOffset + last.BorderBox.Width, inline) : (inline, last.BlockOffset + last.BorderBox.Height);
    }

    private static (bool Inline, bool Block) ObservedAxes(Box.Box box, ComputedStyle style)
    {
        var width = Automatic(style.Get(PropertyId.ContainIntrinsicWidth));
        var height = Automatic(style.Get(PropertyId.ContainIntrinsicHeight));
        return IntrinsicSizes.VerticalInlineAxis(box) ? (height, width) : (width, height);
    }
}
