// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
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
        PropertyId.ClipPath, PropertyId.MaskImage, PropertyId.MaskPosition, PropertyId.MaskSize, PropertyId.MaskRepeat,
        PropertyId.MaskOrigin, PropertyId.MaskClip, PropertyId.MaskMode, PropertyId.MaskComposite, PropertyId.WillChange,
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
    /// to the state for its content box.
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

        var collector = new Collector<TState>(styleOf, enterChildren);
        var flow = new Layer<TState>();
        collector.PlaceChildren(context, childState, flow);

        // Steps 3 and 9: z-index ascending, tree order among equal values.
        collector.Negative.Sort(CompareZThenTree);
        foreach (var (_, _, step) in collector.Negative)
        {
            sink.Add(step);
        }

        // Steps 4 to 7: in-flow blocks, floats, inline content.
        flow.Flatten(sink);

        // Step 8: positioned boxes and stacking contexts with z-index auto or 0.
        foreach (var entry in collector.LevelZero)
        {
            entry.Flatten(sink);
        }

        collector.Positive.Sort(CompareZThenTree);
        foreach (var (_, _, step) in collector.Positive)
        {
            sink.Add(step);
        }

        // CSS Position 4: the top layer paints last, in its own order.
        sink.AddRange(collector.TopLayer);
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
        if (hints != LayerHint.None || zIndex is not null)
        {
            return true;
        }

        // Compositing 1 §3.2, CSS Containment 2 §3.2 and §3.3, CSS Masking 1 §5 and §6.
        return style.Get(PropertyId.MixBlendMode) is CssKeyword { Name: var blend } && !blend.Equals("normal", StringComparison.OrdinalIgnoreCase)
            || ContainsPaintOrLayout(style.Get(PropertyId.Contain))
            || box.SkipsContents(style)
            || style.Get(PropertyId.MaskImage) is { } mask && mask is not CssKeyword { Name: "none" }
            || style.Get(PropertyId.ClipPath) is CssClipPath { IsNone: false };
    }

    private static bool ContainsPaintOrLayout(CssValue? value) => value switch
    {
        CssKeyword { Name: var name } => name.ToLowerInvariant() is "paint" or "layout" or "strict" or "content",
        CssValueList list => list.Values.Any(ContainsPaintOrLayout),
        _ => false,
    };

    private static int CompareZThenTree<TState>((int Z, int Order, PaintStep<TState> Step) a, (int Z, int Order, PaintStep<TState> Step) b)
        => a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.Order.CompareTo(b.Order);

    private sealed class Collector<TState>(Func<Box.Box, ComputedStyle?> styleOf, Func<Box.Box, TState, TState> enterChildren)
    {
        public List<(int Z, int Order, PaintStep<TState> Step)> Negative { get; } = [];

        public List<Entry<TState>> LevelZero { get; } = [];

        public List<(int Z, int Order, PaintStep<TState> Step)> Positive { get; } = [];

        public List<PaintStep<TState>> TopLayer { get; } = [];

        public void PlaceChildren(Box.Box parent, TState childState, Layer<TState> layer)
        {
            // An anonymous block's children are not flex or grid items.
            var itemsStack = parent.Kind is not BoxKind.AnonymousBlock
                && styleOf(parent) is { } parentStyle
                && parentStyle.Get(PropertyId.Display) is CssKeyword { Name: "flex" or "inline-flex" or "grid" or "inline-grid" };
            var children = itemsStack ? BoxOrder.OrderModified(parent.Children, styleOf) : parent.Children;
            foreach (var child in children)
            {
                Place(child, childState, layer, itemsStack);
            }

            if (parent.TableBorders is { Length: > 0 })
            {
                layer.Blocks.Add(new PaintStep<TState>(PaintStepKind.CollapsedTableBorders, parent, childState));
            }
        }

        private void Place(Box.Box box, TState state, Layer<TState> layer, bool isItem)
        {
            var step = new PaintStep<TState>(PaintStepKind.OwnContent, box, state);
            if (box.InTopLayer)
            {
                TopLayer.Add(step with { Kind = PaintStepKind.StackingContext });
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
                    LevelZero.Add(new Entry<TState>(step with { Kind = PaintStepKind.StackingContext }, Atomic: null));
                }
                else
                {
                    layer.Inlines.Add(new Entry<TState>(step, Atomic: null));
                }

                return;
            }

            // An anonymous block paints no decorations; its children join this
            // layer. A ::before or ::after box has no element but has its own
            // style, so it is classified below like an element's box.
            if (box.Kind is BoxKind.AnonymousBlock || styleOf(box) is not { } style)
            {
                layer.Blocks.Add(step);
                PlaceChildren(box, enterChildren(box, state), layer);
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
                        break;
                    case 0:
                        LevelZero.Add(new Entry<TState>(contextStep, Atomic: null));
                        break;
                    default:
                        Positive.Add((zIndex!.Value, order, contextStep));
                        break;
                }

                return;
            }

            // Appendix E step 8: a positioned box with z-index auto paints as
            // if it were a stacking context, but its positioned descendants and
            // nested stacking contexts join this context.
            if (positioned)
            {
                var atomic = new Layer<TState>();
                LevelZero.Add(new Entry<TState>(step, atomic));
                FillAtomic(atomic, box, state, step);
                return;
            }

            if (style.Get(PropertyId.Float) is CssKeyword { Name: var side } && !side.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                var atomic = new Layer<TState>();
                layer.Floats.Add(atomic);
                FillAtomic(atomic, box, state, step);
                return;
            }

            if (box.Kind is BoxKind.Replaced)
            {
                layer.Inlines.Add(new Entry<TState>(step, Atomic: null));
                return;
            }

            // CSS 2.2 Appendix E step 7.2.1 and CSS Flexbox 1 §5.4: inline
            // blocks and flex or grid items paint atomically with inline content.
            if (isItem || box.Kind is BoxKind.Inline && style.Get(PropertyId.Display) is CssKeyword { Name: not "inline" })
            {
                var atomic = new Layer<TState>();
                layer.Inlines.Add(new Entry<TState>(step, atomic));
                FillAtomic(atomic, box, state, step);
                return;
            }

            if (box.Kind is BoxKind.Inline)
            {
                layer.Inlines.Add(new Entry<TState>(step, Atomic: null));
            }
            else
            {
                layer.Blocks.Add(step);
            }

            PlaceChildren(box, enterChildren(box, state), layer);
        }

        /// <summary>Fills the layer of a box that paints atomically. The caller
        /// adds the layer first, so the box precedes the positioned descendants
        /// that this hoists into the stacking context.</summary>
        private void FillAtomic(Layer<TState> layer, Box.Box box, TState state, PaintStep<TState> own)
        {
            layer.Blocks.Add(own);
            if (box.Children.Count > 0 || box.TableBorders is { Length: > 0 })
            {
                PlaceChildren(box, enterChildren(box, state), layer);
            }
        }
    }

    /// <summary>A single step, or a box painted atomically with its own layers.</summary>
    private readonly record struct Entry<TState>(PaintStep<TState> Step, Layer<TState>? Atomic)
    {
        public void Flatten(List<PaintStep<TState>> sink)
        {
            if (Atomic is null)
            {
                sink.Add(Step);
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

        public List<Layer<TState>> Floats { get; } = [];

        public List<Entry<TState>> Inlines { get; } = [];

        public void Flatten(List<PaintStep<TState>> sink)
        {
            sink.AddRange(Blocks);
            foreach (var layer in Floats)
            {
                layer.Flatten(sink);
            }

            foreach (var entry in Inlines)
            {
                entry.Flatten(sink);
            }
        }
    }
}
