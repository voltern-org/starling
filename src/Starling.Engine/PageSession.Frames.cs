// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Paint;

namespace Starling.Engine;

public sealed partial class PageSession
{
    private FrameInputs? _renderedInputs;

    // Includes hover changes applied to paint alone. A load's own layout samples no
    // animation or focus styles, so the first advance must still lay it out.
    private LayoutInputs? _styledInputs;

    // The document's LayoutVersionOutsideControlValues when _styledInputs was laid out.
    private int _layoutVersionOutsideControlValues;

    // The selection and DOM state the caret blink restarted at, and when.
    private (EditingSelection Selection, int DomVersion, long StartMs)? _caretBlink;

    // The horizontal scroll of the focused text control's value, kept between frames.
    private (Element Control, double ScrollX)? _controlScroll;

    private RetainedFrame? _retainedFrame;

    // The last animation frame's display list.
    private readonly Paint.DisplayList.RetainedDisplayList _displayList = new();

    // The text controls whose value layout changed in place since the last frame.
    private readonly HashSet<Element> _repaintControls = new(ReferenceEqualityComparer.Instance);

    // [Spec] HTML leaves caret blinking to the user agent; Chrome and Firefox show and hide it every 500 ms.
    private const long CaretBlinkMs = 500;

    /// <summary>
    /// Sets device pixels per CSS pixel. Layout and input stay in CSS pixels. Works before the first
    /// navigation; a loaded page sees the new <c>window.devicePixelRatio</c> and <c>resolution</c> media
    /// feature at once, and its styles cascade again.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The scale is not finite and positive, or the frame would be too large.</exception>
    public Task<PageState> SetDeviceScaleAsync(double scale, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ValidateFrame(_options.Viewport, scale, nameof(scale));
            _options = _options with { DeviceScaleFactor = scale };
            _retainedFrame = null;
            if (_page is null)
            {
                return State();
            }

            // Media queries evaluated from the scale change read the new media context.
            Relayout();
            _page.Scripting?.SetDevicePixelRatio(scale);
            Relayout();
            ImageEnvironmentChanged();
            return State();
        }, ct);

    /// <summary>The size <see cref="RenderAsync"/> will return, without painting. Works before the first navigation.</summary>
    public Task<FramePixelSize> GetFrameSizeAsync(CancellationToken ct = default)
        => ReadAsync(FrameSize, ct);

    /// <summary>
    /// False only when the next <see cref="RenderAsync"/> would return the same pixels as the last one.
    /// True after a navigation, resize, scale change, scroll, focus or style-relevant hover change, DOM change outside
    /// unrendered elements such as <c>title</c> and <c>script</c>, or while an animation or transition
    /// runs. An attribute write counts as a DOM change only when
    /// <see cref="Document.AttributeAffectsRendering"/> holds for it. A script that runs every frame
    /// without such a change leaves it false. False before any page has loaded.
    /// </summary>
    public Task<bool> NeedsRenderAsync(CancellationToken ct = default)
        => ReadAsync(() => CurrentFrameInputs() != _renderedInputs, ct);

    private RenderedBitmap PaintFrame()
    {
        var page = RequirePage();
        var scroll = page.ScrollState.Root;
        var viewport = new Starling.Layout.Rect(scroll.OffsetX, scroll.OffsetY, page.Viewport.Width, page.Viewport.Height);
        var scale = (float)_options.DeviceScaleFactor;
        Func<Starling.Layout.Box.Box, Starling.Css.Cascade.ComputedStyle?>? paintStyle = _animationTree ? page.FrameStyleLookup : null;
        var inputs = CurrentFrameInputs()!.Value;
        var damage = page.LayoutSessionIfAny is { } session ? session.TakePaintDamage() : [];

        // Nothing that paints changed, so neither did the editing paint or the control scroll it keeps.
        if (_retainedFrame is { } same && same.Inputs == inputs && ReferenceEquals(same.Root, page.Root)
            && same.DisplayListVersion == page.DisplayListVersion && damage is { Count: 0 } && _repaintControls.Count == 0)
        {
            _renderedInputs = inputs;
            return new RenderedBitmap(same.Width, same.Height, same.Pixels.ToArray());
        }

        var editing = ResolveEditingPaint(page);
        var picker = SelectPickerLayout.Of(page);
        var pickerBounds = picker is null ? (Starling.Layout.Rect?)null
            : new Starling.Layout.Rect(picker.Bounds.X + viewport.X, picker.Bounds.Y + viewport.Y, picker.Bounds.Width, picker.Bounds.Height);
        var overlay = picker?.Paint(viewport.X, viewport.Y);
        RenderedBitmap frame;
        byte[]? pixels = null;

        if (_retainedFrame is { } retained && RepaintChangedRegions(retained))
        {
            pixels = retained.Pixels;
            frame = new RenderedBitmap(retained.Width, retained.Height, pixels.ToArray());
        }
        else if (_animationTree && editing is null && overlay is null)
        {
            _displayList.ForgetPaintOrder();
            // A frame whose animations change only transforms, opacities, filters, clip paths and
            // masks repaints where those elements painted and now paint. Its display list patches the
            // last frame's when only transforms, opacities and filters change.
            var changing = page.Style.Compositor.ElementsChangingOnly(Paint.DisplayList.DisplayListBuilder.IsPatchable);
            var damaged = changing ?? page.Style.Compositor.ElementsChangingOnly(InkBounded);
            var builtFrom = (page.DisplayListVersion, inputs with { Layout = inputs.Layout with { AnimationTimeMs = null } }, viewport);
            if (AnimationDamage(page, inputs, damaged) is { } region && _retainedFrame is { } last
                && last.Inputs.ScrollGeometryVersion == inputs.ScrollGeometryVersion
                && _painter.RepaintCpuViewportRegion(_displayList, builtFrom, changing, page.Root, viewport, scale, page.Images,
                    page.WebFonts, page.ScrollState, page.FrameStyleLookup, last.Pixels, region, Paint.DisplayList.ScrollbarMode.Overlay))
            {
                pixels = last.Pixels;
                frame = new RenderedBitmap(last.Width, last.Height, pixels.ToArray());
            }
            else
            {
                frame = _painter.PaintCpuViewport(_displayList, builtFrom, changing, page.Root, viewport, scale, page.Images,
                    page.WebFonts, page.ScrollState, page.FrameStyleLookup, Paint.DisplayList.ScrollbarMode.Overlay);
            }
        }
        else
        {
            _animatedInk.Clear();
            frame = _painter.PaintCpuViewport(page.Root, viewport, scale, page.Images, page.WebFonts, page.ScrollState,
                paintStyle, editing, _displayList, overlay, Paint.DisplayList.ScrollbarMode.Overlay);
        }

        if (pixels is null)
        {
            pixels = _retainedFrame?.Pixels is { } kept && kept.Length == frame.Rgba.Length ? kept : new byte[frame.Rgba.Length];
            Buffer.BlockCopy(frame.Rgba, 0, pixels, 0, pixels.Length);
        }

        _retainedFrame = new RetainedFrame(inputs, page.Root, page.DisplayListVersion,
            inputs.Editing.Selection.Control is { } control ? ControlScrollX(control.Element) : 0)
        {
            Width = frame.Width,
            Height = frame.Height,
            Pixels = pixels,
            PickerBounds = pickerBounds,
        };

        _repaintControls.Clear();
        _renderedInputs = inputs;
        return frame;

        // Repaints in the retained pixels only what changed, when the changes allow it. A region the painter
        // cannot repaint alone leaves the pixels partly repainted, and the full paint that follows replaces them all.
        bool RepaintChangedRegions(RetainedFrame retained)
        {
            if (damage is null || ChangedRects(page, retained, inputs, damage, pickerBounds) is not { } regions)
            {
                return false;
            }

            KeepPaintOrder(retained, inputs, damage);
            if (regions.Count == 0)
            {
                return true;
            }

            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            foreach (var region in regions)
            {
                left = Math.Min(left, region.X);
                top = Math.Min(top, region.Y);
                right = Math.Max(right, region.X + region.Width);
                bottom = Math.Max(bottom, region.Y + region.Height);
            }

            var bounds = new Starling.Layout.Rect(left, top, right - left, bottom - top);
            return _painter.RepaintCpuViewportRegion(page.Root, viewport, scale, page.Images, page.WebFonts, page.ScrollState,
                paintStyle, editing, _displayList, overlay, retained.Pixels, bounds, Paint.DisplayList.ScrollbarMode.Overlay);
        }
    }

    // Marks in the paint order each box that took a new style since the retained frame, and drops the
    // order when a scroll moved the boxes it recorded or a control's text changed.
    private void KeepPaintOrder(RetainedFrame retained, FrameInputs inputs, IReadOnlyList<Starling.Layout.Incremental.PaintDamage> damage)
    {
        // A control's text changes without a restyle.
        if (inputs.ScrollVersion != retained.Inputs.ScrollVersion || inputs.Editing != retained.Inputs.Editing || _repaintControls.Count > 0)
        {
            _displayList.ForgetPaintOrder();
            return;
        }

        foreach (var (box, before) in damage)
        {
            _displayList.Restyled(box, before);
        }
    }

    // The page rects covering every pixel that changed since the retained frame, when only text
    // controls and paint-only styles changed: a control whose value changed, or that scrolled,
    // repaints whole, a control whose selection or caret alone changed repaints the lines of its old
    // and new selection, and a box that took a new paint style repaints its subtree. Null when
    // anything else that paints changed too.
    private List<Starling.Layout.Rect>? ChangedRects(LaidOutPage page, RetainedFrame retained, FrameInputs inputs,
        IReadOnlyList<Starling.Layout.Incremental.PaintDamage> damage, Starling.Layout.Rect? pickerBounds)
    {
        var before = retained.Inputs;
        if (!ReferenceEquals(retained.Root, page.Root) || _styledInputs != inputs.Layout
            || inputs.Layout != (before.Layout with
            {
                DomVersion = inputs.Layout.DomVersion,
                Hovered = inputs.Layout.Hovered,
                Active = inputs.Layout.Active,
            })
            || inputs != (before with
            {
                Layout = inputs.Layout,
                ScrollVersion = inputs.ScrollVersion,
                ScrollGeometryVersion = inputs.ScrollGeometryVersion,
                Editing = inputs.Editing,
                Picker = inputs.Picker,
            }))
        {
            return null;
        }

        var controls = _repaintControls;
        (ControlSelection Before, ControlSelection After)? selected = null;
        if (inputs.Editing != before.Editing)
        {
            if (inputs.Editing.Selection.Document != before.Editing.Selection.Document
                || inputs.Editing.HasFocus != before.Editing.HasFocus
                || inputs.Editing.Selection.Control is not { } after
                || before.Editing.Selection.Control is not { } previous
                || !ReferenceEquals(after.Element, previous.Element))
            {
                return null;
            }

            var control = after.Element;
            if (!controls.Contains(control) && inputs.Editing.Composition == before.Editing.Composition
                && inputs.ScrollVersion == before.ScrollVersion && ControlScrollX(control) == retained.TextScrollX)
            {
                selected = (previous, after);
            }

            controls.Add(control);
        }

        if (!page.ScrollState.MovedOnlyWithin(before.ScrollVersion, controls)
            || !page.ScrollState.GeometryChangedOnlyWithin(before.ScrollGeometryVersion, controls))
        {
            return null;
        }

        // A control whose scrollbar changed repaints whole, scrollbar included.
        if (inputs.ScrollGeometryVersion != before.ScrollGeometryVersion)
        {
            selected = null;
        }

        var geometry = new BoxGeometry(page.ScrollState);
        var root = page.ScrollState.Root;
        var rects = new List<Starling.Layout.Rect>();
        var area = 0d;
        foreach (var change in damage)
        {
            var (box, style) = change;
            // The root's and the body's backgrounds can paint the whole canvas.
            if (box.Element is { } element
                && (ReferenceEquals(element, page.Document.DocumentElement) || ReferenceEquals(element, page.Document.Body)))
            {
                return null;
            }

            if (!IsIn(page.Root, box))
            {
                return null;
            }

            Starling.Layout.Rect ink;
            if (change.Within is { } within)
            {
                var mapped = geometry.ToViewport(box, new Starling.Layout.Rect(within.X - 1, within.Y - 1, within.Width + 2, within.Height + 2));
                ink = WithFilterReach(geometry, box, new Starling.Layout.Rect(mapped.X, mapped.Y, mapped.Width, mapped.Height),
                    static box => box.Style, style);
            }
            else if (SubtreeInk(geometry, box, style, static box => box.Style) is { } subtree)
            {
                ink = subtree;
            }
            else
            {
                return null;
            }

            area += ink.Width * ink.Height;
            rects.Add(new Starling.Layout.Rect(ink.X + root.OffsetX, ink.Y + root.OffsetY, ink.Width, ink.Height));
        }

        // A picker that opened, closed or changed repaints where it painted and where it paints now.
        if (inputs.Picker != before.Picker || retained.PickerBounds != pickerBounds)
        {
            foreach (var bounds in (ReadOnlySpan<Starling.Layout.Rect?>)[retained.PickerBounds, pickerBounds])
            {
                if (bounds is { } rect)
                {
                    area += rect.Width * rect.Height;
                    rects.Add(rect);
                }
            }
        }

        // Past the viewport's area, painting the regions costs more than the frame.
        if (area >= page.Viewport.Width * page.Viewport.Height)
        {
            return null;
        }

        if (controls.Count == 0)
        {
            return rects;
        }

        var found = 0;
        var pending = new Stack<Starling.Layout.Box.Box>();
        pending.Push(page.Root);
        while (pending.TryPop(out var box))
        {
            if (box.Element is { } element && controls.Contains(element))
            {
                found++;
                foreach (var local in selected is { } lines && ReferenceEquals(element, lines.After.Element)
                    ? SelectionLines(page, box, lines.Before, lines.After)
                    : [WholeBox(box)])
                {
                    var rect = geometry.ToViewport(box, local);
                    rects.Add(new Starling.Layout.Rect(rect.X + root.OffsetX, rect.Y + root.OffsetY, rect.Width, rect.Height));
                }

                continue;
            }

            foreach (var child in box.Children)
            {
                pending.Push(child);
            }
        }

        // A changed control without a box, such as one that stopped rendering, leaves its old pixels unknown.
        return found == controls.Count ? rects : null;
    }

    // The caret may sit on the content edge of a control without padding or border, so rects reach past it.
    private const double RepaintReach = 2;

    private static bool IsIn(Starling.Layout.Box.Box root, Starling.Layout.Box.Box box)
    {
        var current = box;
        while (current.Parent is { } parent)
        {
            current = parent;
        }

        return ReferenceEquals(current, root);
    }

    // The viewport bounds of every pixel the subtree of box paints, with the box in its style or in
    // before: each box's border box and each text fragment, widened by the outline, by a font size
    // for glyph overhang and by the filters of the box and its ancestors in styleOf. Null when a
    // shadow, or a filter inside the subtree, can paint past those bounds.
    private static Starling.Layout.Rect? SubtreeInk(BoxGeometry geometry, Starling.Layout.Box.Box box,
        Starling.Css.Cascade.ComputedStyle before, Func<Starling.Layout.Box.Box, Starling.Css.Cascade.ComputedStyle?> styleOf,
        Stack<Starling.Layout.Box.Box>? pending = null)
    {
        if (Reach(before, filtered: true) is not { } beforeReach)
        {
            return null;
        }

        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        pending ??= new Stack<Starling.Layout.Box.Box>();
        pending.Clear();
        pending.Push(box);
        while (pending.TryPop(out var current))
        {
            // A text box carries its element's style but paints in that element's filter group.
            var filtered = ReferenceEquals(current, box) || current is Starling.Layout.Box.TextBox;
            if (current.Style is not { } style || Reach(style, filtered) is not { } reach)
            {
                if (current.Style is not null)
                {
                    return null;
                }

                reach = RepaintReach;
            }

            if (ReferenceEquals(current, box))
            {
                reach = Math.Max(reach, beforeReach);
            }

            if (current is Starling.Layout.Box.TextBox text)
            {
                foreach (var fragment in text.Fragments)
                {
                    Add(current, new Starling.Layout.Rect(fragment.X, fragment.Y, fragment.Width, fragment.Height), reach);
                }
            }
            else
            {
                Add(current, new Starling.Layout.Rect(0, 0, current.Frame.Width, current.Frame.Height), reach);
            }

            foreach (var child in current.Children)
            {
                pending.Push(child);
            }
        }

        return left > right
            ? new Starling.Layout.Rect(0, 0, 0, 0)
            : WithFilterReach(geometry, box, new Starling.Layout.Rect(left, top, right - left, bottom - top), styleOf, before);

        void Add(Starling.Layout.Box.Box owner, Starling.Layout.Rect local, double reach)
        {
            var rect = geometry.ToViewport(owner,
                new Starling.Layout.Rect(local.X - reach, local.Y - reach, local.Width + (2 * reach), local.Height + (2 * reach)));
            left = Math.Min(left, rect.X);
            top = Math.Min(top, rect.Y);
            right = Math.Max(right, rect.X + rect.Width);
            bottom = Math.Max(bottom, rect.Y + rect.Height);
        }

        // How far past its box a style paints, or null when a shadow or, unless filtered, a filter decides that.
        static double? Reach(Starling.Css.Cascade.ComputedStyle style, bool filtered)
        {
            if (style.GetPropertyValue("box-shadow") != "none"
                || style.Get(Starling.Css.Properties.PropertyId.TextShadow) is Starling.Css.Values.CssTextShadow { Layers.Count: > 0 }
                || (!filtered && style.GetPropertyValue("filter") != "none") || style.GetPropertyValue("backdrop-filter") != "none"
                || style.Get(Starling.Css.Properties.PropertyId.FontSize) is not Starling.Css.Values.CssLength
                {
                    Unit: Starling.Css.Values.CssLengthUnit.Px,
                } fontSize)
            {
                return null;
            }

            var outline = 0d;
            if (style.GetPropertyValue("outline-style") != "none")
            {
                outline = Px(Starling.Css.Properties.PropertyId.OutlineWidth) is { } width
                    && Px(Starling.Css.Properties.PropertyId.OutlineOffset) is { } offset
                    ? Math.Max(0, width + offset)
                    : double.NaN;
            }

            return double.IsNaN(outline) ? null : RepaintReach + fontSize.Value + outline;

            double? Px(Starling.Css.Properties.PropertyId id)
                => style.Get(id) is Starling.Css.Values.CssLength { Unit: Starling.Css.Values.CssLengthUnit.Px } length ? length.Value : null;
        }
    }

    // rect, in viewport coordinates, widened by how far the filters of box, in before or styleOf,
    // and of its ancestors in styleOf paint past what they filter.
    private static Starling.Layout.Rect WithFilterReach(BoxGeometry geometry, Starling.Layout.Box.Box box, Starling.Layout.Rect rect,
        Func<Starling.Layout.Box.Box, Starling.Css.Cascade.ComputedStyle?> styleOf, Starling.Css.Cascade.ComputedStyle before)
    {
        for (var current = box; current is not null; current = current.Parent)
        {
            var reach = current.Style is null ? 0 : Paint.DisplayList.DisplayListBuilder.FilterReach(styleOf(current) ?? current.Style);
            if (ReferenceEquals(current, box))
            {
                reach = Math.Max(reach, Paint.DisplayList.DisplayListBuilder.FilterReach(before));
            }

            if (reach > 0)
            {
                // The halo in viewport units: the span of a reach-sized square through the box's transforms.
                var span = geometry.ToViewport(current, new Starling.Layout.Rect(0, 0, reach, reach));
                var grow = Math.Max(span.Width, span.Height);
                rect = new Starling.Layout.Rect(rect.X - grow, rect.Y - grow, rect.Width + (2 * grow), rect.Height + (2 * grow));
            }
        }

        return rect;
    }

    private static Starling.Layout.Rect WholeBox(Starling.Layout.Box.Box box)
        => new(-RepaintReach, -RepaintReach, box.Frame.Width + (2 * RepaintReach), box.Frame.Height + (2 * RepaintReach));

    // The full-width bands, in the control's border-box space, of the lines the old and the new
    // selection cover: the highlight and the caret change only there. Overlapping bands merge.
    private static Starling.Layout.Rect[] SelectionLines(LaidOutPage page, Starling.Layout.Box.Box box,
        ControlSelection before, ControlSelection after)
    {
        // Glyphs and their shadows reach past the line box: by up to a font size, as paint culls them.
        var run = box.TextControl?.Text.Style;
        if (TextControlGeometry.Find(box, after.Element, page.ScrollState) is not { } geometry
            || run?.Get(Starling.Css.Properties.PropertyId.FontSize) is not Starling.Css.Values.CssLength { Unit: Starling.Css.Values.CssLengthUnit.Px } fontSize
            || run.Get(Starling.Css.Properties.PropertyId.TextShadow) is Starling.Css.Values.CssTextShadow { Layers.Count: > 0 })
        {
            return [WholeBox(box)];
        }

        var reach = RepaintReach + fontSize.Value;

        var old = Band(before.Start, before.End);
        var now = Band(after.Start, after.End);
        return old.Top <= now.Bottom && now.Top <= old.Bottom
            ? [Rect(Math.Min(old.Top, now.Top), Math.Max(old.Bottom, now.Bottom))]
            : [Rect(old.Top, old.Bottom), Rect(now.Top, now.Bottom)];

        (double Top, double Bottom) Band(int start, int end)
        {
            var top = double.PositiveInfinity;
            var bottom = double.NegativeInfinity;
            foreach (var offset in (ReadOnlySpan<int>)[start, end])
            {
                foreach (var affinity in (ReadOnlySpan<CaretAffinity>)[CaretAffinity.Upstream, CaretAffinity.Downstream])
                {
                    var caret = geometry.CaretInBorderBox(offset, affinity, 1);
                    top = Math.Min(top, caret.Y);
                    bottom = Math.Max(bottom, caret.Y + caret.Height);
                }
            }

            return (top - reach, bottom + reach);
        }

        Starling.Layout.Rect Rect(double top, double bottom)
        {
            var whole = WholeBox(box);
            top = Math.Max(top, whole.Y);
            bottom = Math.Min(bottom, whole.Y + whole.Height);
            return new Starling.Layout.Rect(whole.X, top, whole.Width, Math.Max(0, bottom - top));
        }
    }

    // The pixels of the last frame, with what it painted from. The frame owns no shared buffer:
    // callers may change the bitmap a render returns.
    private sealed record RetainedFrame(FrameInputs Inputs, Starling.Layout.Box.BlockBox Root, int DisplayListVersion,
        double TextScrollX)
    {
        public required int Width { get; init; }

        public required int Height { get; init; }

        public required byte[] Pixels { get; init; }

        /// <summary>The page rect the frame painted a select picker over, or null.</summary>
        public required Starling.Layout.Rect? PickerBounds { get; init; }
    }

    // The page rect of every pixel each element in changing painted, by its subtree, in the last
    // animation frame; the next frame repaints these and the rects it paints now.
    private Dictionary<Element, Starling.Layout.Rect> _animatedInk = [];
    private Dictionary<Element, Starling.Layout.Rect> _nextAnimatedInk = [];
    private readonly Stack<Starling.Layout.Box.Box> _inkPending = new();

    // The page rect covering every pixel that changed since the retained frame, when that frame was
    // the last animation frame and only the animation clock moved: the old and new ink of each
    // element in changing. Null when the same elements did not change in both frames, or when a
    // shadow, or a filter inside a subtree, paints past what the subtree bounds hold.
    // Records this frame's ink for the next.
    private Starling.Layout.Rect? AnimationDamage(LaidOutPage page, FrameInputs inputs, IReadOnlySet<Element>? changing)
    {
        var previous = _animatedInk;
        var next = _nextAnimatedInk;
        next.Clear();
        var complete = changing is not null && page.LayoutSessionIfAny is { } session;
        if (complete)
        {
            var geometry = new BoxGeometry(page.ScrollState, page.FrameStyleLookup);
            var root = page.ScrollState.Root;
            foreach (var element in changing!)
            {
                if (page.LayoutSessionIfAny!.BoxOf(element) is not { } box || !IsIn(page.Root, box)
                    || SubtreeInk(geometry, box, page.FrameStyleLookup(box) ?? box.Style!, page.FrameStyleLookup, _inkPending) is not { } ink)
                {
                    complete = false;
                    break;
                }

                next[element] = new Starling.Layout.Rect(ink.X + root.OffsetX, ink.Y + root.OffsetY, ink.Width, ink.Height);
            }
        }

        (_animatedInk, _nextAnimatedInk) = (next, previous);
        if (!complete)
        {
            next.Clear();
            return null;
        }

        if (_retainedFrame is not { } retained || !ReferenceEquals(retained.Root, page.Root)
            || retained.DisplayListVersion != page.DisplayListVersion
            || retained.Inputs != (inputs with { Layout = inputs.Layout with { AnimationTimeMs = retained.Inputs.Layout.AnimationTimeMs } })
            || previous.Count != next.Count)
        {
            return null;
        }

        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        foreach (var (element, now) in next)
        {
            if (!previous.TryGetValue(element, out var before))
            {
                return null;
            }

            left = Math.Min(left, Math.Min(before.X, now.X));
            top = Math.Min(top, Math.Min(before.Y, now.Y));
            right = Math.Max(right, Math.Max(before.X + before.Width, now.X + now.Width));
            bottom = Math.Max(bottom, Math.Max(before.Y + before.Height, now.Y + now.Height));
        }

        if (left > right)
        {
            return new Starling.Layout.Rect(0, 0, 0, 0);
        }

        // Past half the viewport, one full paint costs less than the region's.
        var area = (right - left) * (bottom - top);
        return area * 2 >= page.Viewport.Width * page.Viewport.Height
            ? null
            : new Starling.Layout.Rect(left, top, right - left, bottom - top);
    }

    private static bool InkBounded(Starling.Css.Properties.PropertyId property)
        => Paint.DisplayList.DisplayListBuilder.IsPatchable(property)
            || (Starling.Css.Properties.PropertyRegistry.ChangeOf(property) == Starling.Css.Properties.PropertyChange.Paint
                && property is Starling.Css.Properties.PropertyId.ClipPath or Starling.Css.Properties.PropertyId.MaskImage
                    or Starling.Css.Properties.PropertyId.MaskPosition or Starling.Css.Properties.PropertyId.MaskSize
                    or Starling.Css.Properties.PropertyId.MaskRepeat or Starling.Css.Properties.PropertyId.MaskOrigin
                    or Starling.Css.Properties.PropertyId.MaskClip or Starling.Css.Properties.PropertyId.MaskMode
                    or Starling.Css.Properties.PropertyId.MaskComposite);

    private Paint.DisplayList.EditingPaint? ResolveEditingPaint(LaidOutPage page)
    {
        var focused = page.Document.FocusedElement;
        var previousScroll = _controlScroll is { } kept && ReferenceEquals(kept.Control, focused) ? kept.ScrollX : 0;
        var editing = EditingPaintResolver.Resolve(page.Root, page.Document, page.Style, page.ScrollState, CaretPhase(page) == true,
            previousScroll, CaretGeometry.BoxLookup.Of(page));
        _controlScroll = focused is not null && editing?.ControlScroll is { } scroll ? (focused, scroll.ScrollX) : null;
        return editing;
    }

    /// <summary>The focused text control's value scroll for hit testing, or 0.</summary>
    private double ControlScrollX(Element control)
        => _controlScroll is { } kept && ReferenceEquals(kept.Control, control) ? kept.ScrollX : 0;

    /// <summary>Whether the caret blink shows the caret now, or null when no caret can show. The
    /// blink restarts with the caret shown whenever the selection or the document changes.</summary>
    private bool? CaretPhase(LaidOutPage page)
    {
        var document = page.Document;
        var selection = EditingSelection.Of(document);
        if (!selection.Collapsed || document.Editor.IsComposing || !HtmlFocus.HasFocus(document)
            || (EditingHost.ForInput(document) is null && selection.Control is null))
        {
            _caretBlink = null;
            return null;
        }

        var domVersion = document.LayoutInvalidationVersion;
        if (_caretBlink is not { } blink || blink.Selection != selection || blink.DomVersion != domVersion)
        {
            _caretBlink = blink = (selection, domVersion, _frameTimeMs);
        }

        return (_frameTimeMs - blink.StartMs) / CaretBlinkMs % 2 == 0;
    }

    private FramePixelSize FrameSize()
    {
        var (width, height) = Painter.CpuViewportPixelSize(
            _options.Viewport.Width, _options.Viewport.Height, (float)_options.DeviceScaleFactor);
        return new FramePixelSize(width, height);
    }

    private FrameInputs? CurrentFrameInputs()
        => _page is { } page
            ? new FrameInputs(CurrentLayoutInputs(page), page.ScrollState.OffsetVersion, _options.DeviceScaleFactor,
                CanvasElements.ContentVersion(page.Document), FrameSurfaces.ContentVersion(page.Document))
            {
                ScrollGeometryVersion = page.ScrollState.GeometryVersion,
                Editing = new EditingInputs(EditingSelection.Of(page.Document), page.Document.Editor.CompositionRange is { } composition
                    ? (composition.StartOffset, composition.EndOffset) : null, CaretPhase(page), HtmlFocus.HasFocus(page.Document)),
                Picker = HtmlSelectPicker.Of(page.Document),
            }
            : null;

    private LayoutInputs CurrentLayoutInputs(LaidOutPage page)
        => new()
        {
            Document = page.Document,
            DomVersion = page.Document.LayoutInvalidationVersion,
            Focused = page.Document.FocusedElement,
            Active = _input.ActiveElement,
            Hovered = _hoverStyleTarget,
            Viewport = _options.Viewport,
            FontVersion = page.WebFonts.Version,
            ImageVersion = page.Images.Version,
            AnimationTimeMs = _engine.HasActiveAnimations(page) ? _frameTimeMs : null,
            ScriptAnimationVersion = page.Style.AnimationEngine.ScriptChangeVersion,
        };

    // paramName names the caller's argument that set the rejected value.
    private static void ValidateFrame(ViewportSize viewport, double scale, string paramName)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName);
        }

        var deviceScale = (float)scale;
        if (!float.IsFinite(deviceScale) || deviceScale <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, scale, "The device scale must be finite and positive.");
        }

        var width = Math.Ceiling(viewport.Width * (double)deviceScale);
        var height = Math.Ceiling(viewport.Height * (double)deviceScale);
        if (width * height * 4 > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(paramName, scale,
                $"A {viewport.Width}x{viewport.Height} viewport at this scale exceeds the largest frame buffer.");
        }
    }

    // A canvas drawing changes pixels without changing layout.
    private readonly record struct FrameInputs(LayoutInputs Layout, int ScrollVersion, double DeviceScale, int CanvasVersion, int FrameVersion)
    {
        // Scrollbars follow the scroll ranges, which can change without an offset or layout change.
        public required int ScrollGeometryVersion { get; init; }

        public required EditingInputs Editing { get; init; }

        public required SelectPicker Picker { get; init; }
    }

    // The caret phase is null without a caret, so time alone invalidates a frame only while a caret shows.
    private readonly record struct EditingInputs(EditingSelection Selection, (int Start, int End)? Composition, bool? CaretShown,
        bool HasFocus);

    /// <summary>The document selection and, while a text control has focus, the control's own selection
    /// with the visual line its caret is on.</summary>
    private readonly record struct EditingSelection(SelectionInputs Document, ControlSelection? Control)
    {
        public bool Collapsed => Control is { } control ? control.Start == control.End : Document.Collapsed;

        public static EditingSelection Of(Document document)
            => new(SelectionInputs.Of(document.Selection),
                document.FocusedElement is { } focused && HtmlFormControls.IsTextControl(focused)
                    ? new ControlSelection(focused, focused.SelectionStart, focused.SelectionEnd, HtmlFormControls.SelectionAffinity(focused))
                    : null);
    }

    // A focused text control's own selection.
    private readonly record struct ControlSelection(Element Element, int Start, int End, CaretAffinity Affinity);

    // Live range edits move the selection without a selection method, so the boundaries are compared too.
    private readonly record struct SelectionInputs(int Version, Node? Start, int StartOffset, Node? End, int EndOffset)
    {
        public bool Collapsed => ReferenceEquals(Start, End) && StartOffset == EndOffset;

        public static SelectionInputs Of(DomSelection selection)
        {
            if (selection.RangeCount == 0)
            {
                return new SelectionInputs(selection.Version, null, 0, null, 0);
            }

            var range = selection.GetRangeAt(0);
            return new SelectionInputs(selection.Version, range.StartContainer, range.StartOffset, range.EndContainer, range.EndOffset);
        }
    }

    private readonly record struct LayoutInputs
    {
        public required Document Document { get; init; }

        public required int DomVersion { get; init; }

        public required Element? Focused { get; init; }

        public required Element? Active { get; init; }

        public required Element? Hovered { get; init; }

        public required ViewportSize Viewport { get; init; }

        public required int FontVersion { get; init; }

        public required int ImageVersion { get; init; }

        // Null when nothing animates, so a frame painted mid-animation stays stale until one at rest is painted.
        public required long? AnimationTimeMs { get; init; }

        public required int ScriptAnimationVersion { get; init; }
    }
}

/// <summary>Frame size in device pixels: the viewport's CSS size times the device scale, rounded up.</summary>
public readonly record struct FramePixelSize(int Width, int Height);
