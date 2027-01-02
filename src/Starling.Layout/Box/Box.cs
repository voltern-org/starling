using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Compositor;

namespace Starling.Layout.Box;

public enum BoxKind : byte
{
    BlockContainer,
    Inline,
    Text,
    Replaced,
    AnonymousBlock,
}

// A display: contents origin has no box. Record the generating element
// directly so an ancestor's pseudo-element cannot claim its descendant's box.
internal sealed record GeneratedPseudo(Element Origin, Css.Selectors.PseudoElement Kind);

internal sealed record FirstLineFragment(Rect Bounds, ComputedStyle Style);

/// <summary>
/// A box in the layout tree. Frame is in the parent's content-edge coordinate
/// space; the painter walks the tree and applies parent translations.
/// </summary>
public abstract class Box
{
    protected Box(BoxKind kind, ComputedStyle? style, Element? element)
    {
        Kind = kind;
        Style = style;
        Element = element;
    }

    public BoxKind Kind { get; }
    public ComputedStyle? Style { get; internal set; }
    public Element? Element { get; }
    public Box? Parent { get; internal set; }
    public List<Box> Children { get; } = [];

    public Rect Frame { get; internal set; }

    /// <summary>True when a line-clamp clamp point visually suppresses this
    /// box and its subtree (CSS Overflow 4 §5.3.1). Such boxes are not painted
    /// and contribute no size or scrollable overflow.</summary>
    internal bool VisuallySuppressed { get; set; }

    /// <summary>Border boxes in flow order, relative to the top-left corner of <see cref="Frame"/>.</summary>
    /// <remarks>Null for a box that has no block fragmentation.</remarks>
    public IReadOnlyList<BlockFragment>? BlockFragments { get; internal set; }

