// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Common;
using Starling.Css.Cascade;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Bindings;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Paint.Svg;

namespace Starling.Engine;

public sealed partial class PageSession
{
    private Element? _hoverStyleTarget;
    private (double X, double Y, object? Geometry)? _lastPointerHit;

    // Kept between hit tests of an unanimated tree while its geometry, scroll offsets and stacking styles hold.
    private readonly BoxHitTester.HitIndex _hitIndex = new();
    private (CursorKey Key, PageCursor Cursor)? _cursor;

    // What the cursor at a still pointer depends on. The laid-out inputs change with every restyle, including one
    // that changes only cursor, so a style edit under the pointer resolves again without a move.
    private readonly record struct CursorKey(double X, double Y, LayoutInputs? Inputs, object Root, int Geometry,
        int Stacking, int Offsets);

    public Task<PageState> ScrollToAsync(double x, double y, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ValidatePoint(x, y, nameof(x), nameof(y));
            RequirePage().ScrollState.WriteRoot(x, y);
            return State();
        }, ct);

    /// <summary>
    /// Turns the wheel at a viewport point. A cancelable <c>wheel</c> event fires at the element under the point
    /// first. Unless the page cancels it, the delta in CSS pixels scrolls the innermost scroll container under the
    /// point that can move that way on each axis, then the page, unless the viewport's overflow on that axis is
    /// <c>hidden</c>. The <c>scroll</c> events fire on the next <see cref="AdvanceAsync"/>.
    /// </summary>
    public Task<PageState> ScrollAsync(double x, double y, double deltaX, double deltaY, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ValidatePoint(x, y, nameof(x), nameof(y));
            ValidatePoint(deltaX, deltaY, nameof(deltaX), nameof(deltaY));
            NoteMove(x, y);
            if (_input.Wheel(NewPointer(x, y, MouseButton.Primary, EventModifiers.None), deltaX, deltaY))
            {
                RelayoutIfNeeded();
                return State();
            }

            ScrollChain.Scroll(RequirePage().ScrollState, Hit(x, y).Box, deltaX, deltaY);
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>
    /// Moves the pointer to a viewport point. Boundary events (<c>over</c>, <c>out</c>, <c>enter</c>, <c>leave</c>)
    /// fire when the element under the pointer changes, then <c>pointermove</c> and <c>mousemove</c>, whose
    /// <c>movementX</c> and <c>movementY</c> hold the distance from the previous move.
    /// </summary>
    public Task<PageState> MoveAsync(double x, double y, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ValidatePoint(x, y, nameof(x), nameof(y));
            NoteMove(x, y);
            _input.Move(NewPointer(x, y, MouseButton.Primary, EventModifiers.None));
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>Ends an interrupted mouse gesture, releasing pointer capture without activating its target.</summary>
    public Task<PageState> CancelPointerAsync(CancellationToken ct = default)
        => StateAsync(() =>
        {
            _ = RequirePage();
            _input.CancelPointer();
            _lastPointerHit = null;
            RelayoutIfNeeded();
            return State();
        }, ct);

    // A move, press, release or wheel turn leaves the pointer here, hit tested against the current geometry. A later
    // frame hit tests it again once that geometry changes.
    private void NoteMove(double x, double y) => _lastPointerHit = (x, y, PointerGeometry());

    // Once a frame, hit tests a still pointer again when layout, an animation, the DOM or a scroll may have moved
    // content under it, firing the boundary events a move would. Returns true when the hovered element changed.
    private bool RehoverIfMoved()
    {
        if (_lastPointerHit is not { } hit)
        {
            return false;
        }

        var geometry = PointerGeometry();
        if (Equals(geometry, hit.Geometry))
        {
            return false;
        }

        _lastPointerHit = hit with { Geometry = geometry };
        return _input.Rehover(hit.X, hit.Y);
    }

    // Every call reports the cursor, so it hit tests again only when the pointer, the styles or the geometry change.
    private PageCursor Cursor()
    {
        if (_page is not { } page || _lastPointerHit is not { } pointer)
        {
            return PageCursor.Default;
        }

        var layout = page.LayoutSessionIfAny;
        var key = new CursorKey(pointer.X, pointer.Y, _styledInputs, page.Root, layout?.GeometryVersion ?? 0,
            layout?.StackingVersion ?? 0, page.ScrollState.OffsetVersion);
        if (_cursor is { } kept && kept.Key == key)
        {
            return kept.Cursor;
        }

        var cursor = BoxHitTester.ResolveCursor(Hit(pointer.X, pointer.Y));
        _cursor = (key, cursor);
        return cursor;
    }

    // What decides which box lies under a still pointer: the laid-out inputs, without the hover, focus and active
    // state that only restyle, the box tree and the layout passes run over it, and the scroll offsets.
    private (LayoutInputs?, object, int, int) PointerGeometry()
    {
        var page = RequirePage();
        return (_styledInputs is { } inputs ? inputs with { Hovered = null, Focused = null, Active = null } : null,
            page.Root, page.LayoutSessionIfAny?.GeometryVersion ?? 0, page.ScrollState.OffsetVersion);
    }

    // The page's cascade matches :hover and :active in its own document, so a frame's element counts as its frame.
    private void SetHoverTarget(Element? target)
    {
        target = _input.InPageDocument(target);
        var page = RequirePage();
        page.Style.InteractionContext = InteractionContext(page.Document, target);
        _hoverStyleTarget = page.Style.HoverStyleTarget(target);
    }

    private SelectorMatchContext InteractionContext(Document document, Element? hovered) => new()
    {
        HoveredElement = hovered,
        ActiveElement = _input.InPageDocument(_input.ActiveElement),
    };

    // The style PaintFrame paints a box with: a relayout bakes animations
    // into the tree, and an animation frame overlays them.
    private ComputedStyle? PaintStyle(Box box) => _animationTree ? RequirePage().FrameStyleLookup(box) : box.Style;

    /// <summary>
    /// Clicks the primary button at a viewport point: the pointer moves there if it is elsewhere, then the button
    /// is pressed and released as <see cref="MouseDownAsync"/> and <see cref="MouseUpAsync"/> do. A navigation the
    /// click starts, such as following a link, has committed its document when the call returns, and the result
    /// reports the new URL. <see cref="WhenLoadedAsync"/> waits for the rest of that load.
    /// </summary>
    public Task<Result<PageState, RenderError>> ClickAsync(double x, double y, CancellationToken ct = default)
        => NavigatingAsync(() =>
        {
            ValidatePoint(x, y, nameof(x), nameof(y));
            return ClickAtAsync(NewPointer(x, y, MouseButton.Primary, EventModifiers.None));
        }, ct);

    /// <summary>
    /// Clicks the first element that matches <paramref name="selector"/> as a user would. Its scroll containers and
    /// the page scroll it into view when it is not fully visible, and the click lands at the centre of its visible
    /// part. When another element covers that point, the click goes to that element, as in a browser, and the
    /// result is an error that names it. An element with no visible box gets no events and an error.
    /// </summary>
    /// <exception cref="InvalidOperationException">No element matches.</exception>
    public Task<Result<PageState, RenderError>> ClickAsync(string selector, CancellationToken ct = default)
        => NavigatingAsync(() => ClickElementAsync(selector, First(selector), offset: null), ct);

    /// <summary>
    /// Clicks the first element that matches <paramref name="selector"/> at (<paramref name="offsetX"/>,
    /// <paramref name="offsetY"/>) CSS pixels from the top-left corner of its border box, scrolling it into view as
    /// <see cref="ClickAsync(string, CancellationToken)"/> does. The point may lie outside the element. When it
    /// lies outside the viewport after scrolling, nothing is clicked and the result is an error.
    /// </summary>
    /// <exception cref="InvalidOperationException">No element matches.</exception>
    public Task<Result<PageState, RenderError>> ClickAsync(string selector, double offsetX, double offsetY, CancellationToken ct = default)
        => NavigatingAsync(() =>
        {
            ValidatePoint(offsetX, offsetY, nameof(offsetX), nameof(offsetY));
            return ClickElementAsync(selector, First(selector), (offsetX, offsetY));
        }, ct);

    /// <summary>
    /// Presses <paramref name="button"/> at a viewport point, moving the pointer there first when it is elsewhere.
    /// Dispatches <c>pointerdown</c> and <c>mousedown</c>, or <c>pointermove</c> and <c>mousedown</c> when another
    /// button is already held. The button stays held, so <see cref="MoveAsync"/> reports it in <c>buttons</c>, until
    /// <see cref="MouseUpAsync"/> releases it. <c>detail</c> counts the presses of a click run.
    /// </summary>
    public Task<PageState> MouseDownAsync(double x, double y, MouseButton button, bool shift = false, bool ctrl = false,
        bool alt = false, bool meta = false, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ValidatePoint(x, y, nameof(x), nameof(y));
            NoteMove(x, y);
            _input.Press(NewPointer(x, y, button, Modifiers(shift, ctrl, alt, meta)));
            RelayoutIfNeeded();
            return State();
        }, ct);

    /// <summary>
    /// Releases <paramref name="button"/> at a viewport point, moving the pointer there first when it is elsewhere.
    /// Dispatches <c>pointerup</c> and <c>mouseup</c>, or <c>pointermove</c> and <c>mouseup</c> while another button
    /// stays held. The release then fires <c>click</c> for the primary button, which can follow a link, or
    /// <c>auxclick</c> for another, at the nearest common ancestor of the pressed and released elements. The second
    /// click of a run also fires <c>dblclick</c>. A navigation the click starts has committed its document when the
    /// call returns.
    /// </summary>
    public Task<Result<PageState, RenderError>> MouseUpAsync(double x, double y, MouseButton button, bool shift = false,
        bool ctrl = false, bool alt = false, bool meta = false, CancellationToken ct = default)
        => NavigatingAsync(() =>
        {
            ValidatePoint(x, y, nameof(x), nameof(y));
            NoteMove(x, y);
            _input.Release(NewPointer(x, y, button, Modifiers(shift, ctrl, alt, meta)));
            RelayoutIfNeeded();
            return Task.FromResult(Result<PageState, RenderError>.Ok(State()));
        }, ct);

    private Task<Result<PageState, RenderError>> ClickAtAsync(PointerInput pointer)
    {
        NoteMove(pointer.X, pointer.Y);
        _input.Click(pointer);
        RelayoutIfNeeded();
        return Task.FromResult(Result<PageState, RenderError>.Ok(State()));
    }

    // Clicks element at offset from its border box's top-left corner, or at the centre of its visible part.
    private async Task<Result<PageState, RenderError>> ClickElementAsync(string selector, Element element, (double X, double Y)? offset)
    {
        if (ScrollIntoView(element, offset) is not { } point)
        {
            return Result<PageState, RenderError>.Err(new RenderError(offset is null
                ? $"The element matching '{selector}' has no visible box to click."
                : $"The point to click in the element matching '{selector}' is not in the viewport."));
        }

        var where = string.Create(CultureInfo.InvariantCulture, $"({point.X:0.##}, {point.Y:0.##})");
        if (_input.ScrollbarTakesPress(point.X, point.Y))
        {
            return Result<PageState, RenderError>.Err(new RenderError(
                $"A scrollbar covers the point {where} to click for the element matching '{selector}'."));
        }

        var hit = HitTarget(point.X, point.Y);
        var result = await ClickAtAsync(NewPointer(point.X, point.Y, MouseButton.Primary, EventModifiers.None))
            .ConfigureAwait(false);
        if (result.IsErr || (hit is not null && IsInclusiveAncestor(element, hit)))
        {
            return result;
        }

        var covering = hit is null ? "nothing" : Describe(hit);
        return Result<PageState, RenderError>.Err(new RenderError(
            $"The click at {where} for the element matching '{selector}' reached {covering}, which covers it."));

        static string Describe(Element element)
            => "<" + element.LocalName + (element.Id.Length > 0 ? "#" + element.Id : "") + ">";
    }

    // Scrolls each scroll container of the element's first box, then the page, to centre the box on an axis where
    // it is not fully visible. Returns the viewport centre of the box's visible part, or null when no part shows.
    private (double X, double Y)? ScrollIntoView(Element element, (double X, double Y)? offset)
    {
        var page = RequirePage();
        var store = page.ScrollState;
        if (Locate(page, element) is not { } placement)
        {
            return null;
        }

        foreach (var container in placement.ScrollContainers)
        {
            if (!store.TryGet(container, out var state) || Locate(page, container) is not { } port
                || Locate(page, element) is not { } current)
            {
                continue;
            }

            var portX = port.BorderBox.X + port.Border.Left;
            var portY = port.BorderBox.Y + port.Border.Top;
            var dx = CentreOffset(current.BorderBox.X, current.BorderBox.Width, portX, state.ScrollportWidth);
            var dy = CentreOffset(current.BorderBox.Y, current.BorderBox.Height, portY, state.ScrollportHeight);
            if (dx != 0 || dy != 0)
            {
                store.Write(container, state.OffsetX + dx, state.OffsetY + dy);
            }
        }

        if (Locate(page, element) is not { } inner)
        {
            return null;
        }

        placement = inner;
        if (!placement.FixedToViewport)
        {
            var root = store.Root;
            var dx = CentreOffset(placement.BorderBox.X, placement.BorderBox.Width, root.OffsetX, _options.Viewport.Width);
            var dy = CentreOffset(placement.BorderBox.Y, placement.BorderBox.Height, root.OffsetY, _options.Viewport.Height);
            if (dx != 0 || dy != 0)
            {
                store.WriteRoot(root.OffsetX + dx, root.OffsetY + dy);
                placement = Locate(page, element) ?? placement;
            }
        }

        var scroll = store.Root;
        if (offset is { } at)
        {
            var x = placement.BorderBox.X - scroll.OffsetX + at.X;
            var y = placement.BorderBox.Y - scroll.OffsetY + at.Y;
            return x >= 0 && y >= 0 && x < _options.Viewport.Width && y < _options.Viewport.Height ? (x, y) : null;
        }

        var visible = placement.Visible;
        var left = Math.Max(visible.X - scroll.OffsetX, 0);
        var top = Math.Max(visible.Y - scroll.OffsetY, 0);
        var right = Math.Min(visible.Right - scroll.OffsetX, _options.Viewport.Width);
        var bottom = Math.Min(visible.Bottom - scroll.OffsetY, _options.Viewport.Height);
        return right > left && bottom > top ? ((left + right) / 2, (top + bottom) / 2) : null;

        // The scroll that centres [start, start + size) in [portStart, portStart + port), or 0 when it already fits.
        static double CentreOffset(double start, double size, double portStart, double port)
            => start >= portStart && start + size <= portStart + port ? 0 : start + (size / 2) - (portStart + (port / 2));
    }

    private BoxHitTester.Placement? Locate(LaidOutPage page, Element element)
    {
        var scroll = page.ScrollState.Root;
        return BoxHitTester.Locate(page.Root, element, scroll.OffsetX, scroll.OffsetY, page.ScrollOffsetLookup,
            page.StickyShiftLookup, PaintStyle) ?? LocateInSvg(page, element);
    }

    // An element inside an inline svg has no box: it is placed by its
    // bounding box in the svg's content box.
    private BoxHitTester.Placement? LocateInSvg(LaidOutPage page, Element element)
    {
        if (InlineSvgScene.OutermostSvg(element) is not { } svg || ReferenceEquals(svg, element)
            || svg.OwnerDocument is not { } document || Locate(page, svg) is not { } outer)
        {
            return null;
        }

        var x = outer.BorderBox.X + outer.Border.Left + outer.Padding.Left;
        var y = outer.BorderBox.Y + outer.Border.Top + outer.Padding.Top;
        var width = outer.BorderBox.Width - outer.Border.Left - outer.Border.Right - outer.Padding.Left - outer.Padding.Right;
        var height = outer.BorderBox.Height - outer.Border.Top - outer.Border.Bottom - outer.Padding.Top - outer.Padding.Bottom;
        if (InlineSvgScene.For(document).Geometry(element, width, height, Dom.Svg.SvgGeometryQuery.LayoutBox) is not { } geometry)
        {
            return null;
        }

        var bounds = geometry.Bounds;
        var box = new Rect(x + bounds.X, y + bounds.Y, bounds.Width, bounds.Height);
        return new BoxHitTester.Placement(box, BoxHitTester.Intersect(box, outer.Visible), Edges.Zero, Edges.Zero, outer.ScrollContainers,
            outer.FixedToViewport);
    }

    private static bool IsInclusiveAncestor(Element ancestor, Node node) => ShadowIncluding.IsInclusiveAncestor(ancestor, node);

    // Forgets the pointer state that belongs to the outgoing page.
    private void ResetPointer()
    {
        _hoverStyleTarget = null;
        _lastPointerHit = null;
        _cursor = null;
        _input.Reset();
    }

    private static EventModifiers Modifiers(bool shift, bool ctrl, bool alt, bool meta)
        => (shift ? EventModifiers.Shift : 0) | (ctrl ? EventModifiers.Control : 0)
            | (alt ? EventModifiers.Alt : 0) | (meta ? EventModifiers.Meta : 0);

    private static PointerInput NewPointer(double x, double y, MouseButton button, EventModifiers modifiers)
        => new(x, y, button, modifiers);

    private BoxHitTester.HitResult Hit(double x, double y)
    {
        ValidatePoint(x, y, nameof(x), nameof(y));
        var page = RequirePage();
        var scroll = page.ScrollState.Root;
        BoxHitTester.HitIndex? index = null;
        if (!_animationTree && page.LayoutSessionIfAny is { } session)
        {
            index = _hitIndex;
            index.KeyTo((page.Root, session.GeometryVersion, session.StackingVersion, page.ScrollState.ElementOffsetVersion));
        }

        return BoxHitTester.HitTest(page.Root, x + scroll.OffsetX, y + scroll.OffsetY,
            scroll.OffsetX, scroll.OffsetY, page.ScrollOffsetLookup, page.StickyShiftLookup, PaintStyle, index);
    }

    // The element under a viewport point. A point in the visible content box of a frame that shows a document, and
    // that no modal dialog makes inert, hits that document, so its listeners and its window's user activation get the
    // input. The point passes through the frame's transforms first.
    private Element? HitTarget(double x, double y)
    {
        var hit = InlineSvgHitTest.Target(Hit(x, y).Box, x, y, PaintStyle, RequirePage().ScrollState);
        ILayoutHost? host = RequirePage().Scripting?.LayoutHost;
        for (var depth = 0; hit is not null && host is not null && depth < MaxFrameHitDepth; depth++)
        {
            if (FrameContent(host, hit, x, y) is not { Inside: true } frame || frame.Layout.HitTest(frame.X, frame.Y) is not { } inner)
            {
                break;
            }

            (hit, host, x, y) = (inner, frame.Layout, frame.X, frame.Y);
        }

        return hit;
    }

    // Matches the frame nesting cap of the engine's frame layouts.
    private const int MaxFrameHitDepth = 8;

    // A page viewport point in the viewport of a document that HitTarget returns elements of. The point itself for
    // the page's document, or for one that no laid-out frame shows.
    private (double X, double Y) DocumentPoint(Document document, double x, double y) =>
        PointIn(document, x, y, 0) is { } placed ? (placed.X, placed.Y) : (x, y);

    private (double X, double Y, double Width, double Height)? FrameContentPoint(Element element, double x, double y)
    {
        if (element.OwnerDocument is not { } document || PointIn(document, x, y, 0) is not { } placed
            || !placed.Layout.TryGetBoxSizes(element, out var sizes)
            || !placed.Layout.TryConvertPoint(document, QuadBox.Border, element, QuadBox.Content, placed.X, placed.Y, out var point))
        {
            return null;
        }

        return (point.X, point.Y, sizes.ContentWidth, sizes.ContentHeight);
    }

    private (ILayoutHost Layout, double X, double Y)? PointIn(Document document, double x, double y, int depth)
    {
        var page = RequirePage();
        if (ReferenceEquals(document, page.Document))
        {
            return page.Scripting?.LayoutHost is { } host ? (host, x, y) : null;
        }

        if (depth >= MaxFrameHitDepth || FrameContext.FrameOf(document) is not { OwnerDocument: { } container } frameElement
            || PointIn(container, x, y, depth + 1) is not { } parent
            || FrameContent(parent.Layout, frameElement, parent.X, parent.Y) is not { } frame || !ReferenceEquals(frame.Document, document))
        {
            return null;
        }

        return (frame.Layout, frame.X, frame.Y);
    }

    // The document a frame element shows, its layout, and the viewport point (x, y) of the layout that holds the
    // element mapped back through the element's transforms into its content box. Inside is false for a point outside
    // that content box, which a captured pointer can still report.
    private static (Document Document, ILayoutHost Layout, double X, double Y, bool Inside)? FrameContent(
        ILayoutHost host, Element element, double x, double y)
    {
        if (!IFrameBinding.IsFrameElement(element) || HtmlDialog.IsInert(element) || IFrameBinding.TryGetContext(element) is not { } context
            || host.ForFrame(element, context.Document) is not { } layout || element.OwnerDocument is not { } owner
            || !host.TryGetBoxSizes(element, out var sizes)
            || !host.TryConvertPoint(owner, QuadBox.Border, element, QuadBox.Content, x, y, out var point)
            || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
        {
            return null;
        }

        var inside = point.X >= 0 && point.Y >= 0 && point.X < sizes.ContentWidth && point.Y < sizes.ContentHeight;
        return (context.Document, layout, point.X, point.Y, inside);
    }
}

/// <summary>A mouse button, numbered as the DOM <c>MouseEvent.button</c> value.</summary>
public enum MouseButton
{
    Primary = 0,
    Auxiliary = 1,
    Secondary = 2,
}
