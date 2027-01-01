// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;

namespace Starling.Layout.Compositor;

/// <summary>What a <see cref="PaintStep{TState}"/> paints.</summary>
public enum PaintStepKind
{
    Unknown = 0,

    /// <summary>The box's own background, borders, text or replaced content, without its children.</summary>
    OwnContent,

    /// <summary>A stacking context: the box and all its descendants, painted as one unit.</summary>
    StackingContext,

    /// <summary>A table's collapsed borders after the block backgrounds in its grid.</summary>
    CollapsedTableBorders,

    /// <summary>A scroll container's scrollbars, after the last step of its descendants that do not
    /// escape its clip. The state is the one the scroll container's own step receives.</summary>
    OverflowControls,
}

/// <summary>One step of a stacking context's paint order. <c>State</c> is the
/// caller's state for the parent's content box, as the box receives it.</summary>
public readonly record struct PaintStep<TState>(PaintStepKind Kind, Box.Box Box, TState State);

/// <summary>
/// The paint order of the descendants of one stacking context, from CSS 2.2
/// Appendix E and CSS Positioned Layout 3 §9. The painter emits the steps in
/// order; the hit tester walks them backwards, so the topmost painted box wins.
/// </summary>
public static class StackingOrder
{
    private static readonly PropertyId[] s_contextProperties =
    [
        PropertyId.ZIndex, PropertyId.Order, PropertyId.Opacity, PropertyId.Transform, PropertyId.Translate, PropertyId.Rotate, PropertyId.Scale,
        PropertyId.TransformOrigin, PropertyId.TransformStyle, PropertyId.Perspective, PropertyId.PerspectiveOrigin,
        PropertyId.BackfaceVisibility, PropertyId.Filter, PropertyId.BackdropFilter, PropertyId.MixBlendMode, PropertyId.Isolation,
        PropertyId.Clip, PropertyId.ClipPath, PropertyId.MaskImage, PropertyId.MaskPosition, PropertyId.MaskSize, PropertyId.MaskRepeat,
        PropertyId.MaskOrigin, PropertyId.MaskClip, PropertyId.MaskMode, PropertyId.MaskComposite, PropertyId.WillChange,
        PropertyId.Contain, PropertyId.ContentVisibility,
    ];