    /// <summary>CSS Containment 2 §4 skips the contents of a hidden principal
    /// box when size containment can apply to that box. Tables, internal table
    /// boxes and non-atomic inlines cannot take size containment, so they do
    /// not skip their contents.</summary>
    internal bool SkipsContents(ComputedStyle? style)
        => style?.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "hidden" } && SupportsContentVisibility(style);

    internal bool HasPaintContainment(ComputedStyle style)
        => (style.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" or "hidden" }
            || BoxTransform.ContainsPaint(style.Get(PropertyId.Contain))) && SupportsLayoutAndPaintContainment(style);

    internal bool HasLayoutContainment(ComputedStyle style)
        => (style.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" or "hidden" }
            || NamesLayout(style.Get(PropertyId.Contain))) && SupportsLayoutAndPaintContainment(style);

    internal bool HasLayoutOrPaintContainment(ComputedStyle style)
        => HasPaintContainment(style) || HasLayoutContainment(style);

    private static bool NamesLayout(CssValue? value) => value switch
    {
        CssKeyword { Name: "layout" or "content" or "strict" } => true,
        CssValueList list => list.Values.Any(NamesLayout),
        _ => false,
    };

    // CSS Containment 2 §3.1, §4: content-visibility applies only where size
    // containment can apply. Inner display type table, internal table boxes
    // (including table-cell) and ruby boxes are excluded.
    private bool SupportsContentVisibility(ComputedStyle style)
    {
        if (!SupportsLayoutAndPaintContainment(style))
        {
            return false;
        }

        var display = (style.Get(PropertyId.Display) as CssKeyword)?.Name;
        return display is null
            || (display is not ("table" or "inline-table" or "table-cell")
                && !display.StartsWith("ruby", StringComparison.Ordinal));
    }

    // HTML §15.5.1. Widgets stay atomic even with display:inline.
    internal bool IsFormWidget => Element is { Namespace: Dom.Element.HtmlNamespace,
        LocalName: "meter" or "progress" or "textarea" or "input" or "button" or "select" };

    private bool SupportsLayoutAndPaintContainment(ComputedStyle style)
    {
        if (Kind is BoxKind.Text or BoxKind.AnonymousBlock || (Element is null && GeneratedFor is null))
        {
            return false;
        }

        var display = (style.Get(PropertyId.Display) as CssKeyword)?.Name;
        return display switch
        {
            "table-row" or "table-row-group" or "table-header-group" or "table-footer-group"
                or "table-column" or "table-column-group" or "ruby-base" or "ruby-text"
                or "ruby-base-container" or "ruby-text-container" => false,
            _ => Kind != BoxKind.Inline || IsFormWidget
                || display is "inline-block" or "inline-grid" or "inline-grid-lanes" or "inline-flex" or "inline-table",
        };
    }

    /// <summary>Collapsed border fragments in this box's content coordinates.
    /// A null value uses the normal border painting path.</summary>
    internal Table.TableBorderSegment[]? TableBorders { get; set; }

    // Occupied column gaps in each row, relative to the container content box.
    internal List<Block.ColumnRuleSet>? ColumnRuleSets { get; set; }

    internal Block.ColumnRows? ColumnRows { get; set; }
    internal Block.ColumnLayout.Break FirstFlexLineBreak { get; set; }
    internal Block.ColumnLayout.Break LastFlexLineBreak { get; set; }

    /// <summary>
    /// Why this box establishes a stacking context, populated during the
    /// box-tree build pass by <see cref="StackingContextResolver"/>. Paint order
    /// reads it; layout does not.
    /// </summary>
    public LayerHint Hints { get; internal set; }

    /// <summary>True for a box of an element in the document's top layer, or of its <c>::backdrop</c>. Such a box
    /// is a child of the root box and paints above everything else, in top-layer order.</summary>
    public bool InTopLayer { get; internal set; }

    /// <summary>The element whose <c>::backdrop</c> this box is, or null. A hit on the backdrop is a hit on that
    /// element.</summary>
    public Element? BackdropOf { get; internal set; }

    /// <summary>
    /// True for a piece of an inline box split around a block-level child
    /// (CSS 2.1 §9.2.1.1). The pieces share one element, so the incremental
    /// path rebuilds the whole tree instead of one piece.
    /// </summary>
    public bool IsInlineSplitPiece { get; internal set; }

    /// <summary>A block hoisted from a split inline keeps its inline alignment parent.</summary>
    internal bool IsBlockInInline { get; set; }

    /// <summary>
    /// The last block layout sized this box from its own width or aspect ratio
    /// instead of stretching it to the containing block. Intrinsic content
    /// contributors include its frame width because a probe cannot infer it
    /// from the box's children alone.
    /// </summary>
    internal bool InlineSizeIsContentBased { get; set; }

    /// <summary>
    /// A minimum content inline size transferred from a definite block-size
    /// constraint through a preferred aspect ratio, recorded by the last
    /// layout probe for intrinsic contribution walks.
    /// </summary>
    internal double? IntrinsicTransferredMinWidth { get; set; }

    /// <summary>
    /// Bottom border edge of the last in-flow child after block layout, before
    /// any trailing margin is added to the parent's content height. Used for
    /// the automatic minimum block size of a ratio-dependent box.
    /// </summary>
    internal double IntrinsicBlockExtent { get; set; } = double.NaN;

    /// <summary>The pseudo-element this box was generated for, or null for an element or anonymous box.</summary>
    internal Css.Selectors.PseudoElement? GeneratedFor => Generated?.Kind;

    internal GeneratedPseudo? Generated { get; set; }

    internal Element? ParentThroughContents { get; set; }

    internal Inline.FirstTextRules? FirstTextRules { get; set; }
    internal FirstLineFragment? FirstLine { get; set; }

    /// <summary>
    /// True for a <c>position: fixed</c> box whose containing block is the
    /// viewport, so paint and hit testing move it with the scroll position.
    /// False when an ancestor's transform, filter or containment is its
    /// containing block. Set by the positioning pass.
    /// </summary>
    public bool FixedToViewport { get; internal set; }

    /// <summary>
    /// The box whose padding or content box is this box's containing block:
    /// the parent for an in-flow box, and for a <c>position: absolute</c> or
    /// <c>fixed</c> box the ancestor the positioning pass chose. Null for the
    /// root, and for an out-of-flow box whose containing block is the initial
    /// containing block or, when <see cref="FixedToViewport"/> holds, the viewport.
    /// </summary>
    public Box? ContainingBlockBox => _outOfFlow ? _outOfFlowContainingBlock : Parent;

    private bool _outOfFlow;
    private Box? _outOfFlowContainingBlock;
    internal Position.AnchorLayoutStyle? AnchorLayout { get; set; }
    internal bool HiddenByAnchor { get; set; }

    /// <summary>Records the positioning pass's containing block for an
    /// out-of-flow box, or clears it with <paramref name="outOfFlow"/> false.</summary>
    internal void SetContainingBlock(bool outOfFlow, Box? containingBlock)
    {
        _outOfFlow = outOfFlow;
        _outOfFlowContainingBlock = outOfFlow ? containingBlock : null;
        AnchorLayout = null;
        HiddenByAnchor = false;
    }

    public Edges Margin { get; internal set; }
    public Edges Padding { get; internal set; }
    public Edges Border { get; internal set; }

    /// <summary>
    /// Hypothetical static position of an out-of-flow box (CSS 2.1 §10.3.7 /
    /// §10.6.4): where the in-flow pass WOULD have placed its top-left, in the
    /// parent's content-box coordinate space (same space as <see cref="Frame"/>).
    /// Recorded by the flow pass when it skips a `position:absolute|fixed`
    /// child; consumed by <c>PositionLayout</c> when an axis has BOTH insets
    /// auto. Flex containers defer alignment until the child's size is known.
    /// </summary>
    internal double StaticX;
    internal double StaticY;
    internal double StaticLineSize;
    internal bool StaticFromRight { get; private set; }
    internal bool StaticFromBottom { get; private set; }

    internal void SetStaticPosition(double x, double y, bool fromRight = false, bool fromBottom = false)
    {
        StaticX = x;
        StaticY = y;
        StaticFromRight = fromRight;
        StaticFromBottom = fromBottom;
    }

    internal Grid.GridLayout.PositioningTracks? GridPositioningTracks;
    internal Flex.FlexLineEdge FlexLine;

    // Distance from the top or left border. Non-atomic inline descendants share
    // the enclosing block's content coordinates with their text fragments.
    internal double? TextBaseline(bool last, bool horizontalAxis)
    {
        // CSS Containment 2 §3.3: a layout containment box has no baseline for
        // alignment with anything outside it.
        if (Style is { } ownStyle && HasLayoutContainment(ownStyle))
        {
            return null;
        }

        var origin = horizontalAxis ? Border.Left + Padding.Left : Border.Top + Padding.Top;
        if (Kind != BoxKind.AnonymousBlock && Block.BlockLayout.IsFlexContainer(Style))
        {
            return origin + Flex.FlexLayout.ContainerBaseline(this, last, horizontalAxis);
        }

        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[last ? Children.Count - 1 - i : i];
            if (child is TextBox text)
            {
                if (text.Fragments.Count > 0)
                {
                    var fragment = last ? text.Fragments[^1] : text.Fragments[0];
                    if (fragment.Sideways == horizontalAxis)
                    {
                        return origin + (horizontalAxis ? fragment.X + fragment.Width / 2 : fragment.Y + fragment.Baseline);
                    }
                }

                continue;
            }

            if (Block.BlockLayout.IsOutOfFlow(child.Style)
                || child.Style?.Get(PropertyId.Display) is CssKeyword { Name: "ruby-text" or "ruby-text-container" })
            {
                continue;
            }

            // An atomic inline contributes the baseline of its line, including
            // its bottom margin when it has no in-flow line box (CSS 2 §10.8.1).
            var atomic = child is InlineBox { Metrics: null }
                || child is ImageBox && child.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline" or "inline-block" };
            if (child.TextBaseline(atomic || last, horizontalAxis) is { } baseline)
            {
                var offset = horizontalAxis ? child.Frame.X : child.Frame.Y;
                return origin + (child is InlineBox { Metrics: not null } ? 0 : offset) + baseline;
            }

            if (atomic)
            {
                return origin + (horizontalAxis ? child.Frame.X + child.Frame.Width / 2 : child.Frame.Bottom + child.Margin.Bottom);
            }
        }

        return null;
    }

    // ---- Margin collapsing (CSS 2.2 §8.3.1), written by block layout ---------

    /// <summary>The margins of the first and last in-flow children that pass
    /// through this box's top and bottom edges, set by block layout of its
    /// children. Empty when the box separates them from its own margins.</summary>
    internal Block.MarginStrut ChildMarginTop;
    internal Block.MarginStrut ChildMarginBottom;

    /// <summary>True when the child margins below this box's content collapse
    /// out through its bottom edge, so a parent that trims that edge also
    /// trims margins inside this box.</summary>
    internal bool ChildMarginsCollapseOutBottom;

    /// <summary>True when no content separates this box's top and bottom
    /// edges, so the children's margins adjoin both.</summary>
    internal bool ChildMarginsCollapseThrough;

    /// <summary>This box's own top and bottom margins combined with the
    /// child margins that pass through its edges, as its parent's block flow
    /// collapses them; and whether its top and bottom margins adjoin. The
    /// incremental reuse paths replay them.</summary>
    internal Block.MarginStrut CollapsedMarginTop;
    internal Block.MarginStrut CollapsedMarginBottom;
    internal bool MarginsCollapseThrough;

    /// <summary>True when the last layout of this box placed floats into the
    /// block formatting context it sits in or was narrowed by floats there.
    /// Its layout then depends on more than its constraint space, so the
    /// reuse paths lay it out again.</summary>
    internal bool TouchesFloats;

    // ---- Incremental-layout cache (see Starling.Layout.Incremental) ----------
    //
    // These back constraint-space-keyed subtree reuse. They are written only on
    // the incremental path; the full-rebuild path never reads them, so a box
    // laid out the old way is byte-for-byte identical to before.

    /// <summary>The constraint space this box was last laid out against, or
    /// null if it has never been laid out under the incremental engine. Reuse
    /// requires this to equal the incoming constraint space.</summary>
    internal Starling.Layout.Incremental.ConstraintSpace? LaidConstraint;

    /// <summary>True when this box or any descendant was touched by a mutation
    /// since its last layout — set during reconciliation along the root-to-change
    /// path. A subtree-dirty box cannot be reused; a clean one (with a matching
    /// constraint space) is repositioned in O(1) without descending, because
    /// every child <see cref="Frame"/> is parent-relative.</summary>
    internal bool SubtreeDirty;

    /// <summary>
    /// Cached intrinsic main-axis content sizes (min-content and max-content
    /// widths) from the last flex/grid measurement of this subtree. Both are
    /// width-independent for a row item, so a clean subtree (<see
    /// cref="SubtreeDirty"/> false) can return them without re-laying and
    /// re-measuring every descendant text run. This is what keeps a deep DOM
    /// change inside a flex root (e.g. an animation-status line under a
    /// <c>display:flex</c> body) from re-measuring the whole page every frame:
    /// the dirty path forces the flex item to re-measure, but its clean siblings
    /// and clean nested flex items serve their intrinsic sizes from here.
    /// Populated on the incremental path only; reset implicitly because a content
    /// change marks the box subtree-dirty, which gates reuse off.
    /// </summary>
    internal double? CachedMinContentWidth;
    internal double? CachedMaxContentWidth;

    /// <summary>
    /// Max-content width of this grid item at an indefinite height. It is a
    /// separate slot because a grid measures a flex or grid container by its
    /// children's frames, not by <see cref="CachedMaxContentWidth"/>'s extent.
    /// </summary>
    internal double? CachedGridMaxContentWidth;

    /// <summary>
    /// Content extent of this item after a max-content probe at an indefinite
    /// height, which a column flex container uses as the item's auto cross
    /// size. It is a separate slot because a flex container's max-content
    /// width is structural, while this probe reads its item frames.
    /// </summary>
    internal double? CachedFlexProbeWidth;

    /// <summary>
    /// The min- and max-content width of a blockified text-entry
    /// <c>&lt;input&gt;</c>: the width its <c>size</c> attribute asks for, not
    /// the width of its value. Set when the box lays out; null for other boxes.
    /// </summary>
    internal double? TextControlWidth;

    /// <summary>The height of the lines a textarea's value or placeholder takes, from its last layout.</summary>
    internal double? TextControlHeight;

    /// <summary>The laid-out value of a text control, or null for other boxes and
    /// before layout.</summary>
    public TextControlLayout? TextControl { get; internal set; }

    // A single-line input clips its own CSS box, but scrolls the editing area at the content edge.
    internal bool ScrollsInput => Element is { Namespace: Element.HtmlNamespace, LocalName: "input" } input
        && (TextControl is not null || HtmlFormControls.IsTextControl(input));

    internal bool VerticalInput => Style?.Get(PropertyId.WritingMode) is CssKeyword
        { Name: "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr" };

    /// <summary>
    /// The constraint space and consumed height of this box's last
    /// <em>measurement-mode</em> (intrinsic-sizing) layout. Mirrors
    /// <see cref="LaidConstraint"/> but for the measure pass, which uses a
    /// different constraint (a measurement width, indefinite height) and so
    /// needs its own reuse key. Lets an auto-size flex/grid item's cross-size
    /// (height) measurement reuse a clean subtree's measured height instead of
    /// re-laying it. Only the height is consumed by that path — no fragments are
    /// read — so reusing it without re-shaping text is sound.
    /// </summary>
    internal Starling.Layout.Incremental.ConstraintSpace? LaidConstraintMeasure;
    internal double MeasuredHeight;

    /// <summary>
    /// Flex/grid-item layout reuse keys (the <c>BlockLayout.LayoutItem</c>
    /// seam). Flex items bypass <see cref="LaidConstraint"/>'s LayoutBlock
    /// check — they dispatch straight to the nested formatting context — so
    /// without their own keys every measure→final sequence re-lays the whole
    /// subtree, and N nested flex levels cost ~3^N full passes (x.com's
    /// ~40-deep all-flex DOM never finished). One slot each for the last
    /// measurement-mode and last final-mode item layout: same constraints on a
    /// clean subtree replay the content extent in O(1) (descendant frames are
    /// parent-relative, so the subtree needs no touch-up). Gated on
    /// <see cref="SubtreeDirty"/> like every other reuse key.
    /// </summary>
    internal Starling.Layout.Incremental.ConstraintSpace? ItemMeasureConstraint;
    internal double ItemMeasuredContent;
    internal Starling.Layout.Incremental.ConstraintSpace? ItemLaidConstraint;
    internal double ItemLaidContent;

    // ---- Scroll-measurement cache (see Starling.Layout.Scroll) ----------------
    //
    // Written by ScrollOverflowMeasurer and the layout seams that re-lay a box;
    // never read by layout itself. The classification is memoized per box
    // because Style is immutable for a box's lifetime (a style change rebuilds
    // the box). The subtree extent is relative to the box's own frame origin,
    // so pure repositioning of a clean subtree never invalidates it.

    /// <summary>Lazily memoized overflow/position classification — see
    /// <see cref="Scroll.ScrollOverflowMeasurer.Classify"/>. Replaces the five
    /// per-pass CssValue keyword reads the measurer used to do per box.</summary>
    internal Scroll.ScrollBoxFlags ScrollFlags;

    /// <summary>True when <see cref="ScrollExtentRight"/>/<see cref="ScrollExtentBottom"/>
    /// describe this subtree as currently laid out. Cleared (chain-to-root) by
    /// every seam that re-lays the box when a scroll store is attached, so a
    /// scoped re-measure descends only into relaid subtrees.</summary>
    internal bool ScrollExtentValid;

    /// <summary>Cached scrollable-extent of this box's subtree (border box union
    /// of non-clipped, non-fixed descendants), relative to the box's own frame
    /// origin. Only meaningful while <see cref="ScrollExtentValid"/> is true.</summary>
    internal double ScrollExtentRight;
    internal double ScrollExtentBottom;

    /// <summary>Out-of-flow descendants left out of the cached extent because
    /// their containing block is an ancestor of this box; that ancestor adds
    /// them. Null when there are none. Valid with the extent cache.</summary>
    internal List<Box>? ScrollEscapees;

    /// <summary>True while the box sits in the layout session's relaid-scroller
    /// queue, so a box laid several times in one pass is queued exactly once.</summary>
    internal bool ScrollMeasureQueued;

    // ---- position:relative / sticky shift bookkeeping (PositionLayout) -------
    //
    // The position pass translates relative (and fallback-sticky) frames in
    // place after every layout pass. An incremental pass reuses clean subtrees
    // without rewriting their interior frames, so a box deeper than one level
    // inside a reused subtree still carries the previous pass's shifted frame
    // when the pass runs again — re-shifting it compounds (y=100 -> 150 -> 200
    // across passes that touch only an unrelated sibling). The pass records
    // the natural (pre-shift) origin and the exact frame it wrote; when it
    // sees that same frame again it recomputes the shift from the natural
    // origin instead of stacking a second shift on top.

    /// <summary>True when <see cref="RelShiftedFrame"/> /
    /// <see cref="RelNaturalX"/> / <see cref="RelNaturalY"/> describe the last
    /// relative/sticky shift the position pass applied to this box.</summary>
    internal bool RelShiftValid;

    /// <summary>The exact frame the position pass last wrote (natural +
    /// shift). When the current <see cref="Frame"/> still equals it, no layout
    /// seam re-placed the box since, so the natural origin below is the basis
    /// for this pass's shift. Any seam that re-lays the box writes a fresh
    /// (natural) frame, which no longer matches and resets the basis.</summary>
    internal Rect RelShiftedFrame;

    /// <summary>Natural (pre-shift) frame origin recorded when the shift was
    /// applied. The shift is a pure translation, so width/height need no
    /// bookkeeping.</summary>
    internal double RelNaturalX;
    internal double RelNaturalY;

    public void AppendChild(Box child)
    {
        ArgumentNullException.ThrowIfNull(child);
        child.Parent = this;
        Children.Add(child);
    }
}

