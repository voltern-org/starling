using System.Collections.Frozen;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Inline;
using Starling.Layout.Text;
using Starling.Layout.Tree;

namespace Starling.Paint.DisplayList;

/// <summary>
/// Walks a laid-out box tree and emits a display list in paint order.
/// </summary>
/// <remarks>
/// Emits paint items for backgrounds, borders, images, text, shadows,
/// transforms, and scroll clips.
/// </remarks>
public sealed partial class DisplayListBuilder
{
    /// <summary>
    /// Overdraw margin (CSS px) added around the viewport before culling.
    /// Items whose AABB falls within this margin of the visible region are
    /// still emitted so partial-pixel scroll and sub-pixel rounding don't pop
    /// content at the edges.
    /// </summary>
    private const double OverdrawMargin = 64d;

    // Chrome's range control colors in a light color scheme.
    private static readonly CssColor RangeAccentColor = new(0, 117, 255, 255);
    private static readonly CssColor RangeTrackColor = new(239, 239, 239, 255);
    private static readonly CssColor RangeTrackBorderColor = new(178, 178, 178, 255);

    /// <summary>Host abort signal — see Painter.LayoutDocumentWithStyle.
    /// Observed by the box-tree walk so a Stop arriving during paint of a very
    /// large page unwinds between sibling boxes instead of running to completion.</summary>
    private readonly CancellationToken _abort;

    /// <summary>
    /// Page-coordinate origin of the current viewport (the scroll offset), or
    /// null when no viewport is set (full-page paint). Used to anchor
    /// <c>position: fixed</c> subtrees to the viewport instead of the page —
    /// the layout pass writes their frame in viewport-relative coordinates
    /// against the initial containing block, and the painter translates that
    /// by (viewport.X, viewport.Y) so the box paints at the right page coord
    /// for the current scroll position.
    /// </summary>
    private double _viewportX;
    private double _viewportY;
    private bool _hasViewport;

    /// <summary>
    /// Lookup that, for a given Element, returns its current local scroll
    /// offset inside an <c>overflow: scroll | auto</c> container. The painter
    /// emits a translation transform of <c>(-X, -Y)</c> around the container's
    /// children so the scrolled-to portion lands inside the container's
    /// (cull-clipped) frame. Null when the host doesn't track per-element
    /// scrolling (tests / headless renders), in which case every container is
    /// painted at offset (0, 0).
    /// </summary>
    private Func<Element, (double X, double Y)>? _scrollOffsets;

    /// <summary>
    /// Per-element <c>position: sticky</c> paint shift, read from the same
    /// scroll store the offsets come from (<c>ScrollStateStore.GetStickyShift</c>
    /// shape). Layout keeps sticky frames
    /// natural; this builder offsets the box's paint origin by the shift, so
    /// the whole subtree (and any CSS transform bracket, whose origin derives
    /// from the shifted frame) composes with it. Null when the host has no
    /// scroll model — sticky then arrived pre-shifted by the layout fallback.
    /// </summary>
    private Func<Element, (double X, double Y)>? _stickyShifts;

    private TransformInputs _transformInputs = TransformInputs.LayoutStyles;

    // Set when a descendant closed clip brackets opened outside the stacking
    // context being painted, so the context cannot be wrapped in a group.
    private bool _escapedOpenClips;

    // CSS 2.1 §14.2 / CSS Backgrounds 3 §2.11.2 — the box whose
    // background-color was promoted to the canvas for this Build pass. Its own
    // background-color paint is suppressed so translucent colors are not
    // blended twice. Null when no canvas rect was supplied or no box donates.
    private Box? _canvasDonor;

    internal bool TransparentCanvas { get; init; }

    // The root of this Build pass. Its group is the output surface, which is
    // already isolated (Compositing 1).
    private Box? _root;

    // Blended groups emitted since the nearest enclosing isolated group
    // opened. A stacking context that sees this rise across its subtree must
    // isolate so those groups blend only with its own content.
    private int _unisolatedBlendGroups;

    // Backdrop filter items emitted in this Build pass. A backdrop root sees
    // this rise across its descendants when one of them reads its backdrop.
    private int _backdropFilters;

    // The 3D rendering context whose planes are being painted, if any. A
    // box that takes part in it is queued as its own plane, not painted into
    // its parent's.
    private ThreeDContext? _threeD;

    // The matrix of the plane whose items are being painted, or null outside a context.
    private TransformMatrix? _paintPlaneMatrix;

    public DisplayListBuilder() : this(CancellationToken.None) { }

    public DisplayListBuilder(CancellationToken abort)
    {
        _abort = abort;
    }

    /// <summary>
    /// Builds a display list from a laid-out box tree (no culling — every item
    /// is emitted). <paramref name="styleOverride"/> is an optional per-box
    /// hook used to swap in fresh styles without re-laying out — interactive
    /// shells call it with hover/focus-recascaded styles so
    /// <c>a:hover { color: red }</c> repaints in red at the same glyph
    /// positions. Returning <c>null</c> for a box keeps the layout-time
    /// <see cref="Box.Style"/>.
    /// </summary>
    public DisplayList Build(BlockBox root, Func<Box, ComputedStyle?>? styleOverride = null, IImageResolver? images = null)
        => Build(root, viewport: null, styleOverride, images, scrollOffsets: null);

    /// <summary>
    /// Builds a display list, optionally culling to a page-coordinate
    /// <paramref name="viewport"/>. When <paramref name="viewport"/> is
    /// non-null only items whose (post-transform) page-coordinate AABB
    /// intersects the viewport (expanded by <see cref="OverdrawMargin"/>) are
    /// emitted, and transformed subtrees with no surviving items skip their
    /// <see cref="PushTransform"/>/<see cref="PopTransform"/> bracket entirely
    /// so the cost stays O(items on screen). When null, every item is emitted
    /// (the full-page behavior the headless screenshot path relies on).
    /// </summary>
    public DisplayList Build(BlockBox root, Rect? viewport, Func<Box, ComputedStyle?>? styleOverride = null, IImageResolver? images = null, Func<Element, (double X, double Y)>? scrollOffsets = null, Rect? canvasRect = null, Func<Element, (double X, double Y)>? stickyShifts = null)
    {
        _stickyShifts = stickyShifts;
        _transformInputs = new TransformInputs(
            styleOverride is null ? static b => b.Style : b => styleOverride(b) ?? b.Style,
            scrollOffsets);
        ArgumentNullException.ThrowIfNull(root);
        var list = new DisplayList();
        _canvasDonor = null;
        _root = root;
        _unisolatedBlendGroups = 0;
        _lineInk.Clear();
        _decorationInsets?.Clear();
        _fixedBackgroundArea = canvasRect ?? viewport ?? new Rect(0, 0, root.Frame.Width, root.Frame.Height);
        Rect? cull = viewport is { } v
            ? new Rect(v.X - OverdrawMargin, v.Y - OverdrawMargin, v.Width + 2 * OverdrawMargin, v.Height + 2 * OverdrawMargin)
            : null;
        if (canvasRect is { Width: > 0, Height: > 0 } canvas)
        {
            // CSS Color Adjustment 1 §2.4. The canvas uses the document
            // element's scheme even if script replaces the html element.
            if (!TransparentCanvas && IsRootElement(root)
                && EffectiveStyle(root, styleOverride) is { UsesDarkColorScheme: true } rootStyle)
            {
                list.Add(new FillRect(canvas, rootStyle.CanvasColor, FillRectPixelAlignment.Preserve));
            }

            // [Spec] CSS Backgrounds 3 §3.11.1–§3.11.2: the root element's
            // background paints the whole canvas; an <html> root with no
            // background borrows the <body>'s, and the donor does not paint
            // that background again on its own box. The image layers position
            // against the root element's box.
            var donor = FindCanvasBackgroundDonor(root, styleOverride);
            if (donor is not null)
            {
                var donorStyle = EffectiveStyle(donor, styleOverride)!;
                var canvasStart = list.Items.Count;
                var canvasColor = donorStyle.GetColor(PropertyId.BackgroundColor);
                if (canvasColor.A > 0)
                {
                    list.Add(new FillRect(canvas, canvasColor, FillRectPixelAlignment.Preserve));
                }

                var rootBox = new Rect(root.Frame.X, root.Frame.Y, root.Frame.Width, root.Frame.Height);
                EmitBackgroundLayers(root, donorStyle, BackgroundBoxes.Of(root, rootBox, CornerRadii.None), canvas, canvas, list, Matrix2D.Identity, cull, images, textGroup: null);
                if (HasBlendedLayer(donorStyle.Get(PropertyId.BackgroundBlendMode)))
                {
                    WrapInBlendGroup(list, canvasStart, canvas, BlendMode.Normal);
                }

                _canvasDonor = donor;
            }
        }
        if (viewport is { } vp)
        {
            // A region repaint culls to less than the viewport, and fixed boxes still anchor to the viewport.
            var origin = canvasRect ?? vp;
            _viewportX = origin.X;
            _viewportY = origin.Y;
            _hasViewport = true;
        }
        else
        {
            _hasViewport = false;
        }
        _scrollOffsets = scrollOffsets;
        ClipFrame? open = null;
        Visit(box: root, list, originX: 0, originY: 0, current: Matrix2D.Identity, cull, clips: null, ref open, styleOverride, images);

        // A region repaint culls to part of the viewport, so the bars place against the canvas.
        if (canvasRect is { } viewportCanvas)
        {
            EmitViewportScrollbars(root, list, viewportCanvas, cull, styleOverride);
        }

        return list;
    }