    /// <summary>
    /// True when <paramref name="after"/> differs from <paramref name="before"/> in a property that
    /// decides whether a box forms a stacking context, where the context sits in paint order, or how
    /// it maps and clips what it paints, so the paint steps collected under the old style no longer hold.
    /// </summary>
    public static bool ChangesContexts(ComputedStyle before, ComputedStyle after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        foreach (var property in s_contextProperties)
        {
            if (!before.SameValue(property, after))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Appends to <paramref name="sink"/> the paint steps of the descendants of
    /// <paramref name="context"/>, which the caller paints first (its own
    /// background and borders). Nested stacking contexts are single
    /// <see cref="PaintStepKind.StackingContext"/> steps; the caller collects
    /// their contents when it paints them. <paramref name="childState"/> is the
    /// state for <paramref name="context"/>'s content box;
    /// <paramref name="enterChildren"/> maps a box and the state it receives
    /// to the state for its content box. Each scroll container among the
    /// descendants that is not itself a stacking context gets an
    /// <see cref="PaintStepKind.OverflowControls"/> step; the caller paints a
    /// stacking context's own scrollbars after its children.
    /// </summary>
    public static void Collect<TState>(
        Box.Box context,
        TState childState,
        Func<Box.Box, ComputedStyle?> styleOf,
        Func<Box.Box, TState, TState> enterChildren,
        List<PaintStep<TState>> sink)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(styleOf);
        ArgumentNullException.ThrowIfNull(enterChildren);
        ArgumentNullException.ThrowIfNull(sink);

        if (context.SkipsContents(styleOf(context)))
        {
            return;
        }

        HashSet<Element>? skipped = null;
        foreach (var child in context.Children)
        {
            if (child.InTopLayer)
            {
                skipped = new(ReferenceEqualityComparer.Instance);
                CollectSkippedElements(context, styleOf, skipped);
                break;
            }
        }

        var collector = new Collector<TState>(styleOf, enterChildren, skipped);
        var flow = new Layer<TState>();
        collector.PlaceChildren(context, childState, flow);
        var start = sink.Count;

        // Steps 3 and 9: z-index ascending, tree order among equal values.
        collector.Negative.Sort(CompareZThenTree);
        foreach (var (_, order, step) in collector.Negative)
        {
            sink.Add(step);
            Mark(TagAt(collector.Tags?.Z, order), sink.Count - 1);
        }

        // Steps 4 to 7: in-flow blocks, floats, inline content.
        flow.Flatten(sink);

        // Step 8: positioned boxes and stacking contexts with z-index auto or 0.
        for (var i = 0; i < collector.LevelZero.Count; i++)
        {
            collector.LevelZero[i].Flatten(sink, TagAt(collector.Tags?.LevelZero, i));
        }

        collector.Positive.Sort(CompareZThenTree);
        foreach (var (_, order, step) in collector.Positive)
        {
            sink.Add(step);
            Mark(TagAt(collector.Tags?.Z, order), sink.Count - 1);
        }

        // CSS Position 4: the top layer paints last, in its own order.
        for (var i = 0; i < collector.TopLayer.Count; i++)
        {
            sink.Add(collector.TopLayer[i]);
            Mark(TagAt(collector.Tags?.TopLayer, i), sink.Count - 1);
        }

        if (collector.Scrollers is { } scrollers)
        {
            InsertOverflowControls(sink, start, scrollers);
        }
    }

    // A step at index in the sink belongs to scroller and to every scroller around it.
    private static void Mark<TState>(Scroller<TState>? scroller, int index)
    {
        for (; scroller is not null; scroller = scroller.Parent)
        {
            scroller.Last = index;
        }
    }

    // Records that the item at index of a list belongs to scroller. The tags list
    // exists only once a list holds an item inside a scroller, and items past its
    // end belong to none.
    private static void Tag<TState>(ref List<Scroller<TState>?>? tags, int index, Scroller<TState> scroller)
    {
        tags ??= [];
        while (tags.Count < index)
        {
            tags.Add(null);
        }

        tags.Add(scroller);
    }

    private static Scroller<TState>? TagAt<TState>(List<Scroller<TState>?>? tags, int index)
        => tags is not null && index < tags.Count ? tags[index] : null;

    /// <summary>
    /// Inserts one <see cref="PaintStepKind.OverflowControls"/> step for each of
    /// <paramref name="all"/> after the last step from <paramref name="start"/>
    /// on that belongs to it, an inner scroller's before its outer one's.
    /// </summary>
    private static void InsertOverflowControls<TState>(List<PaintStep<TState>> sink, int start, List<Scroller<TState>> all)
    {
        var inserted = 0;
        foreach (var scroller in all)
        {
            if (scroller.Last >= start)
            {
                inserted++;
            }
        }

        all.Sort(static (a, b) => a.Last != b.Last ? a.Last.CompareTo(b.Last) : b.Depth.CompareTo(a.Depth));
        var read = sink.Count - 1;
        CollectionsMarshal.SetCount(sink, sink.Count + inserted);
        var write = sink.Count - 1;
        var next = all.Count - 1;
        for (; read >= start && write > read; read--)
        {
            while (next >= 0 && all[next].Last == read)
            {
                var scroller = all[next--];
                sink[write--] = new PaintStep<TState>(PaintStepKind.OverflowControls, scroller.Box, scroller.State);
            }

            sink[write--] = sink[read];
        }
    }

    /// <summary>
    /// Whether <paramref name="box"/> establishes a stacking context (CSS
    /// Positioned Layout 3 §9). <paramref name="zIndex"/> is the box's used
    /// z-index, or null when z-index is auto or does not apply.
    /// </summary>
    public static bool IsStackingContext(Box.Box box, ComputedStyle style, int? zIndex)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(style);

        // Build-time hints cover the root, positioned boxes with a z-index,
        // fixed, sticky, opacity, transform, will-change, filter, isolation
        // and backdrop-filter. A hover re-cascade passes a different style.
        var hints = ReferenceEquals(style, box.Style) ? box.Hints : StackingContextResolver.Resolve(box, style);
        if (hints != LayerHint.None || zIndex is not null
            || (BoxTransform.HidesBackface(style) && BoxTransform.ThreeDContextParent(box, TransformInputs.LayoutStyles) is not null))
        {
            return true;
        }

        // Compositing 1 §3.2, CSS Containment 2 §3.2 and §3.3, CSS Masking 1 §5 and §6.
        return style.Get(PropertyId.MixBlendMode) is CssKeyword { Name: var blend } && !blend.Equals("normal", StringComparison.OrdinalIgnoreCase)
            || box.HasLayoutOrPaintContainment(style)
            || style.Get(PropertyId.MaskImage) is { } mask && mask is not CssKeyword { Name: "none" }
            || style.Get(PropertyId.ClipPath) is CssClipPath { IsNone: false };
    }