public sealed class BlockBox : Box
{
    // The script, frame and static roots can share a single scroll store.
    // Each root remembers the offsets used to lay out its anchored boxes.
    internal int? AnchorLayoutVersion { get; set; }
    internal bool NeedsAnchorLayout(Scroll.ScrollStateStore? scroll)
        => AnchorLayoutVersion is { } version && scroll?.OffsetVersion != version;

    public BlockBox(ComputedStyle? style, Element? element)
        : base(BoxKind.BlockContainer, style, element) { }

    /// <summary>The viewport's overflow and the element it came from. Only the root box of a
    /// tree holds it; other boxes hold <c>auto</c> on both axes and no source.</summary>
    public Scroll.ViewportOverflowPropagation OverflowPropagation { get; internal set; }
}

public sealed class AnonymousBlockBox : Box
{
    // Present while a multicolumn container measures the lines it can break between.
    internal List<double>? ColumnLineStarts { get; set; }

    public AnonymousBlockBox(ComputedStyle? parentStyle) : base(BoxKind.AnonymousBlock, parentStyle, element: null) { }
}

public class InlineBox : Box
{
    public InlineBox(ComputedStyle? style, Element? element) : base(BoxKind.Inline, style, element) { }

    internal bool StartsInline { get; set; } = true;
    internal bool EndsInline { get; set; } = true;