    /// <summary>
    /// CSS 2.1 §14.2 — picks the box whose background-color becomes the
    /// canvas background: the root element when it has one, otherwise the
    /// root's <c>&lt;body&gt;</c> child when the root is <c>&lt;html&gt;</c>.
    /// Returns null when neither donates a visible color.
    /// </summary>
    private static Box? FindCanvasBackgroundDonor(Box root, Func<Box, ComputedStyle?>? styleOverride)
    {
        if (EffectiveStyle(root, styleOverride) is { } rootStyle && HasBackground(rootStyle))
        {
            return root;
        }

        if (root.Element is not { } rootEl
            || !string.Equals(rootEl.TagName, "html", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var body = FindBodyBox(root);
        return body is not null && EffectiveStyle(body, styleOverride) is { } style && HasBackground(style)
            ? body : null;
    }

    // Anonymous table and block boxes can sit between the html and body boxes.
    private static Box? FindBodyBox(Box parent)
    {
        foreach (var child in parent.Children)
        {
            if (child.Element is { LocalName: "body" })
            {
                return child;
            }

            if (child.Element is null && FindBodyBox(child) is { } body)
            {
                return body;
            }
        }

        return null;
    }

    private static bool HasBackground(ComputedStyle style)
        => style.GetColor(PropertyId.BackgroundColor).A > 0 || style.BackgroundLayers.Count > 0;

    private static ComputedStyle? EffectiveStyle(Box box, Func<Box, ComputedStyle?>? styleOverride)
        => styleOverride?.Invoke(box) ?? box.Style;

    /// <summary>
    /// Whether this box paints its own content (CSS 2.2 §11.2). `visibility:
    /// hidden`/`collapse` suppresses the box's own background, border, text and
    /// replaced content; children are unaffected (they may flip back to
    /// `visible`). Boxes with no style (rare) are treated as visible.
    /// </summary>
    private static bool IsSelfVisible(Box box, Func<Box, ComputedStyle?>? styleOverride)
        => EffectiveStyle(box, styleOverride) is not { } style
           || style.Get(PropertyId.Visibility) is not CssKeyword k
           || k.Name.Equals("visible", StringComparison.OrdinalIgnoreCase);

    // A column's background shows only under its cells (CSS 2.2 §17.5.1),
    // never across its whole grid area, so the column box paints nothing.
    private static bool IsTableColumn(Box box, Func<Box, ComputedStyle?>? styleOverride)
        => EffectiveStyle(box, styleOverride)?.Get(PropertyId.Display) is CssKeyword { Name: "table-column" or "table-column-group" };

    private static bool IsStickyPositioned(Box box, Func<Box, ComputedStyle?>? styleOverride)
        => EffectiveStyle(box, styleOverride) is { } style
           && style.Get(PropertyId.Position) is CssKeyword k
           && k.Name.Equals("sticky", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Paints the stacking context <paramref name="box"/> inside the ancestor
    /// clips <paramref name="clips"/>. <paramref name="open"/> is the chain of
    /// clip brackets open in <paramref name="list"/>, before and after.
    /// Descendants that escape an ancestor close its bracket and reopen it.
    /// Returns false when the box painted nothing.
    /// </summary>
    private bool Visit(Box box, DisplayList list, double originX, double originY, Matrix2D current, Rect? cull, ClipFrame? clips, ref ClipFrame? open, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        // Host abort (Stop button, navigation supersede). One check per visited
        // box keeps the cancellation latency bounded across a deep DOM without
        // touching the inner-emit hot loops below.
        _abort.ThrowIfCancellationRequested();

        var frameX = originX + box.Frame.X;
        var frameY = originY + box.Frame.Y;

        // `position: fixed` without a transformed, filtered or contained
        // ancestor anchors the box to the viewport. Layout writes the resolved
        // frame in viewport-relative coordinates, so the box sits at its layout
        // origin plus the viewport origin, whatever scrolls or sticks around it.
        // Without a viewport (full-page screenshots) fixed boxes stay at their
        // layout origin.
        if (box.FixedToViewport)
        {
            (frameX, frameY) = BoxCoordinates.LayoutOrigin(box);
            if (_hasViewport)
            {
                frameX += _viewportX;
                frameY += _viewportY;
            }
        }

        // `position: sticky`: layout left the frame at
        // its natural position; the bound scroller's live offset turns into a
        // pure paint-time translation here, exactly like the scroll offset.
        // Offsetting the paint origin shifts the box AND its whole subtree
        // (children inherit the content origin), and composes with any
        // enclosing transform bracket because items inside it are emitted in
        // these coordinates. One keyword test per element box, one store read
        // per sticky box — nothing on the sticky-free path.
        if (_stickyShifts is not null && box.Element is { } stickyElement
            && IsStickyPositioned(box, styleOverride))
        {
            var stickyShift = _stickyShifts(stickyElement);
            frameX += stickyShift.X;
            frameY += stickyShift.Y;
        }

        // The box and its subtree paint through the effective transform
        // matrix (BoxTransform). Layout is unaffected: items keep their frame
        // coordinates. A matrix that stays affine on the box's plane is a
        // vector transform bracket; a perspective map needs a warped layer.
        var transformInputs = _transformInputs;
        var backfaceHidden = BoxTransform.IsBackFaceHidden(box, transformInputs);
        var hiddenByFlatBackFace = HiddenByFlatBackFace(box);
        var patches = _patches is { } recorder && recorder.Records(box) ? recorder : null;
        if (patches is not null && (_threeD is not null || backfaceHidden || hiddenByFlatBackFace
            || BoxTransform.EstablishesThreeDContext(box, transformInputs)))
        {
            patches.Refuse();
            patches = null;
        }

        if (hiddenByFlatBackFace)
        {
            return false;
        }

        if (_threeD is { } context && BoxTransform.ThreeDContextParent(box, transformInputs) is { } contextParent
            && context.Members.TryGetValue(contextParent, out var parentMatrix))
        {
            context.Pending.Add(new PendingPlane(box, frameX, frameY, parentMatrix));
            return true;
        }

        if (BoxTransform.EstablishesThreeDContext(box, transformInputs))
        {
            PaintThreeDContext(box, list, frameX, frameY, styleOverride, images);
            return true;
        }

        Matrix2D? transformMatrix = null;
        TransformMatrix? planeMatrix = null;
        if (BoxTransform.TryGetMatrix(box, transformInputs, frameX, frameY) is { } effective)
        {
            if (!effective.TryInvert(out _))
            {
                patches?.Refuse();
                return false;
            }

            if (!TryAffineOnPlane(effective, out var affine))
            {
                planeMatrix = effective;
            }
            else if (!affine.IsIdentity)
            {
                transformMatrix = affine;
            }
        }

        var transformed = transformMatrix is not null;

        // Filter Effects 1 §10 — `filter` renders the element AND its descendants
        // as a group: the subtree is collected into a scratch list and wrapped in
        // a PushFilter/PopFilter bracket so the backend can composite it
        // offscreen, run the chain, and blit the result. The filter bracket sits
        // INSIDE the transform bracket: the spec filters the element's local
        // rendering, then the transform maps the filtered result.
        var filterFns = TryGetFilterFunctions(box, styleOverride);

        // CSS Color 4 §14.1 — `opacity` also composites the element and its
        // descendants as one group, after `filter`, so it rides the same
        // bracket as a trailing opacity() function.
        var opacity = EffectiveOpacity(box, styleOverride);
        var stackingContext = patches is not null
            && StackingOrder.IsStackingContext(box, EffectiveStyle(box, styleOverride) ?? box.Style!, zIndex: null);
        if (opacity <= 0)
        {
            patches?.Record(new InvisibleSlot(box, frameX, frameY, stackingContext));
            return false;
        }

        if (opacity < 1)
        {
            var opacityFn = new FilterFunction(FilterFunctionKind.Opacity, opacity);
            filterFns = filterFns is null ? [opacityFn] : [.. filterFns, opacityFn];
        }

        // Compositing 1, "Behavior specific to HTML": every stacking context
        // is an isolated group, and a blended element blends with the content
        // of its parent stacking context painted before it. A group costs an
        // offscreen surface, so a context isolates only when a blended
        // descendant would otherwise see past it. A filter group and the root
        // are already isolated surfaces.
        var blendMode = BlendModes.FromCss(EffectiveStyle(box, styleOverride)?.Get(PropertyId.MixBlendMode));
        var blendsBefore = _unisolatedBlendGroups;
        var borderBox = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);

        if (planeMatrix is { } planeMap)
        {
            patches?.Refuse();
            // Culling maps bounds to the page through a 2D matrix, which a
            // perspective map does not have, so the plane's subtree paints in
            // its own untransformed coordinates without a viewport cull. The
            // warped layer is an isolated surface for blended descendants.
            open = SwitchClips(list, open, clips);
            var plane = new DisplayList();
            if (filterFns is not null)
            {
                plane.Add(new PushFilter(borderBox, filterFns));
            }

            PaintBoxAndChildren(box, plane, frameX, frameY, Matrix2D.Identity, cull: null, openClips: null, styleOverride, images, skipSelf: backfaceHidden);
            _unisolatedBlendGroups = blendsBefore;
            if (filterFns is not null)
            {
                plane.Add(PopFilter.Instance);
            }

            if (plane.Items.Count > 0)
            {
                if (blendMode != BlendMode.Normal)
                {
                    list.Add(new PushBlendGroup(borderBox, blendMode));
                }

                list.Add(new PushPlane(planeMap, borderBox));
                foreach (var item in plane.Items)
                {
                    list.Add(item);
                }

                list.Add(PopPlane.Instance);
                if (blendMode != BlendMode.Normal)
                {
                    list.Add(PopBlendGroup.Instance);
                    _unisolatedBlendGroups++;
                }
            }

            return plane.Items.Count > 0;
        }

        if (transformed || filterFns is not null || blendMode != BlendMode.Normal)
        {
            // Items inside the transform must be culled using their
            // post-transform AABB, so compose the matrix onto the active one
            // and paint the subtree into a scratch list. Only if it produced
            // visible items do we emit the bracket — an entirely off-screen
            // transformed subtree contributes nothing and stays O(on-screen).
            var composed = transformed ? current.Multiply(transformMatrix!.Value) : current;
            var scratch = new DisplayList();

            // A patched frame moves the subtree without building it again, so
            // nothing in it is culled against this frame's matrix. A filter
            // reads content up to its reach past the clips and viewport it
            // paints into (Filter Effects 1 §5), so that content is kept.
            var subtreeCull = patches is null ? Inflate(cull, FilterReachOnPage(filterFns, composed)) : null;

            // A transform or filter is a containing block for every
            // positioned descendant, so none escapes the clips around it. An
            // opacity or blend group is not: its clips move inside the group,
            // where an escaping descendant can close them.
            if (transformed || clips is null || HasNonOpacityFilter(filterFns))
            {
                open = SwitchClips(list, open, clips);
                PaintBoxAndChildren(box, scratch, frameX, frameY, composed, subtreeCull, openClips: null, styleOverride, images, skipSelf: backfaceHidden);
            }
            else
            {
                var (outside, inside) = Isolate(clips);
                open = SwitchClips(list, open, outside);
                SwitchClips(scratch, outside, inside);
                var opened = scratch.Items.Count;
                PaintBoxAndChildren(box, scratch, frameX, frameY, composed, subtreeCull, openClips: inside, styleOverride, images, skipSelf: backfaceHidden);
                if (scratch.Items.Count == opened)
                {
                    scratch.TruncateTo(0);
                }
                else
                {
                    SwitchClips(scratch, inside, outside);
                }
            }

            var group = blendMode != BlendMode.Normal
                || (filterFns is null && _unisolatedBlendGroups > blendsBefore && !ReferenceEquals(box, _root));
            _unisolatedBlendGroups = blendsBefore;
            if (scratch.Items.Count == 0)
            {
                patches?.Record(new EmptySlot(box, frameX, frameY, stackingContext));
            }
            else
            {
                var pushTransform = transformed ? new PushTransform(transformMatrix!.Value) : null;
                var pushFilter = filterFns is not null ? new PushFilter(borderBox, filterFns) : null;
                patches?.Record(new BracketSlot(box, frameX, frameY, stackingContext, pushTransform, pushFilter, HasNonOpacityFilter(filterFns)));
                if (pushTransform is not null)
                {
                    list.Add(pushTransform);
                }

                if (group)
                {
                    list.Add(new PushBlendGroup(borderBox, blendMode));
                }

                if (pushFilter is not null)
                {
                    list.Add(pushFilter);
                }

                foreach (var item in scratch.Items)
                {
                    list.Add(item);
                }

                if (filterFns is not null)
                {
                    list.Add(PopFilter.Instance);
                }

                if (group)
                {
                    list.Add(PopBlendGroup.Instance);
                }

                if (transformed)
                {
                    list.Add(PopTransform.Instance);
                }

                if (blendMode != BlendMode.Normal)
                {
                    _unisolatedBlendGroups++;
                }
            }

            return scratch.Items.Count > 0;
        }

        patches?.Record(new PlainSlot(box, frameX, frameY, stackingContext));
        var mark = list.Items.Count;
        var openBefore = open;
        open = SwitchClips(list, open, clips);
        var start = list.Items.Count;
        var escapedBefore = _escapedOpenClips;
        _escapedOpenClips = false;
        PaintBoxAndChildren(box, list, frameX, frameY, current, cull, clips, styleOverride, images, skipSelf: backfaceHidden);
        if (_unisolatedBlendGroups > blendsBefore && !ReferenceEquals(box, _root))
        {
            // A group cannot hold a descendant that closed brackets opened
            // outside it, so the clips move inside the group, as for opacity.
            if (_escapedOpenClips && clips is not null)
            {
                list.TruncateTo(mark);
                _unisolatedBlendGroups = blendsBefore;
                var (outside, inside) = Isolate(clips);
                open = SwitchClips(list, openBefore, outside);
                start = list.Items.Count;
                SwitchClips(list, outside, inside);
                PaintBoxAndChildren(box, list, frameX, frameY, current, cull, inside, styleOverride, images, skipSelf: backfaceHidden);
                SwitchClips(list, inside, outside);
            }

            WrapInBlendGroup(list, start, borderBox, BlendMode.Normal);
        }

        _escapedOpenClips |= escapedBefore;
        _unisolatedBlendGroups = blendsBefore;
        return list.Items.Count > start;
    }

    // How far, in page px along either axis, a filter in a space mapped by
    // matrix spreads content. The halo is a square in that space, so a skew
    // stretches its page extent by the matrix's absolute row sum.
    private static double FilterReachOnPage(FilterFunction[]? functions, Matrix2D matrix)
        => functions is null
            ? 0
            : FilterFunction.HaloPadding(functions)
                * Math.Max(Math.Abs(matrix.A) + Math.Abs(matrix.C), Math.Abs(matrix.B) + Math.Abs(matrix.D));

    private static Rect? Inflate(Rect? rect, double by)
        => rect is { } r && by > 0 ? new Rect(r.X - by, r.Y - by, r.Width + (2 * by), r.Height + (2 * by)) : rect;

    private static bool HasNonOpacityFilter(FilterFunction[]? functions)
    {
        if (functions is null)
        {
            return false;
        }

        for (var i = 0; i < functions.Length; i++)
        {
            if (functions[i].Kind != FilterFunctionKind.Opacity)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits <paramref name="chain"/> for a group that is not a containing
    /// block: <c>Outside</c> holds only the chain's net scroll translation,
    /// which places the group, and <c>Inside</c>, opened on top of it, undoes
    /// that translation and reopens the chain's clips and scroll offsets, which
    /// the group's escaping descendants can close. The split stops at an
    /// earlier split's base, which no descendant escapes.
    /// </summary>
    private static (ClipFrame Outside, ClipFrame Inside) Isolate(ClipFrame chain)
    {
        var boundary = chain;
        double scrollX = 0, scrollY = 0;
        while (boundary is { Box: not null })
        {
            scrollX += boundary.ScrollX;
            scrollY += boundary.ScrollY;
            boundary = boundary.Parent;
        }

        var outside = new ClipFrame(null, boundary, null, CornerRadii.None, scrollX, scrollY, null);
        var root = new ClipFrame(null, outside, null, CornerRadii.None, -scrollX, -scrollY, null);
        return (outside, Clone(chain));

        ClipFrame Clone(ClipFrame? frame) => ReferenceEquals(frame, boundary)
            ? root
            : new ClipFrame(frame!.Box, Clone(frame.Parent), frame.Bounds, frame.Radii, frame.ScrollX, frame.ScrollY, frame.CullBefore)
            {
                FragmentClip = frame.FragmentClip,
            };
    }

    // A backface-hidden flat box hides its whole flattened subtree, while a
    // preserve-3d box hides only its own face and leaves descendants to their
    // own backface-visibility. This walks ancestors because positioned and
    // fixed descendants paint outside their parent's paint step.
    private bool HiddenByFlatBackFace(Box box)
    {
        for (var current = box; current is not null; current = current.Parent)
        {
            if (BoxTransform.IsBackFaceHidden(current, _transformInputs)
                && !BoxTransform.UsesPreserveThreeD(current, _transformInputs))
            {
                return true;
            }
        }

        return false;
    }

    // A rotation whose sine is zero still multiplies a tiny floating error
    // into the perspective term, so the plane stays affine within this bound.
    private static bool TryAffineOnPlane(in TransformMatrix matrix, out Matrix2D affine)
    {
        const double Tolerance = 1e-12;
        if (Math.Abs(matrix.M14) > Tolerance || Math.Abs(matrix.M24) > Tolerance
            || matrix.M44 == 0 || !double.IsFinite(matrix.M44))
        {
            affine = default;
            return false;
        }

        affine = new Matrix2D(
            matrix.M11 / matrix.M44,
            matrix.M12 / matrix.M44,
            matrix.M21 / matrix.M44,
            matrix.M22 / matrix.M44,
            matrix.M41 / matrix.M44,
            matrix.M42 / matrix.M44);
        return double.IsFinite(affine.A) && double.IsFinite(affine.B)
            && double.IsFinite(affine.C) && double.IsFinite(affine.D)
            && double.IsFinite(affine.E) && double.IsFinite(affine.F);
    }

    /// <summary>
    /// CSS Transforms 2 §6: paints a 3D rendering context rooted at
    /// <paramref name="root"/>. The root and each box that takes part paint
    /// flat into their own plane, whose matrix accumulates from the root.
    /// The planes then paint back to front by depth, split where they cross.
    /// </summary>
    private void PaintThreeDContext(Box root, DisplayList list, double frameX, double frameY, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        var inputs = _transformInputs;
        var context = new ThreeDContext();
        var planes = new List<ContextPlane>();
        var outer = _threeD;
        _threeD = context;
        try
        {
            var rootMatrix = BoxTransform.TryGetMatrix(root, inputs, frameX, frameY) ?? TransformMatrix.Identity;
            context.Members[root] = rootMatrix;
            PaintPlaneTree(context, root, frameX, frameY, rootMatrix, clips: [], planes, styleOverride, images,
                hideSelf: BoxTransform.IsBackFaceHidden(root, inputs));
        }
        finally
        {
            _threeD = outer;
        }

        var depthPlanes = new DepthPlane[planes.Count];
        for (var i = 0; i < planes.Count; i++)
        {
            var (matrix, borderBox, items, clips) = planes[i];
            List<PlaneHalfSpace> halfSpaces = [];
            foreach (var clip in clips)
            {
                clip.AddHalfSpaces(matrix, halfSpaces);
            }

            depthPlanes[i] = new DepthPlane(matrix, DisplayItemBounds.UnionGroupBounds(items, 0, items.Count, borderBox), halfSpaces);
        }

        var layers = new PlaneLayer?[planes.Count];
        foreach (var (index, clip) in PlaneDepthSorter.Sort(depthPlanes))
        {
            var (matrix, _, items, _) = planes[index];
            // A whole affine plane paints through the native 2D transform
            // instead of a resampled layer, which keeps its edges as crisp as
            // a flat transformed box.
            if (clip is null && TryAffineOnPlane(matrix, out var affine) && matrix.M44 > 0)
            {
                if (Math.Abs((affine.A * affine.D) - (affine.B * affine.C)) <= 1e-12)
                {
                    continue;
                }

                list.Add(new PushTransform(affine));
                foreach (var item in items)
                {
                    list.Add(item);
                }

                list.Add(PopTransform.Instance);
                continue;
            }

            // Every piece carries the plane's items, so each is complete on
            // its own; the shared layer lets a render rasterize them once.
            var layer = clip is null ? null : layers[index] ??= new PlaneLayer();
            list.Add(new PushPlane(matrix, depthPlanes[index].Bounds) { Clip = clip, Layer = layer });
            foreach (var item in items)
            {
                list.Add(item);
            }

            list.Add(PopPlane.Instance);
        }
    }

    /// <summary>
    /// Paints the plane of <paramref name="box"/>, then the plane of each box
    /// that takes part through it, depth first, so the planes come out in
    /// painting order and coplanar planes keep it. <paramref name="clips"/>
    /// are the overflow clips of the boxes <paramref name="box"/> takes part
    /// through, and a box with <c>overflow: clip</c> adds its own for the
    /// planes that take part through it.
    /// </summary>
    private void PaintPlaneTree(ThreeDContext context, Box box, double frameX, double frameY, TransformMatrix matrix,
        IReadOnlyList<ThreeDOverflowClip> clips, List<ContextPlane> planes, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images, bool hideSelf)
    {
        var first = context.Pending.Count;
        PaintPlane(box, frameX, frameY, matrix, clips, planes, styleOverride, images, hideSelf);
        var queued = context.Pending.GetRange(first, context.Pending.Count - first);
        context.Pending.RemoveRange(first, queued.Count);
        if (queued.Count == 0)
        {
            return;
        }

        var inputs = _transformInputs;
        if (inputs.StyleOf(box) is { } boxStyle && ThreeDOverflowClip.Of(box, boxStyle, frameX, frameY, matrix) is { } own)
        {
            clips = [.. clips, own];
        }

        foreach (var (child, x, y, parentMatrix) in queued)
        {
            var childMatrix = BoxTransform.TryGetMatrix(child, inputs, x, y) is { } local ? parentMatrix.Multiply(local) : parentMatrix;
            if (inputs.StyleOf(child) is { } style && BoxTransform.UsesPreserveThreeD(style))
            {
                context.Members[child] = childMatrix;
            }

            PaintPlaneTree(context, child, x, y, childMatrix, clips, planes, styleOverride, images,
                hideSelf: BoxTransform.IsBackFaceHidden(child, inputs));
        }
    }

    /// <summary>A plane of a 3D rendering context and the overflow clips of the boxes it takes part through.</summary>
    private readonly record struct ContextPlane(TransformMatrix Matrix, Rect BorderBox, IReadOnlyList<DisplayItem> Items, IReadOnlyList<ThreeDOverflowClip> Clips);

    /// <summary>
    /// Paints <paramref name="box"/> and the descendants flattened into it as
    /// one plane of a 3D rendering context. A box that takes part in the
    /// context but uses flat keeps its own filter and opacity group.
    /// </summary>
    private void PaintPlane(Box box, double frameX, double frameY, TransformMatrix matrix, IReadOnlyList<ThreeDOverflowClip> clips,
        List<ContextPlane> planes, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images, bool hideSelf)
    {
        var opacity = EffectiveOpacity(box, styleOverride);
        if (opacity <= 0)
        {
            return;
        }

        var filterFns = TryGetFilterFunctions(box, styleOverride);
        if (opacity < 1)
        {
            var opacityFn = new FilterFunction(FilterFunctionKind.Opacity, opacity);
            filterFns = filterFns is null ? [opacityFn] : [.. filterFns, opacityFn];
        }

        var borderBox = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);
        var plane = new DisplayList();
        if (filterFns is not null)
        {
            plane.Add(new PushFilter(borderBox, filterFns));
        }

        var blendsBefore = _unisolatedBlendGroups;
        var outerPlane = _paintPlaneMatrix;
        _paintPlaneMatrix = matrix;
        try
        {
            PaintBoxAndChildren(box, plane, frameX, frameY, Matrix2D.Identity, cull: null, openClips: null, styleOverride, images, skipSelf: hideSelf);
        }
        finally
        {
            _paintPlaneMatrix = outerPlane;
        }

        _unisolatedBlendGroups = blendsBefore;
        if (filterFns is not null)
        {
            plane.Add(PopFilter.Instance);
        }

        if (plane.Items.Count > 0)
        {
            planes.Add(new ContextPlane(matrix, borderBox, plane.Items, clips));
        }
    }

    private sealed class ThreeDContext
    {
        /// <summary>The boxes that use preserve-3d, so their children join the context, with their accumulated matrices.</summary>
        public Dictionary<Box, TransformMatrix> Members { get; } = new(ReferenceEqualityComparer.Instance);

        public List<PendingPlane> Pending { get; } = [];
    }

    private readonly record struct PendingPlane(Box Box, double FrameX, double FrameY, TransformMatrix ParentMatrix);

    /// <summary>
    /// Paints the descendants of the stacking context <paramref name="box"/>
    /// in CSS 2.2 Appendix E order. A descendant paints inside the clip and
    /// scroll offset of each ancestor in its containing block chain, including
    /// ancestors outside this context while <paramref name="openClips"/> holds
    /// their brackets open. The brackets open and close only around the steps
    /// that need them, and <paramref name="openClips"/> is open again on return.
    /// </summary>
    private void PaintStackingContextChildren(Box box, DisplayList list, PaintState content, ClipFrame? openClips, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        var retained = RetainedFor(content);
        if (retained is not null && !_recording)
        {
            if (retained.TryGet(box, content, openClips, out var kept))
            {
                ReplayStackingContextChildren(kept, list, openClips, styleOverride, images);
                return;
            }

            retained = null;
        }

        var steps = new List<PaintStep<PaintState>>();
        StackingOrder.Collect(
            box,
            content,
            b => EffectiveStyle(b, styleOverride),
            (b, state) => EnterChildren(b, state, styleOverride),
            steps);

        var records = retained is null ? null : new RetainedPaintOrder.Step[steps.Count];
        var open = openClips;
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            _abort.ThrowIfCancellationRequested();
            var mark = list.Items.Count;
            var openBefore = open;
            var state = Escape(step.Box, step.State);
            var escapes = openClips is not null && !IsWithin(state.Clips, openClips);
            if (escapes)
            {
                _escapedOpenClips = true;
            }

            bool painted;
            if (step.Kind is PaintStepKind.StackingContext)
            {
                if (records is not null)
                {
                    records[index] = new RetainedPaintOrder.Step(step.Kind, step.Box, state, escapes);
                }

                painted = Visit(step.Box, list, state.OriginX, state.OriginY, state.Current, state.Cull, state.Clips, ref open, styleOverride, images);
            }
            else
            {
                state = ApplyClipRect(step.Box, state, styleOverride);
                open = SwitchClips(list, open, state.Clips);
                var start = list.Items.Count;
                if (records is not null)
                {
                    var record = new RetainedPaintOrder.Step(step.Kind, step.Box, state, escapes);
                    records[index] = record;
                    PaintRecordedOwnContent(record, list, state, styleOverride, images);
                }
                else
                {
                    PaintOwnContent(step.Kind, step.Box, list, state, styleOverride, images);
                }

                painted = list.Items.Count > start;
            }

            // A culled step leaves no empty clip bracket behind.
            if (!painted)
            {
                list.TruncateTo(mark);
                open = openBefore;
            }
        }

        SwitchClips(list, open, openClips);
        if (records is not null)
        {
            retained!.Record(box, new RetainedPaintOrder.Context(content, openClips, records));
        }
    }

    /// <summary>Paints a box's own decorations and text or replaced content, without its children.</summary>
    private void PaintOwnContent(PaintStepKind kind, Box box, DisplayList list, PaintState state, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        if (BoxTransform.IsBackFaceHidden(box, _transformInputs) || HiddenByFlatBackFace(box))
        {
            return;
        }

        if (kind is PaintStepKind.CollapsedTableBorders)
        {
            EmitCollapsedTableBorders(box, list, state, styleOverride);
            return;
        }

        if (kind is PaintStepKind.OverflowControls)
        {
            EmitOverflowControls(box, list, state, styleOverride);
            return;
        }

        var frameX = state.OriginX + box.Frame.X;
        var frameY = state.OriginY + box.Frame.Y;
        var selfVisible = IsSelfVisible(box, styleOverride);
        var paintsBox = selfVisible
            && ((box.Kind is BoxKind.BlockContainer && !IsTableColumn(box, styleOverride))
                || (box.Kind is BoxKind.Inline or BoxKind.Replaced && box.Frame.Width > 0 && box.Frame.Height > 0));
        EmitOwnDecorations(box, list, list, frameX, frameY, state.Current, state.Cull, styleOverride, images, paintsBox, selfVisible);
        if (!selfVisible)
        {
            return;
        }

        if (box is TextBox textBox)
        {
            EmitTextFragments(textBox, frameX, frameY, list, state.Current, state.Cull, styleOverride);
        }
        else if (box is ImageBox imageBox)
        {
            EmitReplacedContent(imageBox, frameX, frameY, list, state.Current, state.Cull, styleOverride, images);
        }

        if (Editing is not null && box is not TextBox)
        {
            EmitEditingOverlay(box, frameX, frameY, list, state.Current, state.Cull);
        }
    }

    /// <summary>The state for <paramref name="box"/>'s content box, with its overflow clip and scroll offset.</summary>
    private PaintState EnterChildren(Box box, PaintState received, Func<Box, ComputedStyle?>? styleOverride)
    {
        var state = ApplyClipRect(box, Escape(box, received), styleOverride);
        return ContentState(box, state.OriginX + box.Frame.X, state.OriginY + box.Frame.Y, state, styleOverride);
    }

    // Unlike clip-path, clip does not create a stacking context. Carry it across separate paint steps.
    private static PaintState ApplyClipRect(Box box, PaintState state, Func<Box, ComputedStyle?>? styleOverride)
    {
        var style = EffectiveStyle(box, styleOverride);
        if (style?.Get(PropertyId.Clip) is not CssFunctionValue || box.Kind is BoxKind.AnonymousBlock)
        {
            return state;
        }

        var bounds = new Rect(state.OriginX + box.Frame.X, state.OriginY + box.Frame.Y, box.Frame.Width, box.Frame.Height);
        if (ClipShape.FromStyle(style, box.Element, bounds, box.Margin, box.Border, box.Padding) is not { } clip)
        {
            return state;
        }

        var clips = new ClipFrame(null, state.Clips, null, CornerRadii.None, 0, 0, state.Cull) { FragmentClip = clip };
        return state with { Clips = clips };
    }

    /// <summary>
    /// <paramref name="state"/> without the clips of the ancestors that
    /// <paramref name="box"/> escapes (<see cref="BoxCoordinates.Escapes"/>),
    /// with their scroll offsets and cull rects undone.
    /// </summary>
    private static PaintState Escape(Box box, PaintState state)
    {
        var frame = state.Clips;
        if (!EscapesFrame(box, frame))
        {
            return state;
        }

        double scrollX = 0, scrollY = 0;
        var cull = state.Cull;
        while (EscapesFrame(box, frame))
        {
            scrollX += frame.ScrollX;
            scrollY += frame.ScrollY;
            cull = frame.CullBefore;
            frame = frame.Parent;
        }

        var current = scrollX == 0 && scrollY == 0 ? state.Current : state.Current.Multiply(Matrix2D.Translate(scrollX, scrollY));
        return state with { Current = current, Cull = cull, Clips = frame };
    }

    // A frame without a box is an isolation boundary, which nothing escapes.
    private static bool EscapesFrame(Box box, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ClipFrame? frame)
        => frame is { Box: { } ancestor } && (box.FixedToViewport || BoxCoordinates.Escapes(box, ancestor));

    private static bool IsWithin(ClipFrame? frame, ClipFrame ancestor)
    {
        for (; frame is not null; frame = frame.Parent)
        {
            if (ReferenceEquals(frame, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The state for the content box of <paramref name="box"/>, whose
    /// border box is at (<paramref name="frameX"/>, <paramref name="frameY"/>)
    /// in <paramref name="state"/>'s space.</summary>
    private PaintState ContentState(Box box, double frameX, double frameY, PaintState state, Func<Box, ComputedStyle?>? styleOverride)
    {
        var contentX = frameX + box.Border.Left + box.Padding.Left;
        var contentY = frameY + box.Border.Top + box.Padding.Top;
        if (box.Kind is BoxKind.AnonymousBlock || EffectiveStyle(box, styleOverride) is not { } style)
        {
            return state with { OriginX = contentX, OriginY = contentY };
        }

        if (!BoxCoordinates.ClipsContents(box, style))
        {
            return state with { OriginX = contentX, OriginY = contentY };
        }

        var fragmentClip = OverflowClipShape.ForFragments(box, style, frameX, frameY);
        var (shape, shapeRadii) = fragmentClip is null
            ? OverflowClipShape.Of(box, style, frameX, frameY)
            : (fragmentClip.BoundingBox, CornerRadii.None);
        var clipRect = TransformedAabb(shape, state.Current);
        var cull = state.Cull is { } c ? IntersectRect(c, clipRect) : clipRect;
        Rect? clipBounds = null;
        var clipRadii = CornerRadii.None;
        if (fragmentClip is null && shape.Width > 0 && shape.Height > 0)
        {
            clipBounds = shape;
            clipRadii = shapeRadii;
        }

        (double X, double Y) scroll = default;
        var current = state.Current;
        if (box.Element is { } scrollElement && _scrollOffsets is { } offsets && BoxCoordinates.ScrollsContents(box, style))
        {
            scroll = offsets(scrollElement);
            if (scroll.X != 0 || scroll.Y != 0)
            {
                current = current.Multiply(Matrix2D.Translate(-scroll.X, -scroll.Y));
            }
        }

        var clips = new ClipFrame(box, state.Clips, clipBounds, clipRadii, scroll.X, scroll.Y, state.Cull)
        {
            FragmentClip = fragmentClip,
        };
        return new PaintState(contentX, contentY, current, cull, clips);
    }

    /// <summary>Closes the open clip brackets down to the frame shared with
    /// <paramref name="target"/>, then opens the rest of <paramref name="target"/>'s chain.</summary>
    private static ClipFrame? SwitchClips(DisplayList list, ClipFrame? open, ClipFrame? target)
    {
        var shared = open;
        var other = target;
        while ((shared?.Depth ?? 0) > (other?.Depth ?? 0))
        {
            shared = shared!.Parent;
        }

        while ((other?.Depth ?? 0) > (shared?.Depth ?? 0))
        {
            other = other!.Parent;
        }

        while (!ReferenceEquals(shared, other))
        {
            shared = shared!.Parent;
            other = other!.Parent;
        }

        for (var frame = open; frame is not null && !ReferenceEquals(frame, shared); frame = frame.Parent)
        {
            if (frame.Scrolls)
            {
                list.Add(PopTransform.Instance);
            }

            if (frame.FragmentClip is not null)
            {
                list.Add(PopClipPath.Instance);
            }
            else if (frame.Bounds is not null)
            {
                list.Add(PopClip.Instance);
            }
        }

        var opening = new Stack<ClipFrame>();
        for (var frame = target; frame is not null && !ReferenceEquals(frame, shared); frame = frame.Parent)
        {
            opening.Push(frame);
        }

        foreach (var frame in opening)
        {
            if (frame.FragmentClip is { } fragmentClip)
            {
                list.Add(new PushClipPath(fragmentClip));
            }
            else if (frame.Bounds is { } bounds)
            {
                list.Add(new PushClip(bounds, frame.Radii));
            }

            if (frame.Scrolls)
            {
                list.Add(new PushTransform(Matrix2D.Translate(-frame.ScrollX, -frame.ScrollY)));
            }
        }

        return target;
    }

    /// <summary>Where a box's content paints: the origin of its content box, the
    /// active transform and cull rect, and the clips of non-context ancestors.</summary>
    internal readonly record struct PaintState(double OriginX, double OriginY, Matrix2D Current, Rect? Cull, ClipFrame? Clips);

    /// <summary>The overflow clip and scroll offset of <see cref="Box"/>, which
    /// its descendants paint inside unless they escape it. <see cref="Parent"/>
    /// is the chain that applies to <see cref="Box"/>, and <see cref="CullBefore"/>
    /// the cull rect before this clip tightened it. A frame without a box only
    /// translates, at the boundary of an <see cref="Isolate"/> split.</summary>
    internal sealed class ClipFrame(Box? box, ClipFrame? parent, Rect? bounds, CornerRadii radii, double scrollX, double scrollY, Rect? cullBefore)
    {
        public Box? Box { get; } = box;

        public ClipFrame? Parent { get; } = parent;

        public int Depth { get; } = (parent?.Depth ?? 0) + 1;

        public Rect? Bounds { get; } = bounds;

        public CornerRadii Radii { get; } = radii;

        public ClipShape? FragmentClip { get; init; }

        public double ScrollX { get; } = scrollX;

        public double ScrollY { get; } = scrollY;

        public bool Scrolls => ScrollX != 0 || ScrollY != 0;

        public Rect? CullBefore { get; } = cullBefore;
    }

    /// <summary>
    /// Adds <paramref name="item"/> to <paramref name="list"/> unless culling is
    /// active and the item's page-coordinate AABB (the local <paramref name="bounds"/>
    /// transformed by <paramref name="current"/>) does not intersect the
    /// viewport.
    /// </summary>
    private static void Emit(DisplayList list, DisplayItem item, Rect bounds, Matrix2D current, Rect? cull)
    {
        if (cull is { } c)
        {
            var aabb = TransformedAabb(bounds, current);
            list.Ink?.Include(aabb);
            if (!Intersects(aabb, c))
            {
                return;
            }

            list.Ink?.CountEmitted();
        }

        list.Add(item);
    }

    private static Rect TransformedAabb(Rect r, Matrix2D m)
    {
        if (m.IsIdentity)
        {
            return r;
        }

        var (x0, y0) = m.Transform(r.X, r.Y);
        var (x1, y1) = m.Transform(r.X + r.Width, r.Y);
        var (x2, y2) = m.Transform(r.X + r.Width, r.Y + r.Height);
        var (x3, y3) = m.Transform(r.X, r.Y + r.Height);
        var minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
        var minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
        var maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
        var maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    private static bool Intersects(Rect a, Rect b)
        => a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;

    /// <summary>
    /// Paints <paramref name="box"/>'s own background, shadows, border,
    /// outline and form-control chrome, or an inline box's decorations.
    /// Backdrop and outer shadows go on <paramref name="list"/>; the rest on
    /// <paramref name="activeList"/>, which a mask or clip-path may wrap.
    /// </summary>
    private void EmitOwnDecorations(Box box, DisplayList list, DisplayList activeList, double frameX, double frameY, Matrix2D current, Rect? cull, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images, bool paintsBox, bool selfVisible)
    {
        if (paintsBox && EffectiveStyle(box, styleOverride) is { } style)
        {
            if (box.BlockFragments is { } fragments)
            {
                EmitBlockFragmentDecorations(box, fragments, list, activeList, frameX, frameY, current, cull, style, styleOverride, images);
                return;
            }

            var bounds = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);

            if (Starling.Layout.Table.TableLayout.IsTable(box))
            {
                bounds = Starling.Layout.Table.TableLayout.GridBorderBox(box, bounds);
            }

            // CSS Backgrounds 3 §5 — the four corner radii (clamped to the box
            // per §5.1 so overlapping radii never exceed the box dimensions).
            var radii = ReadCornerRadii(style, bounds.Width, bounds.Height);

            // Filter Effects 2 §2.1 — backdrop-filter. The filtered backdrop
            // patch paints first, beneath everything the element itself
            // paints, clipped to the (rounded) border box. It goes inside the
            // element's own clip-path and mask, which clip it too; the backend
            // reads the backdrop through the mask group.
            EmitBackdropFilter(box, bounds, radii, activeList, current, cull, style);

            // CSS Backgrounds 3 §6 — box-shadow. Outer shadows paint BEHIND the
            // box (before background + border), in reverse list order so the
            // first listed layer ends up on top. Inset shadows are parsed but
            // painted best-effort (the outer drop shadow is the supported path).
            // When the box is masked, shadows still paint on the MAIN list (they
            // are not part of the masked group per CSS Masking 1 §5).
            // Per CSS Masking 1 §7.2 box-shadow also paints OUTSIDE clip-path.
            EmitBoxShadows(bounds, radii, list, current, cull, style, null, Edges.Zero);

            // Compositing 1 §3.4.3 — blended background layers blend only
            // with the layers and color below them, as an isolated group.
            // The canvas donor's background already painted on the canvas.
            var backgroundStart = activeList.Items.Count;
            var blendsBackground = HasBlendedLayer(style.Get(PropertyId.BackgroundBlendMode));
            var boxes = BackgroundBoxes.Of(box, bounds, radii);
            if (!ReferenceEquals(box, _canvasDonor))
            {
                var text = TextClipFor(box, style, frameX + box.Border.Left + box.Padding.Left, frameY + box.Border.Top + box.Padding.Top, styleOverride);
                EmitBackground(box, style, boxes, bounds, activeList, current, cull, images, text);
            }

            if (blendsBackground)
            {
                WrapInBlendGroup(activeList, backgroundStart, bounds, BlendMode.Normal);
            }

            // CSS Backgrounds 3 §6 — inset box-shadow layers paint ABOVE
            // the background (color + images) and BELOW the border stroke.
            EmitInsetBoxShadows(box, bounds, radii, activeList, current, cull, style, null);

            if (box.ColumnRuleSets is { } rules)
            {
                // Column boxes scroll and clip with the multicol container's contents.
                var content = ContentState(box, frameX, frameY, new PaintState(frameX, frameY, current, cull, null), styleOverride);
                SwitchClips(activeList, null, content.Clips);
                EmitColumnRules(rules, style, content.OriginX, content.OriginY, activeList, content.Current, content.Cull);
                SwitchClips(activeList, content.Clips, null);
            }

            // Borders. Painter renders one stroke per side that has a non-zero width.
            EmitBorderOrImage(box, bounds, activeList, current, cull, style, radii, images);

            // CSS UI 4 §3 — outline: a ring painted OUTSIDE the border edge,
            // taking no layout space. Emitted here, before any descendant
            // overflow PushClip bracket opens, so the element's own overflow
            // clip never crops its outline (ancestor clips still apply).
            EmitOutline(bounds, activeList, current, cull, style, radii);

            // HTML form-control chrome — checkbox check mark, radio dot,
            // select chevron. Painted above background/border and below
            // children (the select's option label paints later, to the left
            // of the right-aligned chevron).
            EmitFormControlChrome(box, frameX, frameY, activeList, current, cull, style);
            if (box is MarkerBox marker)
            {
                EmitMarker(marker, new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height), activeList, current, cull, images);
            }
        }
        else if (selfVisible
            && box is InlineBox { Metrics: { } inlineMetrics }
            && EffectiveStyle(box, styleOverride) is { } inlineStyle
            && inlineStyle.Get(PropertyId.Display) is CssKeyword { Name: "inline" })
        {
            EmitInlineBoxDecorations(box, inlineMetrics, frameX, frameY, activeList, current, cull, inlineStyle, images);
        }

        if (selfVisible && box.FirstLine is { } line && HasBackground(line.Style) && OpacityOf(line.Style) is > 0 and var opacity)
        {
            var bounds = new Rect(frameX + box.Border.Left + box.Padding.Left + line.Bounds.X,
                frameY + box.Border.Top + box.Padding.Top + line.Bounds.Y, line.Bounds.Width, line.Bounds.Height);
            if (opacity < 1)
            {
                activeList.Add(new PushFilter(bounds, [new FilterFunction(FilterFunctionKind.Opacity, opacity)]));
            }
            EmitBackground(box, line.Style, new BackgroundBoxes(bounds, Edges.Zero, Edges.Zero, CornerRadii.None),
                bounds, activeList, current, cull, images, text: null);
            if (opacity < 1)
            {
                activeList.Add(PopFilter.Instance);
            }
        }
    }

    private void EmitBlockFragmentDecorations(Box box, IReadOnlyList<BlockFragment> fragments,
        DisplayList list, DisplayList activeList, double frameX, double frameY, Matrix2D current, Rect? cull,
        ComputedStyle style, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        var clone = style.Get(PropertyId.BoxDecorationBreak) is CssKeyword { Name: "clone" };
        var last = fragments[^1];
        var inlineColumns = last.Axis == BlockFragmentAxis.TopToBottom;
        var unbrokenSize = last.BlockOffset + (inlineColumns ? last.BorderBox.Height : last.BorderBox.Width);
        var text = TextClipFor(box, style, frameX + box.Border.Left + box.Padding.Left,
            frameY + box.Border.Top + box.Padding.Top, styleOverride);

        foreach (var fragment in fragments)
        {
            var local = fragment.BorderBox;
            var bounds = new Rect(frameX + local.X, frameY + local.Y, local.Width, local.Height);
            var radii = CornerRadii.FromBlockFragment(style, fragment);
            var border = clone ? box.Border : fragment.SliceEdges(box.Border);
            var slice = clone ? bounds : fragment.Axis switch
            {
                BlockFragmentAxis.LeftToRight => bounds with { X = bounds.X - fragment.BlockOffset, Width = unbrokenSize },
                BlockFragmentAxis.RightToLeft => bounds with { X = bounds.Right + fragment.BlockOffset - unbrokenSize, Width = unbrokenSize },
                _ => bounds with { Y = bounds.Y - fragment.BlockOffset, Height = unbrokenSize },
            };
            var boxes = new BackgroundBoxes(slice, box.Border, box.Padding, radii);
            var sliceRadii = clone ? radii : ReadCornerRadii(style, slice.Width, slice.Height);
            var openEdges = new Edges(1, 1, 1, 1);
            var wholeEdges = clone ? openEdges : fragment.SliceEdges(openEdges);

            EmitBackdropFilter(box, bounds, radii, activeList, current, cull, style);
            EmitBoxShadows(slice, sliceRadii, list, current, cull, style, clone ? null : bounds, wholeEdges);

            var backgroundStart = activeList.Items.Count;
            if (!ReferenceEquals(box, _canvasDonor))
            {
                EmitBackground(box, style, boxes, bounds, activeList, current, cull, images, text);
            }

            if (HasBlendedLayer(style.Get(PropertyId.BackgroundBlendMode)))
            {
                WrapInBlendGroup(activeList, backgroundStart, bounds, BlendMode.Normal);
            }

            EmitInsetBoxShadows(box, slice, sliceRadii, activeList, current, cull, style, clone ? null : bounds);

            if (TryLayoutBorderImage(style, slice, box.Border, images) is { } borderImage)
            {
                var clip = ClipDecorationAtBreaks(borderImage.Bounds, bounds, wholeEdges);
                if (borderImage.Regions.Count > 0 && clip.Width > 0 && clip.Height > 0)
                {
                    activeList.Add(new PushClip(clip));
                    Emit(activeList, borderImage, clip, current, cull);
                    activeList.Add(PopClip.Instance);
                }
            }
            else
            {
                EmitBorders(bounds, border, activeList, current, cull, style, radii, BackgroundColorSnaps(box, current));
            }

            EmitOutline(bounds, activeList, current, cull, style, radii);
        }
    }

    private static Rect ClipDecorationAtBreaks(Rect decoration, Rect fragment, Edges wholeEdges)
    {
        var left = wholeEdges.Left == 0 ? Math.Max(decoration.X, fragment.X) : decoration.X;
        var top = wholeEdges.Top == 0 ? Math.Max(decoration.Y, fragment.Y) : decoration.Y;
        var right = wholeEdges.Right == 0 ? Math.Min(decoration.Right, fragment.Right) : decoration.Right;
        var bottom = wholeEdges.Bottom == 0 ? Math.Min(decoration.Bottom, fragment.Bottom) : decoration.Bottom;
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>Paints the shape or image of a list marker whose box is
    /// <paramref name="rect"/>. A text marker paints as its child text.</summary>
    private static void EmitMarker(MarkerBox marker, Rect rect, DisplayList list, Matrix2D current, Rect? cull, IImageResolver? images)
    {
        var color = marker.Style?.GetColor(PropertyId.Color) ?? CssColor.Black;
        var rendering = marker.Style?.ImageRendering ?? ImageRendering.Auto;
        var round = CornerRadii.Uniform(rect.Width / 2, rect.Width / 2, rect.Width / 2, rect.Width / 2);
        switch (marker.Content)
        {
            case MarkerContent.Symbol { Shape: MarkerSymbol.Disc }:
                Emit(list, new FillRoundedRect(rect, round, color), rect, current, cull);
                break;
            case MarkerContent.Symbol { Shape: MarkerSymbol.Circle }:
                Emit(list, new StrokeRoundedRect(rect, round, color, 1), rect, current, cull);
                break;
            case MarkerContent.Symbol { Shape: MarkerSymbol.Square }:
                Emit(list, new FillRect(rect, color, FillRectPixelAlignment.Preserve), rect, current, cull);
                break;
            case MarkerContent.Image { Source: DecodedImage raster }:
                PaintRaster(raster);
                break;
            case MarkerContent.Image { Source: AnimatedImage animated }:
                PaintRaster(animated.Current);
                break;
            case MarkerContent.Image { Source: VectorImage vector }:
                Emit(list, new DrawVectorImage(rect, vector, rect), rect, current, cull);
                break;
            case MarkerContent.Gradient gradient:
                PaintTile(new BackgroundTileImage.Gradient(gradient.Value));
                break;
            case MarkerContent.Generated generated when ResolveTileImage(generated.Value, images, color, rect.Width, rect.Height, rendering) is var (tile, _):
                PaintTile(tile);
                break;
        }

        void PaintRaster(DecodedImage raster)
        {
            if (rendering == ImageRendering.Auto)
            {
                Emit(list, new DrawImage(rect, raster), rect, current, cull);
            }
            else
            {
                PaintTile(new BackgroundTileImage.Raster(raster) { Rendering = rendering });
            }
        }

        void PaintTile(BackgroundTileImage tile)
        {
            var tiling = new BackgroundTiling(BackgroundTileAxis.Single(rect.X, rect.Width), BackgroundTileAxis.Single(rect.Y, rect.Height));
            Emit(list, new DrawBackgroundLayer(rect, CornerRadii.None, tile, tiling), rect, current, cull);
        }
    }

    private void PaintBoxAndChildren(Box box, DisplayList list, double frameX, double frameY, Matrix2D current, Rect? cull, ClipFrame? openClips, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images, bool skipSelf = false)
    {
        // Backgrounds and borders for box-bearing boxes. Only BlockContainer
        // qualifies unconditionally; InlineBox qualifies only when it is an
        // atomic inline (display:inline-block) — flattened spans have a zero
        // frame and would otherwise emit a phantom rect at the origin. A
        // replaced box paints its decorations under its replaced content.
        //
        // AnonymousBlock must NOT paint decorations: per CSS 2.2 §9.2.2.1 an
        // anonymous box inherits only inheritable properties from its enclosing
        // box; non-inherited ones (background, border, box-shadow, …) take their
        // initial values. Our AnonymousBlockBox carries the *parent's* full
        // ComputedStyle (for text/font inheritance), so painting its background
        // here re-painted the parent's — visible as a brighter rectangle behind
        // the text whenever that background was semi-transparent (e.g. a pill or
        // search field with rgba()/#rrggbbaa fill).
        // CSS 2.2 §11.2 — `visibility: hidden`/`collapse` makes a box invisible
        // (no background, border, text, or replaced content) while it still
        // takes part in layout. It is inherited, but a descendant may flip back
        // to `visible`, so we suppress only THIS box's own painting and always
        // recurse into children.
        var selfVisible = !skipSelf && IsSelfVisible(box, styleOverride);

        var hasFrame = box.Frame.Width > 0 && box.Frame.Height > 0;
        var paintsBox = selfVisible
            && ((box.Kind is BoxKind.BlockContainer && !IsTableColumn(box, styleOverride))
                || (box.Kind is BoxKind.Inline or BoxKind.Replaced && hasFrame));

        // CSS Masking 1 §5 — when the box carries a paintable mask-image the
        // entire element (background + border + content + descendants) is
        // composited into an offscreen surface and then masked. Per the spec,
        // box-shadows paint OUTSIDE the masked group (they are not affected by
        // the element's own mask), so they are emitted first on the main list
        // and the PushMask bracket only wraps the box-interior paint.
        //
        // To wire this up: detect the mask here; emit outer shadows on the main
        // list; collect box-interior + children into `innerList`; wrap with
        // PushMask / PopMask and flush to the main list at the end.
        PushMask? maskGeometry = null;
        if (paintsBox && EffectiveStyle(box, styleOverride) is { } maskCheckStyle)
        {
            maskGeometry = TryResolveMask(box, frameX, frameY, maskCheckStyle, images);
        }

        // CSS Masking 1 §7 — clip-path clips the ENTIRE element rendering
        // (background + border + content + descendants), unlike overflow which
        // clips only descendants. When it resolves to a region, wrap all
        // interior paint in PushClipPath/PopClipPath.
        // box-shadows are NOT clipped by clip-path (they are outside the element).
        // CSS Masking 1 §5: clip-path clips the box and its descendants
        // whatever the box's own visibility.
        ClipShape? clipPathValue = null;
        if ((paintsBox || (!selfVisible && box.Kind is BoxKind.BlockContainer))
            && EffectiveStyle(box, styleOverride) is { } clipCheckStyle)
        {
            clipPathValue = ClipShape.FromStyle(
                clipCheckStyle, box.Element, new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height), box.Margin, box.Border, box.Padding);
        }

        // When there is a mask, innerList is a scratch list that collects all
        // box-interior paint (background + border + content + descendants).
        // When there is no mask, innerList == list — no extra allocation.
        var innerList = maskGeometry is not null ? new DisplayList() : list;

        // When clip-path applies, we need yet another scratch layer to collect
        // the items that go inside the clip bracket. The layering from outermost
        // to innermost is: list → [PushMask → innerList → [PushClipPath → clipList]].
        // When there is no mask, innerList == list, so the bracket collapses cleanly.
        DisplayList? clipList = null;
        if (clipPathValue is not null)
        {
            clipList = new DisplayList();
        }

        // activeList is the target for all box-interior paint (backgrounds, borders,
        // content, children). When clip-path is active it is the clipList scratch;
        // otherwise it is innerList (which may itself be a mask scratch or == list).
        var activeList = clipList ?? innerList;

        // A mask or clip-path is not a containing block, so its clips move
        // inside its bracket, where escaping descendants can close them.
        ClipFrame? outside = null;
        ClipFrame? inside = null;
        if (!ReferenceEquals(activeList, list) && openClips is not null)
        {
            (outside, inside) = Isolate(openClips);
            SwitchClips(activeList, outside, inside);
        }

        var decorationsStart = activeList.Items.Count;
        var escapedBefore = _escapedOpenClips;
        _escapedOpenClips = false;
        EmitOwnDecorations(box, list, activeList, frameX, frameY, current, cull, styleOverride, images, paintsBox, selfVisible);
        var ownBackdrops = _backdropFilters;
        var decorationsEnd = activeList.Items.Count;
        var rootStart = decorationsEnd > decorationsStart && activeList.Items[decorationsStart] is DrawBackdropFilter
            ? decorationsStart + 1
            : decorationsStart;
        if (maskGeometry is not null)
        {
            ReadOwnBackdropsOutsideGroup(activeList, decorationsStart, decorationsEnd);
        }

        if (box.SkipsContents(EffectiveStyle(box, styleOverride)))
        {
            FlushBrackets();
            return;
        }

        if (Editing is not null && selfVisible && box is not TextBox and not ImageBox)
        {
            EmitEditingOverlay(box, frameX, frameY, activeList, current, cull);
        }

        // Inline content: text fragments live on TextBoxes, positioned in their
        // anonymous-block parent's content box.
        if (box is TextBox textBox)
        {
            if (selfVisible)
            {
                EmitTextFragments(textBox, frameX, frameY, activeList, current, cull, styleOverride);
            }

            FlushBrackets();

            return; // Text boxes have no children.
        }

        // Replaced inline content (currently <img>): its Frame was set by the
        // inline formatting context relative to the anonymous-block container,
        // so frameX/frameY (which already includes that translation) is its
        // document-space top-left.
        if (box is ImageBox imageBox)
        {
            if (selfVisible)
            {
                EmitReplacedContent(imageBox, frameX, frameY, activeList, current, cull, styleOverride, images);
                if (Editing is not null)
                {
                    EmitEditingOverlay(box, frameX, frameY, activeList, current, cull);
                }
            }

            FlushBrackets();

            return; // ImageBox has no children.
        }

        // Children paint in this box's content box, inside its overflow clip
        // (CSS Overflow 3 §2.4, rounded by its border radii) and scroll offset
        // when it has them. A mask or clip-path collects them in a scratch
        // list, which no bracket opened outside it can be closed from.
        var entry = ReferenceEquals(activeList, list) ? openClips : inside;
        var content = ContentState(box, frameX, frameY, new PaintState(frameX, frameY, current, cull, entry), styleOverride);
        PaintStackingContextChildren(box, activeList, content, entry, styleOverride, images);

        // A scroll container that is a stacking context paints its scrollbars over its whole subtree.
        if (OverlayScrollbars is not null)
        {
            EmitOverflowControls(box, activeList, new PaintState(frameX - box.Frame.X, frameY - box.Frame.Y, current, cull, entry), styleOverride);
        }

        FlushBrackets();

        // The bracket that lands in the list sits between the split chains.
        void FlushBrackets()
        {
            // Filter Effects 2 §3: a backdrop root group for descendants that
            // read their backdrop. It starts after the element's own filtered
            // backdrop, so descendants do not read it. A mask group is already
            // a backdrop root, unless the element's own backdrop is inside it.
            // The page is the root element's backdrop root, which includes
            // the canvas background. A group cannot hold a descendant that
            // closed brackets opened outside it.
            if (_backdropFilters > ownBackdrops && !_escapedOpenClips && activeList.Items.Count > rootStart && !IsRootElement(box)
                && EffectiveStyle(box, styleOverride) is { } rootStyle
                && (maskGeometry is null ? IsBackdropRoot(rootStyle) : HasBackdropFilter(rootStyle)))
            {
                // A later fragment's own backdrop is inside the group.
                ReadOwnBackdropsOutsideGroup(activeList, rootStart, decorationsEnd);
                activeList.Insert(rootStart, new PushBlendGroup(new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height), BlendMode.Normal) { BackdropRoot = true });
                activeList.Add(PopBlendGroup.Instance);
            }

            _escapedOpenClips |= escapedBefore;
            if (inside is not null)
            {
                SwitchClips(activeList, inside, outside);
            }

            if (maskGeometry is null)
            {
                SwitchClips(list, openClips, outside ?? openClips);
                FlushClipPathBracket(innerList, activeList, clipPathValue);
                SwitchClips(list, outside ?? openClips, openClips);
                return;
            }

            FlushClipPathBracket(innerList, activeList, clipPathValue);
            SwitchClips(list, openClips, outside ?? openClips);
            FlushMaskBracket(list, innerList, maskGeometry);
            SwitchClips(list, outside ?? openClips, openClips);
        }
    }

    // ---- CSS Masking 1 §7 — clip-path helpers --------------------------------

    /// <summary>
    /// When <paramref name="clipPath"/> is non-null, wraps the items accumulated
    /// in <paramref name="activeList"/> (the interior paint) with a
    /// <see cref="PushClipPath"/> / <see cref="PopClipPath"/> bracket and appends
    /// to <paramref name="target"/>. When <paramref name="clipPath"/> is null,
    /// this is a no-op (interior paint was already written directly to target).
    /// </summary>
    private static void FlushClipPathBracket(
        DisplayList target,
        DisplayList activeList,
        ClipShape? clipPath)
    {
        if (clipPath is null || ReferenceEquals(target, activeList))
        {
            return;
        }

        if (activeList.Items.Count == 0)
        {
            return; // nothing to clip
        }

        target.Add(new PushClipPath(clipPath));
        foreach (var item in activeList.Items)
        {
            target.Add(item);
        }

        target.Add(PopClipPath.Instance);
    }

    private static Rect IntersectRect(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return new Rect(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }

    /// <summary>
    /// Walk a subtree collecting every text fragment as a
    /// <see cref="ClipGlyphRun"/> in document-space coordinates. <paramref name="originX"/>
    /// / <paramref name="originY"/> are the document-space top-left of
    /// <paramref name="box"/>'s parent content box, matching how the painter
    /// pushes the content origin when it descends.
    /// </summary>
    private void CollectClipGlyphRuns(Box box, double originX, double originY, Func<Box, ComputedStyle?>? styleOverride, List<ClipGlyphRun> glyphs)
    {
        var frameX = originX + box.Frame.X;
        var frameY = originY + box.Frame.Y;

        if (box is TextBox textBox)
        {
            if (textBox.Fragments.Count == 0)
            {
                return;
            }

            var baseStyle = EffectiveStyle(textBox, styleOverride);
            for (var start = 0; start < textBox.Fragments.Count;)
            {
                var style = FragmentStyle(textBox, start, baseStyle, out var end);
                var fontSize = style?.Get(PropertyId.FontSize) switch
                {
                    CssLength len => Starling.Layout.Block.BlockLayout.ToPx(len),
                    _ => 16d,
                };
                var spec = FontSpec.FromStyle(style);
                fontSize *= spec.SizeScale;
                for (var index = start; index < end; index++)
                {
                    var frag = textBox.Fragments[index];
                    if (fontSize <= 0 || frag.Text.Length == 0 || string.IsNullOrWhiteSpace(frag.Text))
                    {
                        continue;
                    }

                    glyphs.Add(new ClipGlyphRun(
                        frag.Text,
                        frameX + frag.X,
                        Math.Floor(frameY + frag.Y + 0.5) + frag.Baseline,
                        fontSize,
                        spec,
                        frag.Shaped));
                }

                start = end;
            }
            return; // Text boxes have no children.
        }

        if (box is ImageBox)
        {
            return; // Replaced content contributes no glyphs.
        }

        var contentX = frameX + box.Border.Left + box.Padding.Left;
        var contentY = frameY + box.Border.Top + box.Padding.Top;
        foreach (var child in box.Children)
        {
            CollectClipGlyphRuns(child, contentX, contentY, styleOverride, glyphs);
        }
    }

    /// <summary>Compositing 1 §3.4.3 — composites the background layer emitted
    /// since <paramref name="start"/> onto the layers below it with its
    /// <c>background-blend-mode</c> entry. A normal layer stays inline.</summary>
    private static void BlendLayer(DisplayList list, int start, Rect borderBox, CssValue? mode)
    {
        var blendMode = BlendModes.FromCss(mode);
        if (blendMode != BlendMode.Normal)
        {
            WrapInBlendGroup(list, start, borderBox, blendMode);
        }
    }

    /// <summary>Brackets the items added since <paramref name="start"/>, if
    /// any, in an isolated group blended with <paramref name="mode"/>.</summary>
    private static void WrapInBlendGroup(DisplayList list, int start, Rect bounds, BlendMode mode)
    {
        if (list.Items.Count == start)
        {
            return;
        }

        list.Insert(start, new PushBlendGroup(bounds, mode));
        list.Add(PopBlendGroup.Instance);
    }

    /// <summary>Whether a computed <c>background-blend-mode</c> blends any layer.</summary>
    private static bool HasBlendedLayer(CssValue? modes)
    {
        if (modes is CssValueList list)
        {
            foreach (var mode in list.Values)
            {
                if (BlendModes.FromCss(mode) != BlendMode.Normal)
                {
                    return true;
                }
            }

            return false;
        }

        return BlendModes.FromCss(modes) != BlendMode.Normal;
    }

    // -----------------------------------------------------------------------
    // CSS Images 3 §4.5/§4.6 — object-fit + object-position for replaced
    // boxes, and CSS Transforms 1 §6.2 — transform-origin resolution.
    // Additive arms per the shared-paint-file etiquette.
    // -----------------------------------------------------------------------

    private void EmitReplacedContent(ImageBox box, double frameX, double frameY, DisplayList list, Matrix2D current,
        Rect? cull, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        EmitReplacedImage(box, frameX, frameY, list, current, cull, styleOverride, images);
        if (box.ContentImage is null)
        {
            EmitTextTrackCues(box, frameX, frameY, list, current, cull);
            EmitMediaControls(box, frameX, frameY, list, current, cull);
        }
    }

    /// <summary>
    /// Emits the replaced content of an <see cref="ImageBox"/> honouring
    /// <c>object-fit</c> and <c>object-position</c> (CSS Images 3 §4.5/§4.6).
    /// Layout already sized the box; this only changes how the source pixels
    /// map onto the CONTENT box. The fitted image rectangle is computed from
    /// the fit keyword, positioned by <c>object-position</c>, and any part
    /// outside the content box (possible under <c>cover</c>/<c>none</c> or an
    /// edge position) is cropped by slicing the source rectangle, so the blit
    /// never paints past the content edge.
    /// </summary>
    private void EmitReplacedImage(ImageBox imageBox, double frameX, double frameY, DisplayList list, Matrix2D current,
        Rect? cull, Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        // object-fit positions the replaced content inside the content box
        // (frame minus border and padding).
        var contentX = frameX + imageBox.Border.Left + imageBox.Padding.Left;
        var contentY = frameY + imageBox.Border.Top + imageBox.Padding.Top;
        var contentW = imageBox.Frame.Width - imageBox.Border.Left - imageBox.Border.Right - imageBox.Padding.Left - imageBox.Padding.Right;
        var contentH = imageBox.Frame.Height - imageBox.Border.Top - imageBox.Border.Bottom - imageBox.Padding.Top - imageBox.Padding.Bottom;
        if (contentW <= 0 || contentH <= 0)
        {
            return;
        }

        // Canvas bitmaps, video frames and frame documents change after layout, so paint reads them from the element.
        var style = EffectiveStyle(imageBox, styleOverride);
        var contentRect = new Rect(contentX, contentY, contentW, contentH);
        var (imgX, imgY, fitW, fitH) = ReplacedContent.Fit(imageBox, contentRect, style);
        var zoom = style?.EffectiveZoom ?? 1;
        var source = imageBox.ContentImage is not null ? imageBox.Source
            : imageBox.Element is { LocalName: "video" } video
            && HtmlVideoFrames.CurrentFrame(video, hasPoster: imageBox.Source is not null) is { } videoFrame
            ? videoFrame
            : imageBox.Source ?? imageBox.Element switch
            {
                { } canvas when CanvasElements.IsCanvas(canvas) => CanvasElements.Snapshot(canvas),
                // The fitted size is the SVG viewport. Fitting an already
                // painted document would stretch its absolute lengths.
                { LocalName: "iframe" or "object" or "embed" } frame when fitW / zoom <= int.MaxValue && fitH / zoom <= int.MaxValue
                    => FrameSurfaces.Snapshot(frame, (int)Math.Ceiling(fitW / zoom), (int)Math.Ceiling(fitH / zoom),
                    OverlayScrollbars is null ? ScrollbarMode.None : ScrollbarMode.Overlay, style?.EmbeddedColorScheme ?? default),
                _ => null,
            };
        if (source is null && imageBox.ContentImage is null or BackgroundImage.Url or BackgroundImage.None
            || source is DecodedImage { Width: <= 0 } or DecodedImage { Height: <= 0 })
        {
            return;
        }

        // CSS Backgrounds 3 §5.3: replaced content is clipped to the curve of
        // the content box, which the border and padding shrink.
        var clipRadii = style is null
            ? default
            : ShrinkRadiiPerSide(
                ReadCornerRadii(style, imageBox.Frame.Width, imageBox.Frame.Height),
                imageBox.Border.Top + imageBox.Padding.Top,
                imageBox.Border.Right + imageBox.Padding.Right,
                imageBox.Border.Bottom + imageBox.Padding.Bottom,
                imageBox.Border.Left + imageBox.Padding.Left);
        void Draw(DisplayItem image, Rect dest)
        {
            if (clipRadii.IsZero)
            {
                Emit(list, image, dest, current, cull);
                return;
            }

            list.Add(new PushClip(contentRect, clipRadii));
            Emit(list, image, dest, current, cull);
            list.Add(PopClip.Instance);
        }

        void DrawTile(BackgroundTileImage tile)
        {
            var visible = Intersect(new Rect(imgX, imgY, fitW, fitH), contentRect);
            if (visible.Width <= 0 || visible.Height <= 0)
            {
                return;
            }
            var tiling = new BackgroundTiling(BackgroundTileAxis.Single(imgX, fitW), BackgroundTileAxis.Single(imgY, fitH));
            Draw(new DrawBackgroundLayer(visible, CornerRadii.None, tile, tiling), visible);
        }

        if (source is null)
        {
            if (fitW > 0 && fitH > 0 && ResolveTileImage(imageBox.ContentImage!, images,
                    style?.GetColor(PropertyId.Color) ?? CssColor.Black, fitW, fitH, style?.ImageRendering ?? default) is var (tile, _))
            {
                DrawTile(tile);
            }
            return;
        }

        // A fractional origin must survive clipping. Rounding a source
        // rectangle before the blit would move internal edges.
        var fractional = !double.IsInteger(imgX - contentX) || !double.IsInteger(imgY - contentY);
        if (source is VectorImage vector)
        {
            if (fractional)
            {
                DrawTile(new BackgroundTileImage.Vector(vector));
                return;
            }

            var visible = Intersect(new Rect(imgX, imgY, fitW, fitH), contentRect);
            if (visible.Width > 0 && visible.Height > 0)
            {
                Draw(new DrawVectorImage(visible, vector, new Rect(imgX, imgY, fitW, fitH)), visible);
            }

            return;
        }

        var decoded = source is AnimatedImage animated ? animated.Current : (DecodedImage)source;
        // CSS Images 3 §5.2 scales the full fitted image before clipping.
        // Share the tile cache with backgrounds and generated content.
        if ((fractional || style is { ImageRendering: not ImageRendering.Auto }) && fitW > 0 && fitH > 0)
        {
            DrawTile(new BackgroundTileImage.Raster(decoded) { Rendering = style?.ImageRendering ?? default });
            return;
        }

        if (imgX == contentX && imgY == contentY && fitW == contentW && fitH == contentH)
        {
            Draw(new DrawImage(contentRect, decoded), contentRect);
            return;
        }

        // The visible part is the fitted rectangle clipped to the content box.
        var destX = Math.Max(contentX, imgX);
        var destY = Math.Max(contentY, imgY);
        var destRight = Math.Min(contentX + contentW, imgX + fitW);
        var destBottom = Math.Min(contentY + contentH, imgY + fitH);
        var destW = destRight - destX;
        var destH = destBottom - destY;
        if (destW <= 0 || destH <= 0)
        {
            return;
        }

        // Map the cropped destination back to source pixel coords — the pixel
        // BUFFER dims, not the intrinsic dims, because SourceRect addresses
        // the buffer (which may be a resolution-clamped decode).
        var scaleX = decoded.Width / fitW;
        var scaleY = decoded.Height / fitH;
        var srcX = (destX - imgX) * scaleX;
        var srcY = (destY - imgY) * scaleY;
        var srcW = destW * scaleX;
        var srcH = destH * scaleY;

        var dest = new Rect(destX, destY, destW, destH);
        Draw(new DrawImage(dest, decoded, new Rect(srcX, srcY, srcW, srcH)), dest);
    }

    /// <summary>
    /// The <see cref="PushMask"/> for a box with a paintable <c>mask-image</c>,
    /// or null when it has none. The mask image is sized, positioned and tiled
    /// over the border box like a background layer (CSS Masking 1 §6).
    /// </summary>
    private static PushMask? TryResolveMask(Box box, double frameX, double frameY, ComputedStyle style, IImageResolver? images)
    {
        if (box.Frame.Width <= 0 || box.Frame.Height <= 0)
        {
            return null;
        }

        var maskValue = style.Get(PropertyId.MaskImage);
        var source = maskValue switch
        {
            null => null,
            CssGradient gradient => new BackgroundImage.Gradient(gradient),
            _ => CssBackground.ParseImages(maskValue) is [var first] ? first : null,
        };
        if (source is null || ResolveTileImage(source, images,
            style.GetColor(PropertyId.Color), box.Frame.Width, box.Frame.Height, style.ImageRendering) is not var (image, natural))
        {
            return null;
        }

        var bounds = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);
        var layer = new BackgroundLayer
        {
            Image = source,
            Size = CssBackground.ParseSizes(style.Get(PropertyId.MaskSize)) is [var size, ..] ? size : AutoSize,
            Position = MaskPosition(style.Get(PropertyId.MaskPosition)),
            Repeat = CssBackground.ParseRepeats(style.Get(PropertyId.MaskRepeat)) is [var repeat, ..] ? repeat : BackgroundRepeat.Initial,
            Attachment = BackgroundAttachment.Scroll,
            Origin = BackgroundOrigin.BorderBox,
            Clip = BackgroundClip.BorderBox,
        };
        if (BackgroundGeometry.Tile(layer, bounds, natural) is not { } tiling)
        {
            return null;
        }

        var radii = ReadCornerRadii(style, box.Frame.Width, box.Frame.Height);
        return new PushMask(bounds, radii, new MaskSource.Tiled(image, tiling), ResolveMaskMode(style.Get(PropertyId.MaskMode)));
    }

    private static readonly BackgroundSize AutoSize = new BackgroundSize.Explicit(BackgroundSizeAxis.Auto, BackgroundSizeAxis.Auto);

    private static BackgroundPosition MaskPosition(CssValue? value)
        => CssBackground.SplitLayers(value) is [var components, ..] && CssBackground.TryParsePosition(components, out var position)
            ? position
            : new BackgroundPosition(BackgroundPositionAxis.Initial, BackgroundPositionAxis.Initial);

    /// <summary>
    /// Wraps the accumulated <paramref name="innerList"/> items in a
    /// <see cref="PushMask"/> / <see cref="PopMask"/> bracket and appends them
    /// to <paramref name="list"/>. Called after all box-interior and child items
    /// have been collected.
    /// </summary>
    private static void FlushMaskBracket(DisplayList list, DisplayList innerList, PushMask? mask)
    {
        if (mask is null)
        {
            return;
        }

        list.Add(mask);
        foreach (var item in innerList.Items)
        {
            list.Add(item);
        }

        list.Add(PopMask.Instance);
    }

    /// <summary>
    /// Resolves <c>mask-mode</c> (CSS Masking 1 §6.1). Defaults to
    /// <see cref="MaskModeKind.MatchSource"/> when unset or unrecognised.
    /// </summary>
    private static MaskModeKind ResolveMaskMode(CssValue? value)
        => value switch
        {
            CssKeyword { Name: "luminance" } => MaskModeKind.Luminance,
            CssKeyword { Name: "alpha" } => MaskModeKind.Alpha,
            _ => MaskModeKind.MatchSource,
        };

    private static CornerRadii ReadCornerRadii(ComputedStyle style, double width, double height)
        => CornerRadii.FromStyle(style, width, height);

    private static CornerRadii ShrinkRadii(CornerRadii r, double by)
    {
        static double S(double v, double by) => Math.Max(0, v - by);
        return new CornerRadii(
            S(r.TopLeftX, by), S(r.TopLeftY, by),
            S(r.TopRightX, by), S(r.TopRightY, by),
            S(r.BottomRightX, by), S(r.BottomRightY, by),
            S(r.BottomLeftX, by), S(r.BottomLeftY, by));
    }

    /// <summary>
    /// Shrinks each corner radius component by the adjacent box edges (CSS
    /// Backgrounds 3 §5.1 — the inner radius at a corner is the outer radius
    /// minus the edge thickness on the side that component runs along).
    /// Negative results clamp to zero (a square inner corner); a corner that
    /// is already square stays square.
    /// </summary>
    private static CornerRadii ShrinkRadiiPerSide(CornerRadii r, double top, double right, double bottom, double left)
    {
        static double S(double v, double by) => v <= 0 ? 0 : Math.Max(0, v - by);
        return new CornerRadii(
            S(r.TopLeftX, left), S(r.TopLeftY, top),
            S(r.TopRightX, right), S(r.TopRightY, top),
            S(r.BottomRightX, right), S(r.BottomRightY, bottom),
            S(r.BottomLeftX, left), S(r.BottomLeftY, bottom));
    }

    /// <summary>
    /// Emits the outer <c>box-shadow</c> drop shadows behind the box. Per CSS
    /// Backgrounds 3 §6 the first listed layer is on top, so the layers are
    /// emitted back-to-front (last → first). Inset layers are skipped here;
    /// they paint later, above the background, via
    /// <see cref="EmitInsetBoxShadows"/>.
    /// </summary>
    private static void EmitBoxShadows(Rect bounds, CornerRadii radii, DisplayList list, Matrix2D current, Rect? cull,
        ComputedStyle style, Rect? fragment, Edges wholeEdges)
    {
        var raw = style.Get(PropertyId.BoxShadow);
        if (raw is null or CssKeyword { Name: "none" })
        {
            return;
        }

        var shadow = CssBoxShadowParser.Parse(raw);
        if (shadow.IsNone)
        {
            return;
        }

        var textColor = style.GetColor(PropertyId.Color);

        for (var i = shadow.Layers.Count - 1; i >= 0; i--)
        {
            var layer = shadow.Layers[i];
            if (layer.Inset)
            {
                continue; // inner layers paint via EmitInsetBoxShadows
            }

            var color = layer.Color ?? textColor;
            if (color.A == 0)
            {
                continue;
            }

            var offsetX = Starling.Layout.Block.BlockLayout.ToPx(layer.OffsetX);
            var offsetY = Starling.Layout.Block.BlockLayout.ToPx(layer.OffsetY);
            var blur = Math.Max(0, Starling.Layout.Block.BlockLayout.ToPx(layer.Blur));
            var spread = Starling.Layout.Block.BlockLayout.ToPx(layer.Spread);

            // Shadow AABB for culling: box grown by spread + blur, offset.
            var pad = spread + blur;
            var shadowAabb = new Rect(
                bounds.X + offsetX - pad,
                bounds.Y + offsetY - pad,
                bounds.Width + 2 * pad,
                bounds.Height + 2 * pad);

            var clip = fragment is { } piece ? ClipDecorationAtBreaks(shadowAabb, piece, wholeEdges) : shadowAabb;
            if (clip.Width <= 0 || clip.Height <= 0)
            {
                continue;
            }

            if (clip != shadowAabb)
            {
                list.Add(new PushClip(clip));
            }

            Emit(list, new DrawBoxShadow(bounds, radii, offsetX, offsetY, blur, spread, color, layer.Inset), clip, current, cull);
            if (clip != shadowAabb)
            {
                list.Add(PopClip.Instance);
            }
        }
    }

    /// <summary>
    /// Emits the inset <c>box-shadow</c> layers (CSS Backgrounds 3 §6/§7.1.1).
    /// Inner shadows paint ABOVE the background and BELOW the border stroke,
    /// clipped to the padding box, so the caller invokes this between the
    /// background and the border emission. The emitted
    /// <see cref="DrawBoxShadow"/> carries the PADDING box as <c>Bounds</c>
    /// and the padding-box (inner) radii as <c>Radii</c>; the backend
    /// rasterizes the ring between the inner silhouette (the padding box
    /// offset by the shadow offset and shrunk by spread) and the padding
    /// edge. Layers are emitted back-to-front so the first listed layer
    /// paints on top, matching the outer-shadow order. Parsing happens twice
    /// for boxes that actually have a box-shadow (once here, once for the
    /// outer pass) — both passes early-out before parsing for the common
    /// shadow-less box.
    /// </summary>
    private static void EmitInsetBoxShadows(Box box, Rect bounds, CornerRadii radii, DisplayList list, Matrix2D current,
        Rect? cull, ComputedStyle style, Rect? fragment)
    {
        var raw = style.Get(PropertyId.BoxShadow);
        if (raw is null or CssKeyword { Name: "none" })
        {
            return;
        }

        var shadow = CssBoxShadowParser.Parse(raw);
        if (shadow.IsNone)
        {
            return;
        }

        // Padding box: the border box inset by the used border widths. The
        // inner radii shrink per-side by the adjacent border widths (§5.1).
        var bt = box.Border.Top;
        var brd = box.Border.Right;
        var bb = box.Border.Bottom;
        var bl = box.Border.Left;
        var padW = bounds.Width - bl - brd;
        var padH = bounds.Height - bt - bb;
        if (padW <= 0 || padH <= 0)
        {
            return;
        }

        var padding = new Rect(bounds.X + bl, bounds.Y + bt, padW, padH);
        var innerRadii = radii.IsZero ? radii : ShrinkRadiiPerSide(radii, bt, brd, bb, bl);

        var textColor = style.GetColor(PropertyId.Color);

        for (var i = shadow.Layers.Count - 1; i >= 0; i--)
        {
            var layer = shadow.Layers[i];
            if (!layer.Inset)
            {
                continue;
            }

            var color = layer.Color ?? textColor;
            if (color.A == 0)
            {
                continue;
            }

            var offsetX = Starling.Layout.Block.BlockLayout.ToPx(layer.OffsetX);
            var offsetY = Starling.Layout.Block.BlockLayout.ToPx(layer.OffsetY);
            var blur = Math.Max(0, Starling.Layout.Block.BlockLayout.ToPx(layer.Blur));
            var spread = Starling.Layout.Block.BlockLayout.ToPx(layer.Spread);

            // No offset, no blur, and no positive spread → the inner
            // silhouette covers the whole padding box; the ring is empty.
            if (offsetX == 0 && offsetY == 0 && blur <= 0 && spread <= 0)
            {
                continue;
            }

            // Inner shadows never escape the padding box, so its rect is the AABB.
            if (fragment is { } clip)
            {
                list.Add(new PushClip(clip));
            }

            Emit(list, new DrawBoxShadow(padding, innerRadii, offsetX, offsetY, blur, spread, color, Inset: true),
                fragment is { } piece ? IntersectRect(padding, piece) : padding, current, cull);
            if (fragment is not null)
            {
                list.Add(PopClip.Instance);
            }
        }
    }

    private static void EmitCollapsedTableBorders(Box box, DisplayList list, PaintState state, Func<Box, ComputedStyle?>? styleOverride)
    {
        foreach (var edge in box.TableBorders ?? [])
        {
            if (EffectiveStyle(edge.Owner, styleOverride) is not { } style
                || style.Get(PropertyId.Visibility) is CssKeyword { Name: "hidden" or "collapse" })
            {
                continue;
            }

            var bounds = edge.Bounds.Translate(state.OriginX, state.OriginY);
            var clip = edge.Clip?.Translate(state.OriginX, state.OriginY);
            var color = style.GetColor(edge.Color);
            var line = ReadBorderSideStyle(style, edge.Style);
            if (line == BorderSideStyle.Solid)
            {
                var fill = clip ?? bounds;
                // Snap the clipping area shared by both cells so the background
                // does not bleed through a fractional device-pixel seam.
                var alignment = clip is null ? FillRectPixelAlignment.Preserve : FillRectPixelAlignment.SnapToDevicePixels;
                Emit(list, new FillRect(fill, color, alignment), fill, state.Current, state.Cull);
            }
            else
            {
                var border = new DrawBorderSides(bounds, CornerRadii.None, edge.Vertical ? 0 : bounds.Height, 0, 0, edge.Vertical ? bounds.Width : 0,
                    color, color, color, color, line, BorderSideStyle.None, BorderSideStyle.None, line);
                if (clip is { } area)
                {
                    list.Add(new PushClip(area));
                }

                Emit(list, border, clip ?? bounds, state.Current, state.Cull);
                if (clip is not null)
                {
                    list.Add(PopClip.Instance);
                }
            }
        }
    }

    private static void EmitColumnRules(List<Layout.Block.ColumnRuleSet> rules, ComputedStyle style, double x, double y,
        DisplayList list, Matrix2D current, Rect? cull)
    {
        var stroke = ReadBorderSideStyle(style, PropertyId.ColumnRuleStyle);
        var width = style.Get(PropertyId.ColumnRuleWidth) is CssLength length ? Layout.Block.BlockLayout.ToPx(length) : 0;
        var color = style.GetColor(PropertyId.ColumnRuleColor);
        if (stroke == BorderSideStyle.None || width <= 0 || color.A == 0)
        {
            return;
        }

        foreach (var set in rules)
        {
            for (var i = 0; i < set.RuleCount; i++)
            {
                var edge = set.FirstCenter + set.Step * i - width / 2;
                var bounds = set.Horizontal
                    ? new Rect(x + set.Start, y + edge, set.Length, width)
                    : new Rect(x + edge, y + set.Start, width, set.Length);
                if (stroke == BorderSideStyle.Solid)
                {
                    Emit(list, new FillRect(bounds, color, FillRectPixelAlignment.Preserve), bounds, current, cull);
                }
                else
                {
                    Emit(list, new DrawBorderSides(bounds, CornerRadii.None,
                        set.Horizontal ? width : 0, 0, 0, set.Horizontal ? 0 : width,
                        color, color, color, color,
                        set.Horizontal ? stroke : BorderSideStyle.None, BorderSideStyle.None, BorderSideStyle.None, set.Horizontal ? BorderSideStyle.None : stroke),
                        bounds, current, cull);
                }
            }
        }
    }

    private void EmitBorderOrImage(Box box, Rect bounds, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style, CornerRadii radii, IImageResolver? images)
    {
        if (box.TableBorders is not null)
        {
            return;
        }

        if (!TryEmitBorderImage(style, bounds, box.Border, list, current, cull, images))
        {
            EmitBorders(bounds, box.Border, list, current, cull, style, radii, BackgroundColorSnaps(box, current));
        }
    }

    private static void EmitBorders(Rect bounds, Edges border, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style, CornerRadii radii, bool snap = false)
    {
        var (x, y, width, height) = bounds;
        var top = border.Top;
        var right = border.Right;
        var bottom = border.Bottom;
        var left = border.Left;

        // CSS UI 4 §7.1: a control with native appearance keeps its CSS
        // border box, and Chrome's native frame draws an inset or outset
        // border as a 1px line on its outer edge over the background.
        if (IsNativeFrame(style))
        {
            top = Math.Min(top, 1);
            right = Math.Min(right, 1);
            bottom = Math.Min(bottom, 1);
            left = Math.Min(left, 1);
        }

        if (top + right + bottom + left == 0)
        {
            return;
        }

        var topColor = style.GetColor(PropertyId.BorderTopColor);
        var rightColor = style.GetColor(PropertyId.BorderRightColor);
        var bottomColor = style.GetColor(PropertyId.BorderBottomColor);
        var leftColor = style.GetColor(PropertyId.BorderLeftColor);

        // css-backgrounds-3 §4.2 — per-side border styles. Any painted side
        // with a dashed / dotted / double style routes the whole border
        // through the per-side primitive (the backend draws each side between
        // its corner boundaries); the all-solid fast paths below stay as-is.
        var topStyle = ReadBorderSideStyle(style, PropertyId.BorderTopStyle);
        var rightStyle = ReadBorderSideStyle(style, PropertyId.BorderRightStyle);
        var bottomStyle = ReadBorderSideStyle(style, PropertyId.BorderBottomStyle);
        var leftStyle = ReadBorderSideStyle(style, PropertyId.BorderLeftStyle);
        var topWidth = topStyle == BorderSideStyle.None ? 0 : top;
        var rightWidth = rightStyle == BorderSideStyle.None ? 0 : right;
        var bottomWidth = bottomStyle == BorderSideStyle.None ? 0 : bottom;
        var leftWidth = leftStyle == BorderSideStyle.None ? 0 : left;
        var topPainted = topWidth > 0 && topColor.A > 0;
        var rightPainted = rightWidth > 0 && rightColor.A > 0;
        var bottomPainted = bottomWidth > 0 && bottomColor.A > 0;
        var leftPainted = leftWidth > 0 && leftColor.A > 0;
        static bool Bevel(bool firstPainted, bool secondPainted, double firstWidth, double secondWidth)
            => (firstPainted || secondPainted) && (!firstPainted || !secondPainted || firstWidth != secondWidth);
        var beveled = radii.IsZero
            && (Bevel(topPainted, rightPainted, topWidth, rightWidth)
                || Bevel(rightPainted, bottomPainted, rightWidth, bottomWidth)
                || Bevel(bottomPainted, leftPainted, bottomWidth, leftWidth)
                || Bevel(leftPainted, topPainted, leftWidth, topWidth));
        if (beveled
            || (top > 0 && topStyle is not (BorderSideStyle.Solid or BorderSideStyle.None))
            || (right > 0 && rightStyle is not (BorderSideStyle.Solid or BorderSideStyle.None))
            || (bottom > 0 && bottomStyle is not (BorderSideStyle.Solid or BorderSideStyle.None))
            || (left > 0 && leftStyle is not (BorderSideStyle.Solid or BorderSideStyle.None)))
        {
            var borderBox = bounds;
            Emit(list, new DrawBorderSides(
                borderBox, radii,
                topWidth, rightWidth, bottomWidth, leftWidth,
                topColor, rightColor, bottomColor, leftColor,
                topStyle, rightStyle, bottomStyle, leftStyle), borderBox, current, cull);
            return;
        }

        // Rounded uniform border: when every side shares the same width and
        // color (the overwhelmingly common authoring case) and the box has
        // rounded corners, paint the border as a single rounded ring — fill the
        // outer rounded border-box, then knock out the inner (padding-box)
        // rounded rect by filling it back to the background-less hole. We can't
        // composite a hole here, so instead paint the ring as the difference of
        // two rounded fills layered with the background already drawn beneath:
        // fill the outer border-box rounded rect with the border color BEFORE
        // the background would be insufficient. Simpler + correct for the solid
        // case: stroke the centre-line rounded rect with a pen of the border
        // width. Per-side mixed (different widths/colors) rounded borders fall
        // back to the square strokes below — a documented first-cut gap.
        if (!radii.IsZero
            && top > 0 && top == right && right == bottom && bottom == left
            && topColor.A > 0
            && topColor == rightColor && rightColor == bottomColor && bottomColor == leftColor)
        {
            // Centre-line rounded rect: inset by half the border width so a
            // pen of `top` width straddles the border-box edge symmetrically.
            var half = top / 2d;
            var inner = new Rect(x + half, y + half, width - top, height - top);
            var innerRadii = ShrinkRadii(radii, half);
            var ringBounds = bounds;
            Emit(list, new StrokeRoundedRect(inner, innerRadii, topColor, top), ringBounds, current, cull);
            return;
        }

        {
            var b = new Rect(x, y, width, top);
            Emit(list, new FillRect(b, topColor, Alignment()), b, current, cull);
        }
        if (right > 0 && rightColor.A > 0)
        {
            var b = new Rect(x + width - right, y, right, height);
            Emit(list, new FillRect(b, rightColor, Alignment()), b, current, cull);
        }
        if (bottom > 0 && bottomColor.A > 0)
        {
            var b = new Rect(x, y + height - bottom, width, bottom);
            Emit(list, new FillRect(b, bottomColor, Alignment()), b, current, cull);
        }
        if (left > 0 && leftColor.A > 0)
        {
            var b = new Rect(x, y, left, height);
            Emit(list, new FillRect(b, leftColor, Alignment()), b, current, cull);
        }

        FillRectPixelAlignment Alignment()
            => snap ? FillRectPixelAlignment.SnapToDevicePixels : FillRectPixelAlignment.Preserve;
    }

    private static bool IsNativeFrame(ComputedStyle style)
        => style.Get(PropertyId.Appearance) is CssKeyword { Name: "auto" }
            && IsInsetOrOutset(style, PropertyId.BorderTopStyle)
            && IsInsetOrOutset(style, PropertyId.BorderRightStyle)
            && IsInsetOrOutset(style, PropertyId.BorderBottomStyle)
            && IsInsetOrOutset(style, PropertyId.BorderLeftStyle);

    private static bool IsInsetOrOutset(ComputedStyle style, PropertyId id)
        => style.Get(id) is CssKeyword { Name: "inset" or "outset" };

    // ---- css-backgrounds-3 §4.2 border styles + CSS UI 4 §3 outline ---------

    /// <summary>
    /// Maps a <c>border-*-style</c> keyword to the painted
    /// <see cref="BorderSideStyle"/> subset. <c>none</c>/<c>hidden</c> suppress
    /// the side; <c>groove</c>/<c>ridge</c>/<c>inset</c>/<c>outset</c> paint as
    /// solid at this fidelity (documented simplification).
    /// </summary>
    private static BorderSideStyle ReadBorderSideStyle(ComputedStyle style, PropertyId id)
        => style.Get(id) is CssKeyword k
            ? k.Name switch
            {
                "none" or "hidden" => BorderSideStyle.None,
                "dashed" => BorderSideStyle.Dashed,
                "dotted" => BorderSideStyle.Dotted,
                "double" => BorderSideStyle.Double,
                _ => BorderSideStyle.Solid,
            }
            : BorderSideStyle.Solid;

    /// <summary>
    /// Emits the CSS UI 4 §3 outline ring: <c>outline-width</c> thick, in
    /// <c>outline-color</c>, drawn OUTSIDE the border edge expanded by
    /// <c>outline-offset</c>. A negative offset pulls the ring inside the
    /// border box; the offset is clamped at minus half the smaller box
    /// dimension so the ring rectangle never inverts. Outlines take no layout
    /// space and are emitted before the element's own overflow PushClip
    /// bracket opens, so they are never cropped by the element's own clip.
    /// <c>auto</c> draws as a solid focus ring; dashed / dotted / double reuse
    /// the per-side border machinery on the expanded ring box. The ring
    /// follows the element's border-radius expanded by the offset (a square
    /// corner stays square).
    /// </summary>
    private static void EmitOutline(Rect bounds, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style, CornerRadii radii)
    {
        if (style.Get(PropertyId.OutlineStyle) is not CssKeyword styleKeyword)
        {
            return;
        }

        BorderSideStyle ringStyle;
        switch (styleKeyword.Name)
        {
            case "none" or "hidden": return;
            case "dashed": ringStyle = BorderSideStyle.Dashed; break;
            case "dotted": ringStyle = BorderSideStyle.Dotted; break;
            case "double": ringStyle = BorderSideStyle.Double; break;
            // `auto` is the UA focus ring — drawn as a solid ring here.
            // groove / ridge / inset / outset also paint solid at this fidelity.
            default: ringStyle = BorderSideStyle.Solid; break;
        }

        var width = ResolveOutlineWidth(style.Get(PropertyId.OutlineWidth));
        if (width <= 0)
        {
            return;
        }

        var color = style.Get(PropertyId.OutlineColor) is CssKeyword { Name: "auto" or "currentcolor" or "currentColor" }
            ? style.GetColor(PropertyId.Color)
            : style.GetColor(PropertyId.OutlineColor);
        if (color.A == 0)
        {
            return;
        }

        var (x, y, w, h) = bounds;
        var offset = style.Get(PropertyId.OutlineOffset) switch
        {
            CssLength len => Starling.Layout.Block.BlockLayout.ToPx(len),
            CssKeyword { Name: "inset" } => -width,
            _ => 0d,
        };

        // CSS UI 4 §3.5 — clamp a large negative offset so the ring's inner
        // edge rectangle never inverts.
        var minHalf = Math.Min(w, h) / 2d;
        if (offset < -minHalf)
        {
            offset = -minHalf;
        }

        // Ring inner edge = border box expanded by `offset` on every side; the
        // ring is `width` thick OUTSIDE that edge.
        var grow = offset + width;
        var outer = new Rect(x - grow, y - grow, w + 2 * grow, h + 2 * grow);

        if (ringStyle == BorderSideStyle.Solid)
        {
            // Centre-line stroke: a pen of `width` straddles the centre rect
            // symmetrically, landing exactly between the inner and outer edges.
            var centre = new Rect(
                x - offset - width / 2d,
                y - offset - width / 2d,
                w + 2 * offset + width,
                h + 2 * offset + width);
            var centreRadii = ExpandRadii(radii, offset + width / 2d);
            Emit(list, new StrokeRoundedRect(centre, centreRadii, color, width), outer, current, cull);
            return;
        }

        // Non-solid ring: ride the per-side border machinery on the expanded
        // outer box, all four sides sharing the outline width / color / style.
        var outerRadii = ExpandRadii(radii, grow);
        Emit(list, new DrawBorderSides(
            outer, outerRadii,
            width, width, width, width,
            color, color, color, color,
            ringStyle, ringStyle, ringStyle, ringStyle), outer, current, cull);
    }

    /// <summary>
    /// Resolves <c>outline-width</c> to CSS px. The line-width keywords use
    /// the UA conventions (thin 1px, medium 3px, thick 5px).
    /// </summary>
    private static double ResolveOutlineWidth(CssValue? value)
        => value switch
        {
            CssLength len => Math.Max(0, Starling.Layout.Block.BlockLayout.ToPx(len)),
            CssNumber n => Math.Max(0, n.Value),
            CssKeyword { Name: "thin" } => 1,
            CssKeyword { Name: "medium" } => 3,
            CssKeyword { Name: "thick" } => 5,
            _ => 0,
        };

    /// <summary>
    /// Grows every non-zero corner radius by <paramref name="by"/> (clamped at
    /// zero) so an outline ring keeps following the border curvature at its
    /// offset distance. Square corners stay square, matching CSS UI 4 §3.
    /// </summary>
    private static CornerRadii ExpandRadii(CornerRadii r, double by)
    {
        if (r.IsZero)
        {
            return CornerRadii.None;
        }

        static double G(double v, double by) => v <= 0 ? 0 : Math.Max(0, v + by);
        return new CornerRadii(
            G(r.TopLeftX, by), G(r.TopLeftY, by),
            G(r.TopRightX, by), G(r.TopRightY, by),
            G(r.BottomRightX, by), G(r.BottomRightY, by),
            G(r.BottomLeftX, by), G(r.BottomLeftY, by));
    }

    /// <summary>
    /// Minimum-credible native-widget chrome for HTML form controls, drawn as
    /// resolution-independent vector items (HTML §4.10 rendering / CSS Basic
    /// UI 4 §7): a check-mark polyline for a checked checkbox, a filled
    /// centred dot for a checked radio (the outer circle comes from the UA
    /// sheet's border-radius:50% border), and a right-aligned chevron for
    /// select. The UA sheet opts controls in with `appearance: auto`; any
    /// other computed value — including the property's initial `none` — keeps
    /// the element a plain styled box, so author `appearance: none` strips
    /// all of this chrome. Glyph strokes follow the element's resolved
    /// `color` (currentColor).
    /// </summary>
    private static void EmitFormControlChrome(Box box, double x, double y, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style)
    {
        if (box.Element is not { } element)
        {
            return;
        }

        var name = element.LocalName;
        if (element.Namespace != Element.HtmlNamespace || name is not ("input" or "select" or "meter" or "progress"))
        {
            return;
        }

        var native = style.Get(PropertyId.Appearance) is CssKeyword { Name: "auto" };
        var w = box.Frame.Width;
        var h = box.Frame.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        if (name is "meter" or "progress")
        {
            var content = new Rect(x + box.Border.Left + box.Padding.Left, y + box.Border.Top + box.Padding.Top,
                w - box.Border.Horizontal - box.Padding.Horizontal, h - box.Border.Vertical - box.Padding.Vertical);
            EmitGauge(element, content, list, current, cull, style, native);
            return;
        }
        if (name == "input" && HtmlFormControls.InputType(element) == "range")
        {
            EmitRangeSlider(element, new Rect(x, y, w, h), list, current, cull, style, native);
            return;
        }
        if (!native)
        {
            return;
        }

        if (name == "input" && element.HasAttribute("switch") && HtmlFormControls.InputType(element) == "checkbox")
        {
            EmitSwitch(element, new Rect(x, y, w, h), list, current, cull, style);
            return;
        }

        var color = style.GetColor(PropertyId.Color);
        if (color.A == 0)
        {
            return;
        }

        if (name == "select")
        {
            if (HtmlFormControls.IsListBox(element))
            {
                return;
            }

            // Chevron-down, right-aligned in the border box and vertically
            // centred: inset 5px from the right border edge, ~8px wide. Skip
            // degenerate boxes where the chevron would not fit.
            const double chevronWidth = 8d;
            const double chevronInset = 5d;
            if (w < chevronWidth + 2 * chevronInset)
            {
                return;
            }

            var chevronHeight = Math.Min(4.5d, h * 0.4d);
            if (chevronHeight <= 0)
            {
                return;
            }

            var rightX = x + w - chevronInset;
            var midY = y + h / 2d;
            var topY = midY - chevronHeight / 2d;
            var glyph = new StrokeSegments(
                rightX - chevronWidth, topY,
                rightX - chevronWidth / 2d, topY + chevronHeight,
                rightX, topY,
                color, 1.5d);
            var chevronBounds = new Rect(rightX - chevronWidth - 1, topY - 1, chevronWidth + 2, chevronHeight + 2);
            Emit(list, glyph, chevronBounds, current, cull);
            return;
        }

        // Read live checkedness. Script and user changes leave the content attribute unchanged.
        var type = element.GetAttribute("type");
        if (string.Equals(type, "checkbox", StringComparison.OrdinalIgnoreCase))
        {
            if (!HtmlFormControls.Checked(element))
            {
                return;
            }
            // Check mark: two stroked segments through three points placed at
            // fractions of the border box, so the glyph scales with any
            // author-resized control.
            var stroke = Math.Max(1.5d, Math.Min(w, h) * 0.15d);
            var glyph = new StrokeSegments(
                x + w * 0.22d, y + h * 0.55d,
                x + w * 0.42d, y + h * 0.75d,
                x + w * 0.78d, y + h * 0.28d,
                color, stroke);
            var bounds = new Rect(x, y, w, h);
            Emit(list, glyph, bounds, current, cull);
        }
        else if (string.Equals(type, "radio", StringComparison.OrdinalIgnoreCase))
        {
            if (!HtmlFormControls.Checked(element))
            {
                return;
            }
            // Inner dot: a filled circle at half the control's diameter,
            // centred in the border box.
            var d = Math.Min(w, h) * 0.5d;
            if (d <= 0)
            {
                return;
            }

            var dotRect = new Rect(x + (w - d) / 2d, y + (h - d) / 2d, d, d);
            var r = d / 2d;
            Emit(list, new FillRoundedRect(dotRect, CornerRadii.Uniform(r, r, r, r), color), dotRect, current, cull);
        }
    }

    private static void EmitSwitch(Element element, Rect box, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style)
    {
        var accent = style.Get(PropertyId.AccentColor) is CssKeyword ? RangeAccentColor : style.GetColor(PropertyId.AccentColor);
        var track = HtmlFormControls.Checked(element) ? accent : RangeTrackBorderColor;
        var radius = Math.Min(box.Width, box.Height) / 2;
        Emit(list, new FillRoundedRect(box, CornerRadii.Uniform(radius, radius, radius, radius), track), box, current, cull);
        var thumb = SwitchControlLayout.For(style, box.Width, box.Height).Thumb(element);
        var bounds = new Rect(box.X + thumb.X, box.Y + thumb.Y, thumb.Width, thumb.Height);
        var r = thumb.Width / 2;
        var foreground = track.R * 0.299 + track.G * 0.587 + track.B * 0.114 > 160 ? CssColor.Black : SwitchLightThumb;
        Emit(list, new FillRoundedRect(bounds, CornerRadii.Uniform(r, r, r, r), foreground), bounds, current, cull);
    }

    private static readonly CssColor SwitchLightThumb = new(255, 255, 255);

    /// <summary>HTML §15.5.8. The fill runs from inline start to the thumb.</summary>
    private static void EmitRangeSlider(Element element, Rect box, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style, bool native)
    {
        var slider = RangeControlLayout.For(element, style, box.Width, box.Height);
        Rect Along(double start, double side, double length, double depth) => slider.Axis.Vertical
            ? new Rect(box.X + side, box.Y + start, depth, length)
            : new Rect(box.X + start, box.Y + side, length, depth);

        var accent = style.Get(PropertyId.AccentColor) is CssKeyword ? RangeAccentColor : style.GetColor(PropertyId.AccentColor);
        var center = slider.ThumbCenter(element);
        // A slider keeps its thumb in primitive appearance (CSS UI §7.2).
        if (native)
        {
            var thickness = Math.Min(slider.Depth, 4);
            var radius = thickness / 2;
            var inset = (slider.Depth - thickness) / 2;
            var track = Along(0, inset, slider.Extent, thickness);
            var radii = CornerRadii.Uniform(radius, radius, radius, radius);
            Emit(list, new FillRoundedRect(track, radii, RangeTrackColor), track, current, cull);
            Emit(list, new StrokeRoundedRect(track, radii, RangeTrackBorderColor, 1d), track, current, cull);

            var filled = slider.Axis.Reversed ? Along(center, inset, slider.Extent - center, thickness)
                : Along(0, inset, center, thickness);
            Emit(list, new FillRoundedRect(filled, radii, accent), filled, current, cull);

            if (inset > 1 && HtmlFormControls.List(element) is { } datalist)
            {
                var tickDepth = Math.Min(inset - 1, 3);
                var color = style.GetColor(PropertyId.Color);
                foreach (var value in slider.Ticks(element, datalist))
                {
                    var tick = Along(slider.Position(value) - 0.5, inset + thickness + 1, 1, tickDepth);
                    Emit(list, new FillRect(tick, color, FillRectPixelAlignment.Preserve), tick, current, cull);
                }
            }
        }

        var thumbRadius = slider.Diameter / 2;
        var thumbRect = Along(center - thumbRadius, (slider.Depth - slider.Diameter) / 2, slider.Diameter, slider.Diameter);
        Emit(list, new FillRoundedRect(thumbRect, CornerRadii.Uniform(thumbRadius, thumbRadius, thumbRadius, thumbRadius), accent), thumbRect, current, cull);
    }

    /// <summary>
    /// Paints the shadows, background and border of a <c>display:inline</c>
    /// box around each of its line fragments. [Spec] CSS Break 3 §5.4: with
    /// <c>box-decoration-break: slice</c> the background images paint as if
    /// the fragments were laid end to end in one box; with <c>clone</c> each
    /// fragment paints as a whole box with its own radii and shadows.
    /// </summary>
    private void EmitInlineBoxDecorations(Box box, InlineBoxMetrics metrics, double x, double y, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style, IImageResolver? images)
    {
        var border = metrics.Border;
        var paintsBackground = style.GetColor(PropertyId.BackgroundColor).A > 0;
        var hasLayers = style.BackgroundLayers.Count > 0;
        var hasBorder = border.Top + border.Right + border.Bottom + border.Left > 0;
        var clone = InlineBoxFragments.Clones((InlineBox)box);
        if (!paintsBackground && !hasLayers && !hasBorder && style.BorderImage is null && !HasBackdropFilter(style)
            && !(clone && style.Get(PropertyId.BoxShadow) is not CssKeyword { Name: "none" }))
        {
            return;
        }

        var fragments = new List<InlineBoxFragment>();
        InlineBoxFragments.Collect((InlineBox)box, metrics, fragments);
        var sliceWidth = 0d;
        foreach (var fragment in fragments)
        {
            sliceWidth += Math.Max(0, fragment.BorderBox.Width);
        }

        var text = TextClipFor(box, style, x, y, styleOverride: null);
        var offset = 0d;
        foreach (var fragment in fragments)
        {
            var local = fragment.BorderBox;
            if (local.Width <= 0)
            {
                continue;
            }

            var rect = new Rect(x + local.X, y + local.Y, local.Width, local.Height);
            // A cloned fragment is its own box; a sliced one is a window onto the joined box.
            var slice = clone ? rect : new Rect(rect.X - offset, rect.Y, sliceWidth, rect.Height);

            // Each fragment filters the backdrop under its own border box, as a block's does under its box.
            EmitBackdropFilter(box, rect, clone ? ReadCornerRadii(style, rect.Width, rect.Height) : CornerRadii.None, list, current, cull, style);
            if (clone)
            {
                var radii = ReadCornerRadii(style, rect.Width, rect.Height);
                EmitBoxShadows(rect, radii, list, current, cull, style, null, Edges.Zero);
                EmitBackground(box, style, new BackgroundBoxes(rect, border, metrics.Padding, radii), rect, list, current, cull, images, text);
                EmitInsetBoxShadows(box, rect, radii, list, current, cull, style, null);
            }
            else
            {
                EmitBackground(box, style, new BackgroundBoxes(slice, border, metrics.Padding, CornerRadii.None), rect, list, current, cull, images, text);
            }

            offset += local.Width;

            // The border image lays out over the slice box, and each fragment shows its part.
            if (TryLayoutBorderImage(style, slice, border, images) is { } borderImage)
            {
                var area = borderImage.Bounds;
                var left = fragment.HasStartEdge ? rect.X - (slice.X - area.X) : rect.X;
                var right = fragment.HasEndEdge ? rect.Right + (area.Right - slice.Right) : rect.Right;
                var clip = new Rect(left, area.Y, right - left, area.Height);
                if (borderImage.Regions.Count > 0 && clip.Width > 0)
                {
                    list.Add(new PushClip(clip));
                    Emit(list, borderImage, clip, current, cull);
                    list.Add(PopClip.Instance);
                }

                continue;
            }

            if (hasBorder)
            {
                Emit(list, new DrawBorderSides(
                    rect, clone ? ReadCornerRadii(style, rect.Width, rect.Height) : default,
                    border.Top,
                    fragment.HasEndEdge ? border.Right : 0,
                    border.Bottom,
                    fragment.HasStartEdge ? border.Left : 0,
                    style.GetColor(PropertyId.BorderTopColor),
                    style.GetColor(PropertyId.BorderRightColor),
                    style.GetColor(PropertyId.BorderBottomColor),
                    style.GetColor(PropertyId.BorderLeftColor),
                    ReadBorderSideStyle(style, PropertyId.BorderTopStyle),
                    ReadBorderSideStyle(style, PropertyId.BorderRightStyle),
                    ReadBorderSideStyle(style, PropertyId.BorderBottomStyle),
                    ReadBorderSideStyle(style, PropertyId.BorderLeftStyle)), rect, current, cull);
            }
        }
    }

    private void EmitTextFragments(TextBox text, double x, double y, DisplayList list, Matrix2D current, Rect? cull, Func<Box, ComputedStyle?>? styleOverride)
    {
        if (text.Fragments.Count == 0)
        {
            return;
        }

        var holder = text.IsControlValue || text.IsPlaceholder ? text.Parent : null;
        var mappedInput = false;
        if (holder is not null)
        {
            var control = holder;
            while (control.Element is null && control.Parent is { } parent && control.Kind == BoxKind.AnonymousBlock)
            {
                control = parent;
            }
            // The value moves with the scroll container. Its viewport stays attached to the control.
            var scroll = control.Element is { } element && _scrollOffsets is not null
                ? _scrollOffsets(element) : default;
            InputTextGeometry? input = control.ScrollsInput && control.TextControl is { } layout
                ? InputTextGeometry.For(control, layout) : null;
            var clip = input is { } port
                ? new Rect(x - text.Frame.X + scroll.X - port.RunLeft, y - text.Frame.Y + scroll.Y - port.RunTop, port.Width, port.Height)
                : new Rect(x - text.Frame.X + scroll.X, y - text.Frame.Y + scroll.Y,
                    Math.Max(0, holder.Frame.Width - holder.Border.Horizontal - holder.Padding.Horizontal),
                    Math.Max(0, holder.Frame.Height - holder.Border.Vertical - holder.Padding.Vertical));
            list.Add(new PushClip(clip));
            if (Editing?.ControlScroll is { } scrolled && ReferenceEquals(scrolled.Value, text))
            {
                x -= scrolled.ScrollX;
            }
            if (input is { Transform.IsIdentity: false } geometry)
            {
                var transform = Matrix2D.Translate(x, y).Multiply(geometry.Transform);
                list.Add(new PushTransform(transform));
                current = current.Multiply(transform);
                x = y = 0;
                mappedInput = true;
            }
        }

        var baseStyle = EffectiveStyle(text, styleOverride);
        for (var start = 0; start < text.Fragments.Count;)
        {
            var style = FragmentStyle(text, start, baseStyle, out var end);
            var line = start < text.FirstLineFragments && text.FirstLineStyle is not null ? FirstLineOf(text) : null;
            var opacity = line is null ? 1 : OpacityOf(line.Style);
            if (opacity > 0)
            {
                if (opacity < 1 && line is not null)
                {
                    var bounds = line.Bounds with { X = x + line.Bounds.X, Y = y + line.Bounds.Y };
                    list.Add(new PushFilter(bounds, [new FilterFunction(FilterFunctionKind.Opacity, opacity)]));
                }
                EmitStyledTextFragments(text, start, end, style, x, y, list, current, cull, styleOverride);
                if (opacity < 1)
                {
                    list.Add(PopFilter.Instance);
                }
            }
            start = end;
        }

        if (Editing?.Caret is { } caret && ReferenceEquals(caret.Owner, text))
        {
            EmitCaret(caret, x, y, list, current, cull);
        }

        if (mappedInput)
        {
            list.Add(PopTransform.Instance);
        }
        if (holder is not null)
        {
            list.Add(PopClip.Instance);
        }
    }

    private static FirstLineFragment? FirstLineOf(TextBox text)
    {
        var box = text.Parent;
        while (box is InlineBox { Metrics: not null })
        {
            box = box.Parent;
        }
        return box?.FirstLine;
    }

    // A DOM text node keeps one box for selection and hit testing. Its first
    // letter and first line can each style a contiguous range of fragments.
    private static ComputedStyle? FragmentStyle(TextBox text, int start, ComputedStyle? baseStyle, out int end)
    {
        if (text.FirstLetter is { } letter && start < letter.End)
        {
            if (start < letter.Start)
            {
                end = letter.Start;
                return text.FirstLineStyle ?? baseStyle;
            }

            end = letter.End;
            return letter.Style;
        }

        if (start < text.FirstLineFragments && text.FirstLineStyle is { } firstLine)
        {
            end = text.FirstLineFragments;
            return firstLine;
        }

        end = text.Fragments.Count;
        return baseStyle;
    }

    private static double Snap(double value) => Math.Floor(value + 0.5);

    private static Matrix2D UprightGlyphs(TextFragment run, double width, double em, double ascent, out double baseline)
    {
        var compress = run.Form == VerticalForm.Combined;
        // Keep all glyphs in a column on the base text's axis even
        // when only one of them carries an annotation or emphasis.
        var column = ascent > 0 ? em + 2 * (run.Baseline - ascent) : run.Height;
#if STARLING_BLOOD_ENGINE
        Span<double> values = [width, em, column, run.Width, run.Baseline, compress ? 1 : 0];
        if (Codecs.BloodNative.TryWritingMetrics(values, 1))
        {
            baseline = values[3];
            return new Matrix2D(0, -values[0], 1, 0, values[1], values[2]);
        }
#endif
        var scale = compress && width > em ? em / width : 1;
        baseline = run.Baseline - (column - em) / 2;
        return new Matrix2D(0, -scale, 1, 0, (run.Width - em) / 2, (column + width * scale) / 2);
    }

    private void EmitStyledTextFragments(TextBox text, int start, int end, ComputedStyle? style, double frameX, double frameY,
        DisplayList list, Matrix2D currentTransform, Rect? cull, Func<Box, ComputedStyle?>? styleOverride)
    {
        var color = style?.GetColor(PropertyId.Color) ?? CssColor.Black;
        var fontSize = style?.Get(PropertyId.FontSize) switch
        {
            CssLength len => Starling.Layout.Block.BlockLayout.ToPx(len),
            _ => 16d,
        };
        var spec = FontSpec.FromStyle(style);
        var computedSize = fontSize;
        fontSize *= spec.SizeScale;
        if (fontSize <= 0)
        {
            return;
        }

        frameX = Snap(frameX);

        // CSS Text Decoration 3 — each styled run shares a decoration and shadow.
        var decorations = ResolveDecorations(text, style, color, computedSize, spec, styleOverride);
        var skipInk = (style?.Get(PropertyId.TextDecorationSkipInk) as CssKeyword)?.Name;
        var shadow = ResolveTextShadow(style);
        var marks = EditingMarks(text);
        // Everything a fragment draws lies within its line box and glyph box grown by one font size
        // and its shadows, so a fragment whose grown box misses the cull rect draws nothing. Skipping it
        // here keeps a frame of a long text run from building items for every line.
        var reach = fontSize;
        foreach (var decoration in decorations)
        {
            reach = Math.Max(reach, Math.Max(decoration.Insets?.Extension ?? 0,
                decoration.FontSize + Math.Abs(decoration.UnderlineOffset) + 3 * Math.Max(1, decoration.Thickness)));
        }
        var textReach = reach;
        foreach (var layer in shadow.Layers)
        {
            if (!layer.Inset)
            {
                reach = Math.Max(reach, textReach + Math.Max(Math.Abs(layer.OffsetX), Math.Abs(layer.OffsetY)) + layer.Spread + layer.Blur);
            }
        }

        for (var index = start; index < end; index++)
        {
            var frag = text.Fragments[index];
            if (frag.Text.Length == 0)
            {
                continue;
            }

            var run = frag;
            var runX = frameX;
            var runY = frameY;
            var runMatrix = currentTransform;
            var sidewaysTransform = Matrix2D.Identity;
            if (frag.Sideways)
            {
                sidewaysTransform = frag.Counterclockwise
                    ? new Matrix2D(0, -1, 1, 0, frameX + frag.X, Snap(frameY + frag.Y + frag.Height))
                    : new Matrix2D(0, 1, -1, 0, frameX + frag.X + frag.Width, Snap(frameY + frag.Y));
                runMatrix = currentTransform.Multiply(sidewaysTransform);
                run = frag with { X = 0, Y = 0, Width = frag.Height, Height = frag.Width };
                runX = 0;
                runY = 0;
            }

            if (cull is { } visible)
            {
                var top = Math.Min(run.Y, run.Y + run.Baseline - fontSize);
                var bottom = Math.Max(run.Y + run.Height, run.Y + run.Baseline + (fontSize * 0.3));
                var extent = run.Emphasis is { } mark ? reach + Math.Abs(mark.BaselineShift) + mark.Size : reach;
                var reachBox = TransformedAabb(new Rect(runX + run.X - extent, runY + top - extent, run.Width + (2 * extent), bottom - top + (2 * extent)), runMatrix);
                list.Ink?.Include(reachBox);
                if (!Intersects(reachBox, visible))
                {
                    continue;
                }
            }

            // A web font can supply visible outlines even for U+0020.
            var whitespace = string.IsNullOrWhiteSpace(frag.Text)
                && (frag.Width == 0 || frag.Text is "" or "\t" || frag.Shaped is not ImageSharpShapedRun { PaintGlyphs.Length: > 0 });
            var intervals = decorations.Count == 0 ? null : DecorationIntervals(text, frag, style);

            if (frag.Sideways)
            {
                list.Add(new PushTransform(sidewaysTransform));
            }

            EmitFragment(index, run, runX, runY, runMatrix, whitespace, intervals);

            var rotateMark = run.Emphasis is not null && frag.Sideways && frag.Form == VerticalForm.Sideways
                && style?.Get(PropertyId.TextOrientation) is CssKeyword { Name: "sideways" };
            if (frag.Sideways && !rotateMark)
            {
                list.Add(PopTransform.Instance);
            }
            if (run.Emphasis is { } emphasis)
            {
                EmitEmphasis(emphasis, run, runX, runY, rotateMark ? Matrix2D.Identity : sidewaysTransform,
                    style?.GetColor(PropertyId.TextEmphasisColor) ?? color, shadow, list, rotateMark ? runMatrix : currentTransform,
                    cull, rotateMark ? frag.Counterclockwise ? -1 : 1 : 0);
            }
            if (rotateMark)
            {
                list.Add(PopTransform.Instance);
            }
        }

        void EmitFragment(int index, TextFragment frag, double x, double y, Matrix2D current, bool whitespace,
            DecorationInterval[]? intervals)
        {
            var selected = marks is null ? null : EmitSelectionHighlight(marks, index, frag, x, y, list, current, cull);
            if (whitespace)
            {
                var decorated = decorations.Count != 0 && intervals is not { Length: 0 } && frag.Width > 0;
                if (decorated && shadow.Layers.Count != 0)
                {
                    EmitGlyphs(color, shadow);
                }
                else if (decorated)
                {
                    EmitDecorations(TextDecorationLines.Underline | TextDecorationLines.Overline | TextDecorationLines.LineThrough);
                }

                if (marks is not null)
                {
                    EmitMarkDecorations(marks, index, frag, x, y, fontSize, spec, color, list, current, cull);
                }

                return;
            }

            if (selected is null || !RecolorsSelection(selected, shadow))
            {
                EmitGlyphs(color, shadow);
            }
            else
            {
                // The selected part is drawn again in its own color under a clip, so a glyph
                // split by the selection edge shows each half in its own color.
                var band = SelectionClipBand(frag, x, y, fontSize);
                var left = x + frag.X + selected.Left;
                var right = x + frag.X + selected.Right;
                EmitClipped(new Rect(band.X, band.Y, left - band.X, band.Height), color, shadow);
                EmitClipped(new Rect(right, band.Y, band.Right - right, band.Height), color, shadow);
                EmitClipped(new Rect(left, band.Y, right - left, band.Height), selected.Style.Foreground ?? color,
                    selected.Style.Pseudo is { } pseudo ? ResolveTextShadow(pseudo) : shadow);
            }

            if (marks is not null)
            {
                EmitMarkDecorations(marks, index, frag, x, y, fontSize, spec, color, list, current, cull);
            }

            void EmitClipped(Rect clip, CssColor glyphColor, CssTextShadow glyphShadow)
            {
                if (clip.Width <= 0)
                {
                    return;
                }

                list.Add(new PushClip(clip));
                EmitGlyphs(glyphColor, glyphShadow);
                list.Add(PopClip.Instance);
            }

            void EmitGlyphs(CssColor glyphColor, CssTextShadow glyphShadow)
            {
                var drawX = x + frag.X;
                var baselineY = Snap(y + frag.Y) + frag.Baseline;
                var upright = frag.Sideways && frag.Form != VerticalForm.Sideways;
                var width = upright && frag.Shaped is { } shaped ? shaped.Advance : frag.Width;
                var correction = upright ? UprightGlyphs(frag, width, fontSize, text.UprightAscent, out baselineY) : Matrix2D.Identity;
                var glyphMatrix = upright ? current.Multiply(correction) : current;
                // Cull bounds: the glyph run sits on the baseline. Cover ascent
                // (≈ font size above the baseline) and a small descent below so the
                // AABB safely encloses the rasterized glyphs.
                var glyphBounds = new Rect(
                    drawX,
                    baselineY - fontSize,
                    width,
                    fontSize * 1.3d);

                var textItem = new DrawText
                {
                    Text = frag.Text,
                    X = drawX,
                    BaselineY = baselineY,
                    FontSize = fontSize,
                    Color = glyphColor,
                    Font = spec,
                    Shaped = frag.Shaped,
                };
                var ink = skipInk == "none" || whitespace || upright ? null : textItem;
                List<DrawTextDecoration>? shadowLines = null;
                var hasInset = false;
                var turns = frag.Sideways && !upright ? (frag.Counterclockwise ? -1 : 1) : 0;
                if (glyphShadow.Layers.Count > 0)
                {
                    if (decorations.Count > 0)
                    {
                        shadowLines = new List<DrawTextDecoration>(decorations.Count);
                        EmitDecorations(TextDecorationLines.Underline | TextDecorationLines.Overline | TextDecorationLines.LineThrough,
                            ink, shadowLines);
                    }
                    if (upright)
                    {
                        list.Add(new PushTransform(correction));
                    }
                    hasInset = EmitTextShadows(textItem, width, glyphShadow, false, turns, shadowLines, list, glyphMatrix, cull);
                    if (upright)
                    {
                        list.Add(PopTransform.Instance);
                    }
                }

                // CSS Text Decoration 4 §5. Inset shadows cover the text
                // and its decorations, including the strikeout.
                EmitDecorations(TextDecorationLines.Underline | TextDecorationLines.Overline, ink);
                if (!whitespace)
                {
                    if (upright)
                    {
                        list.Add(new PushTransform(correction));
                    }
                    Emit(list, textItem, glyphBounds, glyphMatrix, cull);
                    if (upright)
                    {
                        list.Add(PopTransform.Instance);
                    }
                }
                EmitDecorations(TextDecorationLines.LineThrough);
                if (hasInset)
                {
                    if (upright)
                    {
                        list.Add(new PushTransform(correction));
                    }
                    EmitTextShadows(textItem, width, glyphShadow, true, turns, shadowLines, list, glyphMatrix, cull);
                    if (upright)
                    {
                        list.Add(PopTransform.Instance);
                    }
                }
            }

            void EmitDecorations(TextDecorationLines mask, DrawText? ink = null, List<DrawTextDecoration>? capture = null)
            {
                var baselineY = Math.Floor(y + frag.Y + 0.5) + frag.Baseline;
                foreach (var decoration in decorations)
                {
                    var lines = decoration.Lines & mask;
                    if (lines == TextDecorationLines.None)
                    {
                        continue;
                    }
                    var (offset, width) = decoration.Insets?.Segment(text.Fragments[index]) ?? (0, frag.Width);
                    if (width <= 0 || !double.IsFinite(width) || !double.IsFinite(offset))
                    {
                        continue;
                    }
                    var item = new DrawTextDecoration
                    {
                        X = x + frag.X + offset,
                        Width = width,
                        BaselineY = baselineY,
                        FontSize = decoration.FontSize,
                        Color = decoration.Color,
                        Lines = lines,
                        Style = decoration.Style,
                        Thickness = decoration.Thickness,
                        UnderlineOffset = decoration.UnderlineOffset,
                        AutomaticOffset = decoration.AutomaticOffset,
                        Position = decoration.Position,
                        Ink = ink,
                        SkipIdeographicInk = skipInk == "all",
                        Font = decoration.Font,
                    };
                    if (intervals is null)
                    {
                        Add(item);
                    }
                    else
                    {
                        foreach (var interval in intervals)
                        {
                            var from = interval.Low == 0 ? offset : Math.Max(offset, interval.Low);
                            var to = interval.High >= frag.Width ? offset + width : Math.Min(offset + width, interval.High);
                            if (to > from)
                            {
                                Add(item with { X = x + frag.X + from, Width = to - from });
                            }
                        }
                    }
                }

                void Add(DrawTextDecoration item)
                {
                    if (capture is null)
                    {
                        Emit(list, item, item.InkBounds, current, cull);
                    }
                    else
                    {
                        capture.Add(item);
                    }
                }
            }
        }
    }

    // ---- CSS Text Decoration 3 helpers (wp:M5-css-15) ----

    private readonly record struct TextDecoration(
        TextDecorationLines Lines,
        TextDecorationStyleKind Style,
        CssColor Color,
        double Thickness,
        double UnderlineOffset,
        bool AutomaticOffset,
        UnderlinePosition Position,
        FontSpec Font,
        double FontSize,
        DecorationInsets? Insets);

    /// <summary>
    /// The decorations that apply to <paramref name="text"/>: its own and
    /// those of its decorating ancestors, each in that box's style. CSS Text
    /// Decoration 3 §2: a decoration propagates to in-flow descendants, but not
    /// into the content of an atomic inline or an out-of-flow descendant.
    /// </summary>
    private List<TextDecoration> ResolveDecorations(TextBox text, ComputedStyle? textStyle, CssColor textColor,
        double fontSize, FontSpec spec, Func<Box, ComputedStyle?>? styleOverride)
    {
        var decorations = new List<TextDecoration>();
        var skipped = TextDecorationLines.None;
        if (textStyle is not null)
        {
            var owner = text.Parent is { } parent && ReferenceEquals(textStyle, EffectiveStyle(parent, styleOverride)) ? parent : text;
            Add(owner, textStyle, textColor);
        }

        var previous = textStyle;
        Box context = text;
        for (var box = text.Parent; box is not null; box = box.Parent)
        {
            // An anonymous block carries its parent's style.
            var style = box.Kind == BoxKind.AnonymousBlock ? null : EffectiveStyle(box, styleOverride);
            if (style is not null && !ReferenceEquals(style, previous))
            {
                var propagated = context is not (TextBox or InlineBox);
                Add(propagated ? context : box, style, style.GetColor(PropertyId.Color), propagated);
                previous = style;
            }

            if (context is TextBox or InlineBox)
            {
                context = box;
            }
            if (style is not null && StopsDecorationPropagation(box, style))
            {
                break;
            }
        }

        return decorations;

        void Add(Box owner, ComputedStyle style, CssColor color, bool propagated = false)
        {
            var lines = ResolveDecorationLines(style) & ~skipped;
            skipped |= SkippedLines(style.Get(PropertyId.TextDecorationSkipSelf));
            if (lines != TextDecorationLines.None)
            {
                // A descendant block establishes a new anonymous inline
                // decorating box. Its font determines the line metrics.
                var source = propagated ? EffectiveStyle(owner, styleOverride) ?? style : style;
                var own = ReferenceEquals(source, textStyle);
                var font = own ? spec : FontSpec.FromStyle(source);
                var size = own || source.Get(PropertyId.FontSize) is not CssLength length
                    ? fontSize : Starling.Layout.Block.BlockLayout.ToPx(length);
                decorations.Add(new TextDecoration(
                    lines,
                    ResolveDecorationStyle(style),
                    ResolveDecorationColor(style, color),
                    ResolveDecorationThickness(style, size),
                    ResolveUnderlineOffset(style, size),
                    style.Get(PropertyId.TextUnderlineOffset) is CssKeyword { Name: "auto" },
                    PositionFor(owner, text, style),
                    font,
                    size * font.SizeScale,
                    Insets(owner, style, size)));
            }
        }
    }

    private static bool StopsDecorationPropagation(Box box, ComputedStyle style)
        => Starling.Layout.Block.BlockLayout.IsOutOfFlow(style)
            || style.Get(PropertyId.Float) is CssKeyword { Name: "left" or "right" or "inline-start" or "inline-end" }
            || box.Kind == BoxKind.Replaced
            || (box.Kind == BoxKind.Inline
                && style.Get(PropertyId.Display) is CssKeyword { Name: not "inline" });

    private static TextDecorationLines ResolveDecorationLines(ComputedStyle? style)
        => style is null ? TextDecorationLines.None : (TextDecorationLines)style.DecorationLines;

    private static TextDecorationStyleKind ResolveDecorationStyle(ComputedStyle? style)
        => (style?.Get(PropertyId.TextDecorationStyle) as CssKeyword)?.Name.ToLowerInvariant() switch
        {
            "double" => TextDecorationStyleKind.Double,
            "dotted" => TextDecorationStyleKind.Dotted,
            "dashed" => TextDecorationStyleKind.Dashed,
            "wavy" => TextDecorationStyleKind.Wavy,
            _ => TextDecorationStyleKind.Solid,
        };

    private static CssColor ResolveDecorationColor(ComputedStyle? style, CssColor currentColor)
    {
        // text-decoration-color defaults to currentColor; only an explicit typed
        // color overrides it (the keyword `currentColor` stays unresolved).
        if (style?.Get(PropertyId.TextDecorationColor) is CssColor c)
        {
            return c;
        }

        return currentColor;
    }

    private static double ResolveDecorationThickness(ComputedStyle? style, double fontSize)
    {
        switch (style?.Get(PropertyId.TextDecorationThickness))
        {
            case CssLength { Unit: CssLengthUnit.Px } px:
                return Math.Max(0.5, px.Value);
            case CssLength len:
                return Math.Max(0.5, Starling.Layout.Block.BlockLayout.ToPx(len));
            case CssPercentage pct:
                return Math.Max(0.5, fontSize * pct.Value / 100d);
            case CssCalc calc:
                return Math.Max(0.5, Starling.Layout.Block.BlockLayout.ResolveCalcPx(calc, fontSize, null) ?? 0);
            default:
                // `auto` / `from-font`: ~1px at 16px, scaling with font size; the
                // backend may refine this from the font's underline thickness.
                return 0d; // sentinel: backend derives from font metrics.
        }
    }

    private static double ResolveUnderlineOffset(ComputedStyle? style, double fontSize)
        => style?.Get(PropertyId.TextUnderlineOffset) switch
        {
            CssLength { Unit: CssLengthUnit.Px } px => px.Value,
            CssLength len => Starling.Layout.Block.BlockLayout.ToPx(len),
            CssPercentage pct => fontSize * pct.Value / 100d,
            CssCalc calc => Starling.Layout.Block.BlockLayout.ResolveCalcPx(calc, fontSize, null) ?? 0,
            _ => 0d, // auto
        };

    private static CssTextShadow ResolveTextShadow(ComputedStyle? style)
        => style?.Get(PropertyId.TextShadow) as CssTextShadow ?? CssTextShadow.None;

    // ---- Filter Effects 1 (Tier 4 item 18) — filter / backdrop-filter --------

    /// <summary>
    /// Resolves the box's `filter` chain to the typed paint-side list, or null
    /// when no paintable filter applies (the overwhelmingly common case — the
    /// initial `none` keyword exits on the type switch with no allocation).
    /// </summary>
    private static FilterFunction[]? TryGetFilterFunctions(Box box, Func<Box, ComputedStyle?>? styleOverride)
    {
        if (box.Frame.Width <= 0 && box.Frame.Height <= 0)
        {
            return null;
        }

        var style = EffectiveStyle(box, styleOverride);
        if (style is null)
        {
            return null;
        }

        return ResolveFilterFunctions(style.Get(PropertyId.Filter), style.GetColor(PropertyId.Color));
    }

    /// <summary>
    /// How far, in CSS px of the element's own space, the <c>filter</c> of <paramref name="style"/>
    /// paints past the content it filters: blur tails and drop shadows. 0 for no filter.
    /// </summary>
    public static double FilterReach(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return ResolveFilterFunctions(style.Get(PropertyId.Filter), style.GetColor(PropertyId.Color)) is { } filters
            ? FilterFunction.HaloPadding(filters)
            : 0;
    }

    private static double EffectiveOpacity(Box box, Func<Box, ComputedStyle?>? styleOverride)
        => EffectiveStyle(box, styleOverride) is { } style ? OpacityOf(style) : 1d;

    private static double OpacityOf(ComputedStyle style)
        => style.Get(PropertyId.Opacity) switch
        {
            CssNumber n => Math.Clamp(n.Value, 0d, 1d),
            CssPercentage p => Math.Clamp(p.Value / 100d, 0d, 1d),
            _ => 1d,
        };

    /// <summary>
    /// Emits the <see cref="DrawBackdropFilter"/> item for a box whose
    /// `backdrop-filter` resolves to a paintable chain (Filter Effects 2 §6).
    /// The item carries the border box and its corner radii so the backend can
    /// clip the filtered patch to the rounded shape. The root element emits
    /// none: it is the backdrop root, and nothing paints before it inside it
    /// (Filter Effects 2 §3).
    /// </summary>
    private void EmitBackdropFilter(Box box, Rect bounds, CornerRadii radii, DisplayList list, Matrix2D current, Rect? cull, ComputedStyle style)
    {
        var raw = style.Get(PropertyId.BackdropFilter);
        if (!HasBackdropFilter(style) || IsRootElement(box))
        {
            return;
        }

        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var filters = ResolveFilterFunctions(raw, style.GetColor(PropertyId.Color));
        if (filters is null)
        {
            return;
        }

        // The element's own blend group and filter-and-opacity group, which
        // Visit opens around everything the element paints.
        var ownGroups = 0;
        if (BlendModes.FromCss(style.Get(PropertyId.MixBlendMode)) != BlendMode.Normal)
        {
            ownGroups++;
        }

        if (OpacityOf(style) < 1 || ResolveFilterFunctions(style.Get(PropertyId.Filter), style.GetColor(PropertyId.Color)) is not null)
        {
            ownGroups++;
        }

        var count = list.Items.Count;
        Emit(list, new DrawBackdropFilter(bounds, radii, filters, ownGroups), bounds, current, cull);
        _backdropFilters += list.Items.Count - count;
    }

    // The element's own backdrop items in [start, end) of list read their
    // backdrop outside one more of the groups the element opens around them.
    private static void ReadOwnBackdropsOutsideGroup(DisplayList list, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (list.Items[i] is DrawBackdropFilter own)
            {
                list.Replace(i, own with { EnclosingOwnGroups = own.EnclosingOwnGroups + 1 });
            }
        }
    }

    private static bool IsRootElement(Box box)
        => box.Element is { } element && ReferenceEquals(element, element.OwnerDocument?.DocumentElement);

    // Filter Effects 2 §2: a computed value other than none, even one that
    // does not resolve to a filter chain.
    private static bool HasBackdropFilter(ComputedStyle style)
        => style.Get(PropertyId.BackdropFilter) is not (null or CssKeyword);

    // Filter Effects 2 §3. Opacity below 1, a filter and a blend mode are left
    // out, because the group Visit opens for each is already a backdrop root.
    // A will-change hint for them opens no group, so it counts, as does an
    // animation in effect on them (Web Animations 1 §5.7).
    private static bool IsBackdropRoot(ComputedStyle style)
        => HasBackdropFilter(style)
            || style.Get(PropertyId.ClipPath) is CssClipPath { IsNone: false }
            || style.Get(PropertyId.MaskImage) is { } mask && mask is not CssKeyword { Name: "none" }
            || style.WillChange(BackdropRootProperties);

    private static readonly FrozenSet<string> BackdropRootProperties = FrozenSet.ToFrozenSet(
        ["backdrop-filter", "filter", "opacity", "mask", "mask-image", "mask-border", "clip-path", "mix-blend-mode"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a parsed `filter` / `backdrop-filter` value — a single
    /// <see cref="CssFunctionValue"/> or a <see cref="CssValueList"/> of them
    /// (the generic value path's shape, see the CssFilterEffects1 spec tests) —
    /// into the typed <see cref="FilterFunction"/> chain, in order. Returns
    /// null for `none`, for url() references (SVG filter resolution is
    /// deferred), and — per Filter Effects 1 §10.1, where one invalid function
    /// invalidates the whole list — when any entry fails to resolve.
    /// <paramref name="currentColor"/> supplies the drop-shadow default color.
    /// </summary>
    internal static FilterFunction[]? ResolveFilterFunctions(CssValue? value, CssColor currentColor)
    {
        switch (value)
        {
            case CssFunctionValue fn:
                return ResolveFilterFunction(fn, currentColor) is { } single ? TrimNoOps([single]) : null;
            case CssValueList { Values.Count: > 0 } chain:
                {
                    var resolved = new FilterFunction[chain.Values.Count];
                    for (var i = 0; i < chain.Values.Count; i++)
                    {
                        if (chain.Values[i] is not CssFunctionValue fn)
                        {
                            return null;
                        }

                        if (ResolveFilterFunction(fn, currentColor) is not { } one)
                        {
                            return null;
                        }

                        resolved[i] = one;
                    }
                    return TrimNoOps(resolved);
                }
            default:
                return null; // none / unset / url(#id)
        }
    }

    private static FilterFunction[]? TrimNoOps(FilterFunction[] functions)
    {
        var count = 0;
        for (var i = 0; i < functions.Length; i++)
        {
            if (!functions[i].IsNoOp())
            {
                count++;
            }
        }

        if (count == 0)
        {
            return null;
        }

        if (count == functions.Length)
        {
            return functions;
        }

        var kept = new FilterFunction[count];
        var next = 0;
        for (var i = 0; i < functions.Length; i++)
        {
            if (!functions[i].IsNoOp())
            {
                kept[next++] = functions[i];
            }
        }

        return kept;
    }

    private static FilterFunction? ResolveFilterFunction(CssFunctionValue fn, CssColor currentColor)
    {
        if (fn.Arguments.Count > 1)
        {
            return null;
        }

        // The generic CSS parser represents empty parentheses as one empty list.
        var arg = fn.Arguments.Count == 0 || fn.Arguments[0] is CssValueList { Values.Count: 0 } ? null : fn.Arguments[0];
        switch (fn.Name)
        {
            case "blur":
                // blur(<length>?) — the radius; omitted means 0 (§10.1).
                return arg switch
                {
                    null => new FilterFunction(FilterFunctionKind.Blur, 0),
                    CssLength { Value: >= 0 } len => new FilterFunction(FilterFunctionKind.Blur, Starling.Layout.Block.BlockLayout.ToPx(len)),
                    CssNumber { Value: 0 } => new FilterFunction(FilterFunctionKind.Blur, 0),
                    _ => null,
                };
            case "brightness":
                return AmountFunction(FilterFunctionKind.Brightness, arg, clampToOne: false);
            case "contrast":
                return AmountFunction(FilterFunctionKind.Contrast, arg, clampToOne: false);
            case "saturate":
                return AmountFunction(FilterFunctionKind.Saturate, arg, clampToOne: false);
            case "grayscale":
                return AmountFunction(FilterFunctionKind.Grayscale, arg, clampToOne: true);
            case "sepia":
                return AmountFunction(FilterFunctionKind.Sepia, arg, clampToOne: true);
            case "invert":
                return AmountFunction(FilterFunctionKind.Invert, arg, clampToOne: true);
            case "opacity":
                return AmountFunction(FilterFunctionKind.Opacity, arg, clampToOne: true);
            case "hue-rotate":
                // hue-rotate(<angle>?) — omitted and unitless 0 both mean 0deg.
                return arg switch
                {
                    null => new FilterFunction(FilterFunctionKind.HueRotate, 0),
                    CssAngle angle => new FilterFunction(FilterFunctionKind.HueRotate, angle.InDegrees),
                    CssNumber { Value: 0 } => new FilterFunction(FilterFunctionKind.HueRotate, 0),
                    _ => null,
                };
            case "drop-shadow":
                return ResolveDropShadowFunction(fn, currentColor);
            default:
                return null; // unknown function ⇒ whole list invalid (§10.1)
        }
    }

    /// <summary>
    /// Resolves the amount-style functions. An omitted amount means 1 (§10.1);
    /// negative amounts are invalid; grayscale/sepia/invert/opacity clamp
    /// values over 100% down to 1, the rest pass through (brightness(3) is
    /// meaningful).
    /// </summary>
    private static FilterFunction? AmountFunction(FilterFunctionKind kind, CssValue? arg, bool clampToOne)
    {
        double amount;
        switch (arg)
        {
            case null: amount = 1; break;
            case CssNumber n when n.Value >= 0: amount = n.Value; break;
            case CssPercentage p when p.Value >= 0: amount = p.Value / 100d; break;
            default: return null;
        }
        if (clampToOne && amount > 1)
        {
            amount = 1;
        }

        return new FilterFunction(kind, amount);
    }

    /// <summary>
    /// drop-shadow( [length length length?]? color? ) — the comma-split
    /// tokenizer collapses the space-separated parts into one
    /// <see cref="CssValueList"/> argument; the lengths are gathered in order
    /// (offset-x, offset-y, blur) and the color wherever it appears. A missing
    /// color falls back to <paramref name="currentColor"/> per the spec.
    /// </summary>
    private static FilterFunction? ResolveDropShadowFunction(CssFunctionValue fn, CssColor currentColor)
    {
        double? ox = null, oy = null;
        double? blur = null;
        CssColor? color = null;

        for (var a = 0; a < fn.Arguments.Count; a++)
        {
            var values = fn.Arguments[a] is CssValueList inner
                ? inner.Values
                : new[] { fn.Arguments[a] };
            for (var i = 0; i < values.Count; i++)
            {
                // A length may be a unitless zero (CSS Values 4 §6.1).
                double? length = values[i] switch
                {
                    CssLength len => Starling.Layout.Block.BlockLayout.ToPx(len),
                    CssNumber { Value: 0 } => 0,
                    _ => null,
                };
                switch (values[i])
                {
                    case not null when length is { } px && ox is null:
                        ox = px;
                        break;
                    case not null when length is { } px && oy is null:
                        oy = px;
                        break;
                    case not null when length is { } px && px >= 0 && blur is null:
                        blur = px;
                        break;
                    case CssColor or CssKeyword { Name: "currentcolor" } when color is null && (i == 0 || i == values.Count - 1):
                        color = values[i] as CssColor ?? currentColor;
                        break;
                    default:
                        return null;
                }
            }
        }

        if (ox is null || oy is null)
        {
            return null; // both offsets are required
        }

        return new FilterFunction(FilterFunctionKind.DropShadow, blur ?? 0, ox.Value, oy.Value, color ?? currentColor);
    }
}