    private static int CompareZThenTree<TState>((int Z, int Order, PaintStep<TState> Step) a, (int Z, int Order, PaintStep<TState> Step) b)
        => a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.Order.CompareTo(b.Order);

    private static void CollectSkippedElements(Box.Box box, Func<Box.Box, ComputedStyle?> styleOf, HashSet<Element> skipped)
    {
        if (box.Element is { } element && box.SkipsContents(styleOf(box)))
        {
            skipped.Add(element);
        }

        foreach (var child in box.Children)
        {
            CollectSkippedElements(child, styleOf, skipped);
        }
    }

    // CSS Containment 2 §4: descendants in skipped contents are not rendered,
    // including boxes promoted to the top layer as children of the root.
    private static bool HasSkippedAncestor(Box.Box box, HashSet<Element>? skipped)
    {
        if (skipped is null || box.Element is not { } element)
        {
            return false;
        }

        for (var ancestor = FlatTree.InheritanceParent(element); ancestor is not null; ancestor = FlatTree.InheritanceParent(ancestor))
        {
            if (skipped.Contains(ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Collector<TState>(
        Func<Box.Box, ComputedStyle?> styleOf,
        Func<Box.Box, TState, TState> enterChildren,
        HashSet<Element>? skipped)
    {
        public List<(int Z, int Order, PaintStep<TState> Step)> Negative { get; } = [];

        public List<Entry<TState>> LevelZero { get; } = [];

        public List<(int Z, int Order, PaintStep<TState> Step)> Positive { get; } = [];

        public List<PaintStep<TState>> TopLayer { get; } = [];

        /// <summary>The scroll containers placed so far, or null when there are none.</summary>
        public List<Scroller<TState>>? Scrollers { get; private set; }

        /// <summary>The scrollers of the steps in this context's own lists, or null while no step belongs to one.</summary>
        public ContextTags<TState>? Tags { get; private set; }

        // The innermost scroll container that the descendants of the box being placed do not escape.
        private Scroller<TState>? _scroller;

        public void PlaceChildren(Box.Box parent, TState childState, Layer<TState> layer)
        {
            // An anonymous block's children are not flex or grid items.
            var itemsStack = parent.Kind is not BoxKind.AnonymousBlock
                && Tree.BoxTreeBuilder.EstablishesFlexOrGridItems(styleOf(parent));
            var children = itemsStack ? BoxOrder.OrderModified(parent.Children, styleOf) : parent.Children;
            foreach (var child in children)
            {
                Place(child, childState, layer, itemsStack);
            }

            if (parent.TableBorders is { Length: > 0 })
            {
                layer.AddBlock(new PaintStep<TState>(PaintStepKind.CollapsedTableBorders, parent, childState), _scroller);
            }
        }

        private void Place(Box.Box box, TState state, Layer<TState> layer, bool isItem)
        {
            if (box.HiddenByAnchor || box.VisuallySuppressed || (box.InTopLayer && HasSkippedAncestor(box, skipped)))
            {
                // Suppression includes independently stacked descendants.
                return;
            }
            var step = new PaintStep<TState>(PaintStepKind.OwnContent, box, state);
            var enclosing = EnclosingScroller(box);
            if (box.InTopLayer)
            {
                TopLayer.Add(step with { Kind = PaintStepKind.StackingContext });
                if (enclosing is not null)
                {
                    Tag(ref (Tags ??= new()).TopLayer, TopLayer.Count - 1, enclosing);
                }

                return;
            }

            if (box.Kind is BoxKind.Text)
            {
                // Text carries its parent's style, except the ::placeholder
                // text, whose own opacity or transform makes it a context.
                var placeholderContext = box is TextBox { IsPlaceholder: true }
                    && styleOf(box) is { } placeholderStyle
                    && StackingContextResolver.Resolve(box, placeholderStyle) != LayerHint.None;
                if (placeholderContext)
                {
                    AddLevelZero(new Entry<TState>(step with { Kind = PaintStepKind.StackingContext }, Atomic: null), enclosing);
                }
                else
                {
                    layer.AddInline(new Entry<TState>(step, Atomic: null), enclosing);
                }

                return;
            }

            // An anonymous block paints no decorations; its children join this
            // layer. A ::before or ::after box has no element but has its own
            // style, so it is classified below like an element's box.
            if (box.Kind is BoxKind.AnonymousBlock || styleOf(box) is not { } style)
            {
                layer.AddBlock(step, enclosing);
                var around = _scroller;
                _scroller = enclosing;
                PlaceChildren(box, enterChildren(box, state), layer);
                _scroller = around;
                return;
            }

            var positioned = style.Get(PropertyId.Position) is CssKeyword { Name: var position }
                && !position.Equals("static", StringComparison.OrdinalIgnoreCase);

            // CSS Flexbox 1 §4.3 and CSS Grid 1 §9: z-index applies to flex and
            // grid items even when they are not positioned.
            int? zIndex = (positioned || isItem) && style.Get(PropertyId.ZIndex) is CssNumber { Value: var z } ? (int)z : null;
            if (IsStackingContext(box, style, zIndex))
            {
                var contextStep = step with { Kind = PaintStepKind.StackingContext };
                var order = Negative.Count + LevelZero.Count + Positive.Count;
                switch (zIndex ?? 0)
                {
                    case < 0:
                        Negative.Add((zIndex!.Value, order, contextStep));
                        TagZ(order, enclosing);
                        break;
                    case 0:
                        AddLevelZero(new Entry<TState>(contextStep, Atomic: null), enclosing);
                        break;
                    default:
                        Positive.Add((zIndex!.Value, order, contextStep));
                        TagZ(order, enclosing);
                        break;
                }

                return;
            }

            // The descendants of a box that escapes a scroller escape it too.
            var outer = _scroller;
            _scroller = enclosing;
            if (box.Element is not null && ShowsScrollbars(style))
            {
                var own = new Scroller<TState>(box, state, enclosing);
                (Scrollers ??= []).Add(own);
                _scroller = own;
            }

            // The box's own steps belong to the scroller it is, if any.
            PlaceInContext(box, state, layer, isItem, step, style, positioned, _scroller);
            _scroller = outer;
        }

        private void AddLevelZero(Entry<TState> entry, Scroller<TState>? scroller)
        {
            LevelZero.Add(entry);
            if (scroller is not null)
            {
                Tag(ref (Tags ??= new()).LevelZero, LevelZero.Count - 1, scroller);
            }
        }

        private void TagZ(int order, Scroller<TState>? scroller)
        {
            if (scroller is not null)
            {
                Tag(ref (Tags ??= new()).Z, order, scroller);
            }
        }

        // The innermost scroll container placed around box that box does not escape.
        private Scroller<TState>? EnclosingScroller(Box.Box box)
        {
            var scroller = _scroller;
            while (scroller is not null && (box.FixedToViewport || BoxCoordinates.Escapes(box, scroller.Box)))
            {
                scroller = scroller.Parent;
            }

            return scroller;
        }

        // Places a box that is not a stacking context, with its descendants.
        private void PlaceInContext(Box.Box box, TState state, Layer<TState> layer, bool isItem, PaintStep<TState> step,
            ComputedStyle style, bool positioned, Scroller<TState>? scroller)
        {
            // Appendix E step 8: a positioned box with z-index auto paints as
            // if it were a stacking context, but its positioned descendants and
            // nested stacking contexts join this context.
            if (positioned)
            {
                var atomic = new Layer<TState>();
                LevelZero.Add(new Entry<TState>(step, atomic));
                FillAtomic(atomic, box, state, step, scroller);
                return;
            }

            if (style.Get(PropertyId.Float) is CssKeyword { Name: var side } && !side.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                var atomic = new Layer<TState>();
                layer.AddFloat(atomic);
                FillAtomic(atomic, box, state, step, scroller);
                return;
            }

            if (box.Kind is BoxKind.Replaced)
            {
                layer.AddInline(new Entry<TState>(step, Atomic: null), scroller);
                return;
            }

            // CSS 2.2 Appendix E step 7.2.1 and CSS Flexbox 1 §5.4: inline
            // blocks and flex or grid items paint atomically with inline content.
            if (isItem || box.Kind is BoxKind.Inline && style.Get(PropertyId.Display) is CssKeyword { Name: not "inline" })
            {
                var atomic = new Layer<TState>();
                layer.Inlines.Add(new Entry<TState>(step, atomic));
                FillAtomic(atomic, box, state, step, scroller);
                return;
            }

            if (box.Kind is BoxKind.Inline)
            {
                layer.AddInline(new Entry<TState>(step, Atomic: null), scroller);
            }
            else
            {
                layer.AddBlock(step, scroller);
            }

            PlaceChildren(box, enterChildren(box, state), layer);
        }

        /// <summary>Fills the layer of a box that paints atomically. The caller
        /// adds the layer first, so the box precedes the positioned descendants
        /// that this hoists into the stacking context.</summary>
        private void FillAtomic(Layer<TState> layer, Box.Box box, TState state, PaintStep<TState> own, Scroller<TState>? scroller)
        {
            layer.AddBlock(own, scroller);
            if (box.Children.Count > 0 || box.TableBorders is { Length: > 0 })
            {
                PlaceChildren(box, enterChildren(box, state), layer);
            }
        }
    }

    // CSS Overflow 3 §3.1: hidden and clip provide no scrolling user interface.
    private static bool ShowsScrollbars(ComputedStyle style)
        => IsUserScrollable(style.Get(PropertyId.OverflowX)) || IsUserScrollable(style.Get(PropertyId.OverflowY));

    private static bool IsUserScrollable(CssValue? value)
        => value is CssKeyword { Name: var name }
           && (name.Equals("auto", StringComparison.OrdinalIgnoreCase) || name.Equals("scroll", StringComparison.OrdinalIgnoreCase));

    /// <summary>A scroll container among a context's descendants. <see cref="Last"/> is the
    /// index in the sink of the last step that belongs to it.</summary>
    private sealed class Scroller<TState>(Box.Box box, TState state, Scroller<TState>? parent)
    {
        public Box.Box Box { get; } = box;

        public TState State { get; } = state;

        public Scroller<TState>? Parent { get; } = parent;

        public int Depth { get; } = (parent?.Depth ?? 0) + 1;

        public int Last { get; set; } = -1;
    }

    /// <summary>The scroller of each item in a stacking context's own lists. An item past
    /// the end of a list belongs to none.</summary>
    private sealed class ContextTags<TState>
    {
        /// <summary>By the order of the step in <c>Negative</c> or <c>Positive</c>.</summary>
        public List<Scroller<TState>?>? Z;

        /// <summary>For the entries in <c>LevelZero</c> that are single steps.</summary>
        public List<Scroller<TState>?>? LevelZero;

        public List<Scroller<TState>?>? TopLayer;
    }

    /// <summary>The scroller of each step in a layer's blocks and single-step inline
    /// entries. An item past the end of a list belongs to none.</summary>
    private sealed class LayerTags<TState>
    {
        public List<Scroller<TState>?>? Blocks;

        public List<Scroller<TState>?>? Inlines;
    }

    /// <summary>A single step, or a box painted atomically with its own layers.</summary>
    private readonly record struct Entry<TState>(PaintStep<TState> Step, Layer<TState>? Atomic)
    {
        // scroller is the scroller of Step when the entry is a single step.
        public void Flatten(List<PaintStep<TState>> sink, Scroller<TState>? scroller)
        {
            if (Atomic is null)
            {
                sink.Add(Step);
                Mark(scroller, sink.Count - 1);
            }
            else
            {
                Atomic.Flatten(sink);
            }
        }
    }

    /// <summary>The in-flow layers of a stacking context or of an atomically painted box.</summary>
    private sealed class Layer<TState>
    {
        public List<PaintStep<TState>> Blocks { get; } = [];

        // Null until the layer holds a float: most layers hold none.
        private List<Layer<TState>>? _floats;

        public List<Entry<TState>> Inlines { get; } = [];

        // Null while no step in the layer belongs to a scroller.
        private LayerTags<TState>? _tags;

        public void AddBlock(PaintStep<TState> step, Scroller<TState>? scroller)
        {
            Blocks.Add(step);
            if (scroller is not null)
            {
                Tag(ref (_tags ??= new()).Blocks, Blocks.Count - 1, scroller);
            }
        }

        public void AddFloat(Layer<TState> layer) => (_floats ??= []).Add(layer);

        public void AddInline(Entry<TState> entry, Scroller<TState>? scroller)
        {
            Inlines.Add(entry);
            if (scroller is not null)
            {
                Tag(ref (_tags ??= new()).Inlines, Inlines.Count - 1, scroller);
            }
        }

        public void Flatten(List<PaintStep<TState>> sink)
        {
            if (_tags?.Blocks is not { } blockTags)
            {
                sink.AddRange(Blocks);
            }
            else
            {
                for (var i = 0; i < Blocks.Count; i++)
                {
                    sink.Add(Blocks[i]);
                    Mark(TagAt(blockTags, i), sink.Count - 1);
                }
            }

            if (_floats is not null)
            {
                foreach (var layer in _floats)
                {
                    layer.Flatten(sink);
                }
            }

            for (var i = 0; i < Inlines.Count; i++)
            {
                Inlines[i].Flatten(sink, TagAt(_tags?.Inlines, i));
            }
        }
    }
}