    /// <summary>
    /// The line fragment geometry of a <c>display:inline</c> box. Null for
    /// an atomic inline and until inline layout places the box.
    /// </summary>
    public InlineBoxMetrics? Metrics { get; internal set; }

    /// <summary>The outer edge of a <c>display:inline</c> box's end padding and
    /// border, in its inline formatting context's coordinates before line
    /// alignment.</summary>
    internal double EndEdgeX { get; set; }

    /// <summary>An empty text run, outside the box tree, that marks where
    /// the content of a <c>display:inline</c> box without text sits on its
    /// line, so the box still has a line fragment with its font's content
    /// area. Null while the box holds text.</summary>
    internal TextBox? EmptyAnchor { get; set; }
}

/// <summary>
/// What a <c>display:inline</c> box paints around each of its line fragments,
/// in CSS px. <see cref="ContentAreaAscent"/> is the distance from the top of
/// the content area to the baseline, and <see cref="ContentAreaHeight"/> the
/// content area's height, both from the box's own font (CSS 2.1 §10.6.1).
/// <see cref="Padding"/> and <see cref="Border"/> surround the content area;
/// the box's <see cref="Box.Padding"/> and <see cref="Box.Border"/> stay zero
/// because its content shares the line's coordinates.
/// </summary>
public sealed record InlineBoxMetrics(double ContentAreaAscent, double ContentAreaHeight, Edges Padding, Edges Border);

