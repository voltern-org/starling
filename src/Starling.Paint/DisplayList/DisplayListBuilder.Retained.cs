// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Tree;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    // The paint order this build replays and records, or null for a build that keeps none.
    private RetainedPaintOrder? _retained;

    // The cull rect of a build that keeps a paint order.
    private Rect _retainedCull;

    // True when this build collects every context and records it, false when it replays recorded ones.
    private bool _recording;

    /// <summary>
    /// Builds a list of the page in <paramref name="viewport"/> at the boxes' own
    /// styles. With <paramref name="cull"/> null it paints the whole viewport and
    /// records the paint steps of every stacking context in <paramref name="order"/>,
    /// which it first clears. Otherwise it paints what <paramref name="cull"/>
    /// touches: each context <paramref name="order"/> holds replays its steps, and
    /// leaves out, without visiting its box, own content whose recorded bounds miss
    /// the cull rect.
    /// </summary>
    internal DisplayList BuildRetained(RetainedPaintOrder order, BlockBox root, Rect? cull, Rect viewport, IImageResolver? images,
        Func<Element, (double X, double Y)>? scrollOffsets, Func<Element, (double X, double Y)>? stickyShifts)
    {
        _recording = cull is null;
        if (_recording)
        {
            order.Clear();
        }

        var area = cull ?? viewport;
        _retained = order;
        _retainedCull = new Rect(area.X - OverdrawMargin, area.Y - OverdrawMargin, area.Width + (2 * OverdrawMargin), area.Height + (2 * OverdrawMargin));
        try
        {
            return Build(root, area, styleOverride: null, images, scrollOffsets, viewport, stickyShifts);
        }
        finally
        {
            _retained = null;
        }
    }

    // The order to replay or record the steps of a context with content state content, or null when this build keeps
    // none for it. A 3D context, a patching build, an editing build and a subtree painted without a cull keep none.
    private RetainedPaintOrder? RetainedFor(PaintState content)
        => _threeD is null && _patches is null && Editing is null && content.Cull is not null ? _retained : null;

    // Paints the recorded steps of a stacking context, as PaintStackingContextChildren paints collected steps.
    private void ReplayStackingContextChildren(RetainedPaintOrder.Context context, DisplayList list, ClipFrame? openClips,
        Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        var cull = _retainedCull;
        var open = openClips;
        foreach (var step in context.Steps)
        {
            _abort.ThrowIfCancellationRequested();
            if (step.Escapes)
            {
                _escapedOpenClips = true;
            }

            // Own content that asked to paint nothing in the build's cull rect paints nothing in its own.
            if (step.Kind is PaintStepKind.OwnContent && !step.Dirty && !step.Unbounded
                && (step.Bounds is not { } bounds || !Intersects(bounds, cull)))
            {
                continue;
            }

            // The recorded cull rect is this build's cull, which lies inside the recording build's, clipped
            // by the step's clips.
            var state = step.State with { Cull = step.State.Cull is { } recorded ? IntersectRect(recorded, cull) : cull };
            var mark = list.Items.Count;
            var openBefore = open;
            bool painted;
            if (step.Kind is PaintStepKind.StackingContext)
            {
                painted = Visit(step.Box, list, state.OriginX, state.OriginY, state.Current, state.Cull, state.Clips, ref open, styleOverride, images);
            }
            else if (!step.Dirty && !step.Unbounded && step.Bounds is { } inked && !Intersects(inked, state.Cull!.Value))
            {
                continue;
            }
            else
            {
                // A restyled step keeps painting until a whole-viewport build measures it again, since
                // content this build culls inside a group never reaches the step's bounds.
                open = SwitchClips(list, open, state.Clips);
                var start = list.Items.Count;
                PaintOwnContent(step.Kind, step.Box, list, state, styleOverride, images);
                painted = list.Items.Count > start;
            }

            if (!painted)
            {
                list.TruncateTo(mark);
                open = openBefore;
            }
        }

        SwitchClips(list, open, openClips);
    }

    // Paints a step's own content and records the bounds of everything it paints at any cull.
    private void PaintRecordedOwnContent(RetainedPaintOrder.Step step, DisplayList list, PaintState state,
        Func<Box, ComputedStyle?>? styleOverride, IImageResolver? images)
    {
        var start = list.Items.Count;
        var outer = list.Ink;
        var ink = new StepInk();
        list.Ink = ink;
        try
        {
            PaintOwnContent(step.Kind, step.Box, list, state, styleOverride, images);
        }
        finally
        {
            list.Ink = outer;
        }

        // An item added without a cull test paints whatever the cull, so the step always paints. Brackets paint nothing alone.
        var unculled = 0;
        for (var i = start; i < list.Items.Count; i++)
        {
            if (!IsBracket(list.Items[i]))
            {
                unculled++;
            }
        }

        step.Inked(ink.Bounds, unculled > ink.Emitted);
    }

    private static bool IsBracket(DisplayItem item) => item is PushClip or PopClip or PushTransform or PopTransform or PushBlendGroup
        or PopBlendGroup or PushFilter or PopFilter or PushMask or PopMask or PushClipPath or PopClipPath or PushPlane or PopPlane;

    /// <summary>The page bounds of what one step asked to paint, culled or not.</summary>
    internal sealed class StepInk
    {
        public Rect? Bounds { get; private set; }

        /// <summary>The items that passed their cull test.</summary>
        public int Emitted { get; private set; }

        public void Include(Rect bounds)
            => Bounds = Bounds is { } union
                ? Union(union, bounds)
                : bounds;

        public void CountEmitted() => Emitted++;

        private static Rect Union(Rect a, Rect b)
        {
            var left = Math.Min(a.X, b.X);
            var top = Math.Min(a.Y, b.Y);
            return new Rect(left, top, Math.Max(a.Right, b.Right) - left, Math.Max(a.Bottom, b.Bottom) - top);
        }
    }

    /// <summary>
    /// The paint steps of each stacking context of a laid-out tree, kept between
    /// builds of the same boxes so that a build replays them instead of collecting
    /// them again. A step whose box takes a new style is painted again from it.
    /// </summary>
    internal sealed class RetainedPaintOrder
    {
        private readonly Dictionary<Box, Context> _contexts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Box, List<Step>> _ownSteps = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Element, List<Box>> _elementBoxes = new(ReferenceEqualityComparer.Instance);
        private readonly Stack<Box> _pending = new();

        public bool IsEmpty => _contexts.Count == 0;

        public bool TryGet(Box box, PaintState content, ClipFrame? openClips, out Context context)
        {
            if (_contexts.TryGetValue(box, out context!) && ReferenceEquals(context.OpenClips, openClips)
                && context.Content.OriginX == content.OriginX && context.Content.OriginY == content.OriginY
                && context.Content.Current == content.Current && SameClip(context.Content.Clips, content.Clips))
            {
                return true;
            }

            context = null!;
            return false;
        }

        private static bool SameClip(ClipFrame? kept, ClipFrame? now)
            => ReferenceEquals(kept, now)
               || (kept is not null && now is not null && ReferenceEquals(kept.Box, now.Box) && ReferenceEquals(kept.Parent, now.Parent)
                   && kept.Bounds == now.Bounds && kept.Radii == now.Radii && kept.ScrollX == now.ScrollX && kept.ScrollY == now.ScrollY);

        public void Record(Box box, Context context)
        {
            _contexts[box] = context;
            Index(box);
            foreach (var step in context.Steps)
            {
                if (step.Kind is not PaintStepKind.OwnContent)
                {
                    continue;
                }

                if (!_ownSteps.TryGetValue(step.Box, out var steps))
                {
                    steps = [];
                    _ownSteps.Add(step.Box, steps);
                    Index(step.Box);
                }

                steps.Add(step);
            }
        }

        private void Index(Box box)
        {
            if (box.Element is not { } element)
            {
                return;
            }

            if (!_elementBoxes.TryGetValue(element, out var boxes))
            {
                boxes = [];
                _elementBoxes.Add(element, boxes);
            }

            if (!boxes.Contains(box))
            {
                boxes.Add(box);
            }
        }

        /// <summary>Paints again, at the next build, every step of <paramref name="box"/>,
        /// of the other boxes of its element, and of their descendants.</summary>
        public void Restyled(Box box)
        {
            _pending.Clear();
            _pending.Push(box);
            if (box.Element is { } element && _elementBoxes.TryGetValue(element, out var boxes))
            {
                foreach (var other in boxes)
                {
                    _pending.Push(other);
                }
            }

            while (_pending.TryPop(out var current))
            {
                if (_ownSteps.TryGetValue(current, out var steps))
                {
                    foreach (var step in steps)
                    {
                        step.Restyled();
                    }
                }

                foreach (var child in current.Children)
                {
                    _pending.Push(child);
                }
            }
        }

        public void Clear()
        {
            _contexts.Clear();
            _ownSteps.Clear();
            _elementBoxes.Clear();
        }

        /// <summary>The steps of one stacking context, with the content state and open clips they were collected from.</summary>
        internal sealed class Context(PaintState content, ClipFrame? openClips, Step[] steps)
        {
            public PaintState Content { get; } = content;

            public ClipFrame? OpenClips { get; } = openClips;

            public Step[] Steps { get; } = steps;
        }

        /// <summary>One paint step, in the state it paints in after its escapes.
        /// <see cref="Escapes"/> is true when it escapes clips opened outside its context.</summary>
        internal sealed class Step(PaintStepKind kind, Box box, PaintState state, bool escapes)
        {
            public PaintStepKind Kind { get; } = kind;

            public Box Box { get; } = box;

            public PaintState State { get; } = state;

            public bool Escapes { get; } = escapes;

            /// <summary>For own content, the page bounds of everything it asked to paint, culled or not, or null for nothing.</summary>
            public Rect? Bounds { get; private set; }

            /// <summary>True when own content paints an item without a cull test.</summary>
            public bool Unbounded { get; private set; }

            /// <summary>True when the box took a style the bounds were not measured with.</summary>
            public bool Dirty { get; private set; }

            public void Inked(Rect? bounds, bool unbounded)
            {
                Bounds = bounds;
                Unbounded = unbounded;
                Dirty = false;
            }

            public void Restyled() => Dirty = true;
        }
    }
}
