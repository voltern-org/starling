// SPDX-License-Identifier: Apache-2.0
using Starling.Layout.Tree;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Box;

namespace Starling.Paint.DisplayList;

/// <summary>
/// The display list of the last frame, which the next frame takes with new
/// transforms, opacities and filters when only those change on known elements,
/// and the paint order of the last whole frame painted at the boxes' own styles,
/// which a region repaint replays.
/// </summary>
public sealed class RetainedDisplayList
{
    private DisplayListBuilder.Patchable? _patchable;
    private object? _builtFor;

    internal DisplayListBuilder.RetainedPaintOrder PaintOrder { get; } = new();

    /// <summary>Drops the last list, the paint order and the boxes they were built from, so the next frame builds again.</summary>
    public void Clear()
    {
        _patchable = null;
        _builtFor = null;
        PaintOrder.Clear();
    }

    /// <summary>Drops the paint order, for a frame that paints from anything but the boxes it recorded.</summary>
    public void ForgetPaintOrder() => PaintOrder.Clear();

    /// <summary>
    /// Records that <paramref name="box"/>, in the tree the paint order was recorded from,
    /// took its current style in place of <paramref name="before"/> with its geometry kept.
    /// A change to how it forms or paints its stacking context drops the paint order.
    /// </summary>
    public void Restyled(Box box, ComputedStyle before)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(before);
        if (PaintOrder.IsEmpty)
        {
            return;
        }

        if (box.Style is not { } after || Starling.Layout.Compositor.StackingOrder.ChangesContexts(before, after))
        {
            PaintOrder.Clear();
            return;
        }

        PaintOrder.Restyled(box);
    }

    /// <summary>
    /// The display list for a frame of <paramref name="root"/>.
    /// <paramref name="inputs"/> identifies everything but the styles that the
    /// list was built from: the layout version, viewport, scroll offsets and
    /// images. When it equals the last frame's and <paramref name="changing"/>
    /// names the elements whose styles changed since, each only in properties
    /// <see cref="DisplayListBuilder.IsPatchable"/> accepts, the last list is
    /// patched in place. Otherwise the list is built again. Null
    /// <paramref name="changing"/> means any style may have changed.
    /// <paramref name="overlayScrollbars"/> is the scroll store whose scroll
    /// containers and document scroller paint overlay scrollbars; null paints
    /// none. <paramref name="inputs"/> must then also change when its scroll
    /// geometry does.
    /// </summary>
    /// <remarks>The returned list is the one the next frame patches, so read
    /// it before asking for the next frame.</remarks>
    public DisplayList Frame(
        object inputs,
        IReadOnlySet<Element>? changing,
        BlockBox root,
        Rect? viewport,
        Func<Box, ComputedStyle?> styleOf,
        IImageResolver? images = null,
        Func<Element, (double X, double Y)>? scrollOffsets = null,
        Rect? canvasRect = null,
        Func<Element, (double X, double Y)>? stickyShifts = null,
        CancellationToken abort = default,
        Starling.Layout.Scroll.ScrollStateStore? overlayScrollbars = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(styleOf);
        PaintOrder.Clear();
        if (changing is not null && _patchable is { } patchable && Equals(_builtFor, inputs)
            && patchable.TryPatch(changing, styleOf))
        {
            return patchable.List;
        }

        var builder = new DisplayListBuilder(abort) { OverlayScrollbars = overlayScrollbars };
        var list = builder.BuildPatchable(root, viewport, styleOf, images, scrollOffsets, canvasRect, stickyShifts, changing, out _patchable);
        _builtFor = changing is null ? null : inputs;
        return list;
    }
}