public sealed class TextBox : Box
{
    public TextBox(string text, ComputedStyle? style) : base(BoxKind.Text, style, element: null)
    {
        Text = text;
    }

    /// <summary>The run's text. Settable so incremental layout can refresh a
    /// changed text node in place (the box structure is unchanged by a text
    /// edit); the inline pass re-shapes from the new value.</summary>
    public string Text { get; internal set; }

    /// <summary>True when this run is a form control's synthesized
    /// <c>placeholder</c> text (an empty text input/textarea showing its
    /// <c>placeholder</c> attribute). The painter renders it in the UA's
    /// muted placeholder gray instead of the element's <c>color</c>.</summary>
    public bool IsPlaceholder { get; init; }

    /// <summary>True when this run is a text control's value. The painter clips it to the content box of
    /// the box that holds it, as browsers clip a control's inner editor.</summary>
    public bool IsControlValue { get; init; }

    /// <summary>The DOM text node this run renders, or null for generated text
    /// such as markers, pseudo-element content and form-control labels.</summary>
    public Starling.Dom.Text? TextNode { get; init; }
    internal TransformMode TransformContext { get; set; }

    /// <summary>The fragments styled by ::first-letter within this DOM text run.</summary>
    public (int Start, int End, ComputedStyle Style)? FirstLetter { get; internal set; }

    internal Range FirstLetterSource { get; set; }
    internal int FirstLineFragments { get; set; }
    internal ComputedStyle? FirstLineStyle { get; set; }

    /// <summary>Returns null if no formatted line or letter changes the text transform.</summary>
    public string? GetPseudoTransformedText(StyleEngine styles) => Inline.InlineLayout.PseudoTransformedText(this, styles);

    /// <summary>
    /// Populated by the inline formatting context: one entry per line fragment
    /// drawn from this text run. Painter consumes this list.
    /// </summary>
    public List<TextFragment> Fragments { get; } = [];

    /// <summary>
    /// The content area of the run's first available font (CSS 2.1 §10.6.1)
    /// in CSS px, set by inline layout: the distance from its top to the
    /// baseline, and its height. Each fragment's text box spans it around the
    /// fragment's baseline.
    /// </summary>
    public double ContentAreaAscent { get; internal set; }

    /// <inheritdoc cref="ContentAreaAscent"/>
    public double ContentAreaHeight { get; internal set; }

    /// <summary>Baseline in the base em box of an upright run. Extra
    /// space for annotations is outside this box.</summary>
    internal double UprightAscent { get; set; }
}

/// <summary>
/// A replaced element: <c>&lt;img&gt;</c>, inline <c>&lt;svg&gt;</c> or
/// <c>&lt;video&gt;</c>. The <see cref="Source"/> is the raster or vector
/// image to paint. <see cref="Box.Frame"/> is set
/// by the inline formatting context (for inline images) or block layout (for
/// block images) to the box's position within its parent's content-box.
/// </summary>
public sealed class ImageBox : Box
{
    public ImageBox(
        ComputedStyle? style,
        Element? element,
        double intrinsicWidth,
        double intrinsicHeight,
        ImageSource? source,
        NaturalDimensions natural = NaturalDimensions.Size)
        : base(BoxKind.Replaced, style, element)
    {
        var zoom = style?.EffectiveZoom ?? 1;
        if (element is { LocalName: "iframe", EmbeddedSize: { } size } && style?.FrameSizesWidth is { } width)
        {
            if (width)
            {
                intrinsicWidth = size.Width;
            }
            else
            {
                intrinsicHeight = size.Height;
            }
        }
        IntrinsicWidth = intrinsicWidth * zoom;
        IntrinsicHeight = intrinsicHeight * zoom;
        Source = source;
        Natural = natural;
    }

    public double IntrinsicWidth { get; }
    public double IntrinsicHeight { get; }

    /// <summary>The picture to paint, or null when the box paints only its background and border.</summary>
    public ImageSource? Source { get; }

    /// <summary>The selected CSS content image, including a generated image with no decoded source.</summary>
    public BackgroundImage? ContentImage { get; internal init; }

    /// <summary>What <see cref="IntrinsicWidth"/> and <see cref="IntrinsicHeight"/> mean for sizing.</summary>
    public NaturalDimensions Natural { get; }
}

/// <summary>What an <see cref="ImageBox"/>'s intrinsic dimensions carry (CSS Images 3 §5.1).</summary>
public enum NaturalDimensions
{
    /// <summary>A natural width, height and aspect ratio.</summary>
    Size,

    /// <summary>
    /// A natural aspect ratio but no natural size, such as an inline
    /// <c>&lt;svg&gt;</c> with a <c>viewBox</c> and no <c>width</c>/<c>height</c>.
    /// When both <c>width</c> and <c>height</c> are <c>auto</c> the box fills
    /// the available inline size instead of rendering at the <c>viewBox</c> size.
    /// </summary>
    RatioOnly,

    /// <summary>
    /// No natural aspect ratio, such as a <c>&lt;video&gt;</c> without a poster.
    /// The dimensions are per-axis defaults (CSS 2.1 §10.3.2 and §10.6.2): an
    /// <c>auto</c> axis takes its default and does not follow the other axis.
    /// </summary>
    None,
}

internal enum VerticalForm : byte { Sideways, Upright, Combined }

/// <summary>
/// A single line-aligned fragment of text emitted by the inline formatting
/// context. <see cref="X"/> / <see cref="Y"/> are in the enclosing block's
/// content-area coordinate space. <see cref="Shaped"/>, when non-null, carries
/// the pre-shaped glyph run produced by <see cref="Text.ITextMeasurer.Shape"/>
/// at layout time so the paint backend can draw it without re-shaping.
/// </summary>
public readonly record struct TextFragment(
    string Text,
    double X,
    double Y,
    double Width,
    double Height,
    double Baseline,
    Text.ShapedRun? Shaped = null)
{
    public bool Sideways { get; init; }
    internal bool Counterclockwise { get; init; }
    internal VerticalForm Form { get; init; }
    internal Inline.InlineLayout.EmphasisMark? Emphasis { get; init; }
    internal int ColumnIndex { get; init; }
    internal int VisualOrder { get; init; }
    internal double LeadingAutospace { get; init; }
    internal double HangingEnd { get; init; }
    internal double HangingWhitespace { get; init; }
    internal bool GeneratedEllipsis { get; init; }
}

/// <summary>The border box and slice position of a block continuation.</summary>
public readonly record struct BlockFragment(Rect BorderBox, bool IsFirst, bool IsLast, double BlockOffset,
    BlockFragmentAxis Axis)
{
    public Edges SliceEdges(Edges edges) => Axis switch
    {
        BlockFragmentAxis.LeftToRight => edges with { Left = IsFirst ? edges.Left : 0, Right = IsLast ? edges.Right : 0 },
        BlockFragmentAxis.RightToLeft => edges with { Right = IsFirst ? edges.Right : 0, Left = IsLast ? edges.Left : 0 },
        _ => edges with { Top = IsFirst ? edges.Top : 0, Bottom = IsLast ? edges.Bottom : 0 },
    };
}

public enum BlockFragmentAxis { TopToBottom, LeftToRight, RightToLeft }
