using System.Buffers;
using System.Collections.Frozen;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.CounterStyle;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Scroll;

namespace Starling.Layout.Tree;

/// <summary>
/// Builds the layout box tree from a DOM tree + a <see cref="StyleEngine"/>.
/// </summary>
internal sealed class BoxTreeBuilder
{
    private readonly StyleEngine _style;
    private readonly IImageResolver _images;
    private readonly double? _nowMs;
    // Element/text-node → box maps for the incremental path. Owned by the
    // LayoutSession (so they persist across frames) and passed in; null on the
    // full-rebuild path, which records nothing.
    private readonly Dictionary<Element, Box.Box>? _elementMap;
    private readonly Dictionary<Starling.Dom.Text, TextBox>? _textMap;

    // An incremental splice can introduce a scroll container below an atomic inline.
    // These boxes are laid out outside the block layout session's measurement queue.
    internal List<Element>? ScrollCandidates { get; init; }

    // The elements whose build created, changed or read a counter, in their own
    // boxes or in a descendant's. Owned by the LayoutSession, as the maps are.
    private readonly HashSet<Element>? _counterUsers;

    // The counters of the build in progress, which visits elements in document order.
    private CounterScopes _counters = new();

    // The top-layer element whose boxes are being built under the root.
    private Element? _buildingTopLayer;

    // The element whose overflow the viewport takes, resolved once per build.
    private ViewportOverflowPropagation? _propagation;

    public BoxTreeBuilder(
        StyleEngine style,
        IImageResolver? images = null,
        double? nowMs = null,
        Dictionary<Element, Box.Box>? elementMap = null,
        Dictionary<Starling.Dom.Text, TextBox>? textMap = null,
        HashSet<Element>? counterUsers = null)
    {
        _counterUsers = counterUsers;
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        _images = images ?? NullImageResolver.Instance;
        _nowMs = nowMs;
        _elementMap = elementMap;
        _textMap = textMap;
    }

    // The frame styles that give children other values than the cascade's;
    // their children inherit from the frame and follow its font.
    private Dictionary<Element, ComputedStyle>? _parentFrames;

    // The root element's font for this frame when it differs from the cascade's.
    private RootFontFrame? _rootFrame;

    private ComputedStyle Compute(Element el, CascadeCache cache)
    {
        if (_nowMs is not { } t)
        {
            return _style.Compute(el, context: null, cache).ForLayout();
        }

        ComputedStyle? parentFrame = null;
        var parent = FlatTree.InheritanceParent(el);
        if (_parentFrames is not null && parent is not null)
        {
            _parentFrames.TryGetValue(parent, out parentFrame);
        }

        var frame = _style.ComputeWithAnimations(el, t, context: null, cache, parentFrame, _rootFrame);
        var staticStyle = _style.Compute(el, context: null, cache);
        if (StyleEngine.FrameDiffers(frame, staticStyle))
        {
            (_parentFrames ??= [])[el] = frame;
            if (parent is null && StyleEngine.FontDiffers(frame, staticStyle))
            {
                _rootFrame = StyleEngine.RootFontOf(frame);
            }
        }

        return frame.ForLayout();
    }

    // A subtree rebuilt alone under an ancestor whose frame it inherits from
    // follows that frame, which its parent box already holds.
    private void SeedParentFontFrame(Element element, ComputedStyle? parentStyle, CascadeCache cache)
    {
        if (_nowMs is null || parentStyle is null || FlatTree.InheritanceParent(element) is not { } parent)
        {
            return;
        }

        if (StyleEngine.FrameDiffers(parentStyle, _style.Compute(parent, context: null, cache)))
        {
            (_parentFrames ??= [])[parent] = parentStyle;
        }

        if (element.OwnerDocument?.DocumentElement is { } root && _elementMap?.TryGetValue(root, out var rootBox) == true
            && rootBox.Style is { } rootStyle && StyleEngine.FontDiffers(rootStyle, _style.Compute(root, context: null, cache)))
        {
            _rootFrame = StyleEngine.RootFontOf(rootStyle);
        }
    }

    // cache holds styles to reuse, such as those a query container pass kept.
    public BlockBox Build(Document document, CascadeCache cache)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(cache);

        // The document decides from this set whether an attribute write invalidates this layout.
        document.StyleReferencedAttributes = _style.ReferencedAttributeNames;

        var root = document.DocumentElement;
        if (root is null)
        {
            return new BlockBox(style: null, element: null);
        }

        // The cascade for a given element is identical across every visit
        // during this traversal, so we can memoize and skip the ancestor
        // recursion on the hot path.
        // Pre-cascade the whole DOM in parallel by depth. After this, every
        // _style.Compute(element, ..., cache) call below is a cache hit and
        // the box-tree walk is pure CPU-bound traversal. Falls through to
        // sequential for tiny trees (Parallel.ForEach has fixed overhead
        // around ~50μs per partition that beats serial only past ~12 items
        // per depth).
        _style.PrecomputeTree(root, cache);
        var rootStyle = Compute(root, cache);
        var propagation = Propagation(root, cache);
        rootStyle = propagation.UsedStyle(root, rootStyle);

        if (root is Dom.Svg.SvgSvgElement)
        {
            // The viewport contains one SVG scene. Its descendants are drawing nodes, not CSS boxes.
            var viewport = new BlockBox(style: null, element: null) { OverflowPropagation = propagation };
            if (DisplayKeyword(rootStyle) != "none")
            {
                // SVG 2 §8.3. An object or embed establishes the initial
                // SVG viewport. Its fitted size supersedes the root's
                // intrinsic dimensions, unlike a standalone SVG or iframe.
                if (HtmlEmbeddedImages.UsesObjectViewport(document))
                {
                    rootStyle = rootStyle.WithOverrides(new Dictionary<PropertyId, CssValue>
                    {
                        [PropertyId.Width] = new CssLength(_style.MediaContext.ViewportWidthPx, CssLengthUnit.Px),
                        [PropertyId.Height] = new CssLength(_style.MediaContext.ViewportHeightPx, CssLengthUnit.Px),
                    });
                }
                BuildSvg(root, rootStyle, viewport, cache);
            }

            return viewport;
        }

        _counters = new CounterScopes();
        var boxes = BuildRoot(document, root, rootStyle, propagation, cache);
        if (_counters.HasPendingStarts && _counters.WasRead)
        {
            // Automatic reversed counters depend on later boxes in the
            // same scope. Reuse the cascade and replay only when read.
            _counters = new CounterScopes(_counters.FinishStarts());
            boxes = BuildRoot(document, root, rootStyle, propagation, cache);
        }
        return boxes;
    }

    private BlockBox BuildRoot(Document document, Element root, ComputedStyle rootStyle, ViewportOverflowPropagation propagation, CascadeCache cache)
    {
        var rootBox = new BlockBox(rootStyle, root) { OverflowPropagation = propagation };
        if (_elementMap is not null)
        {
            _elementMap[root] = rootBox;
        }

        SetFirstTextRules(rootBox, root, DisplayKeyword(rootStyle));
        rootBox.Hints = StackingContextResolver.Resolve(rootBox, rootStyle, isRoot: true);
        ApplyCounters(rootStyle, DisplayKeyword(rootStyle));
        _counters.EnterChildren(root, rootStyle);
        if (DisplayKeyword(rootStyle) is not ("none" or "contents")
            && ContentImage(rootStyle.Get(PropertyId.Content)) is { } rootImage)
        {
            // Keep the root box for canvas background and overflow propagation.
            rootBox.AppendChild(ContentImageBox(null, rootStyle.ForAnonymousChild(), rootImage));
        }
        else
        {
            BuildChildren(root, rootStyle, rootBox, EstablishesFlexOrGridItems(rootStyle), cache);
        }
        WrapInlinesInAnonymousBlocks(rootBox);
        foreach (var element in document.TopLayer)
        {
            // The document element can enter fullscreen. Its normal root
            // box already represents it and must not be built a second time.
            if (!ReferenceEquals(element, root))
            {
                BuildTopLayerElement(element, rootBox, cache);
            }
        }

        return rootBox;
    }

    /// <summary>Builds again the boxes of <paramref name="element"/>, a top-layer element, as
    /// <see cref="Build"/> puts them under <paramref name="rootBox"/>: its <c>::backdrop</c> box, if any, then
    /// its own box. Returns them detached, or an empty list when the element renders nothing.
    /// <paramref name="parentFrame"/> is the style its inheritance parent's box holds.</summary>
    public IReadOnlyList<Box.Box> RebuildTopLayerElement(Element element, BlockBox rootBox, ComputedStyle? parentFrame, CascadeCache cache)
    {
        _style.PrecomputeTree(element, cache);
        SeedParentFontFrame(element, parentFrame, cache);
        var scratch = new BlockBox(rootBox.Style, element: null);
        BuildTopLayerElement(element, scratch, cache);
        var boxes = scratch.Children.ToArray();
        foreach (var box in boxes)
        {
            box.Parent = null;
        }

        return boxes;
    }

    /// <summary>True when <paramref name="element"/> is in its document's top layer, so its boxes sit under the
    /// root box instead of its parent's.</summary>
    public static bool IsInTopLayer(Element element)
        => element.OwnerDocument is { TopLayer.Count: > 0 } document && document.TopLayer.Contains(element);

    // [CSS Position 4] A top-layer element renders as a child of the root, after everything else and its
    // ::backdrop, whatever its ancestors' display.
    private void BuildTopLayerElement(Element element, BlockBox rootBox, CascadeCache cache)
    {
        if (!element.IsConnected)
        {
            return;
        }

        var style = Compute(element, cache);
        if (DisplayKeyword(style) == "none")
        {
            return;
        }

        if (_style.ComputePseudoElement(element, PseudoElement.Backdrop, style) is { } backdropStyle
            && DisplayKeyword(backdropStyle) != "none")
        {
            var backdrop = new BlockBox(backdropStyle, element: null) { InTopLayer = true, BackdropOf = element };
            backdrop.Hints = StackingContextResolver.Resolve(backdrop, backdropStyle);
            rootBox.AppendChild(backdrop);
        }

        var first = rootBox.Children.Count;
        _buildingTopLayer = element;
        try
        {
            BuildElementInto(element, rootBox.Style, rootBox, blockifyChildren: false, cache);
        }
        finally
        {
            _buildingTopLayer = null;
        }

        for (var i = first; i < rootBox.Children.Count; i++)
        {
            rootBox.Children[i].InTopLayer = true;
            WrapInlinesInAnonymousBlocks(rootBox.Children[i]);
        }
    }

    /// <summary>
    /// Runs the style pass of <see cref="Build"/> at the frame timestamp over
    /// <paramref name="staticRoot"/>, a tree built from the same document and
    /// cascade inputs without a timestamp. Composes the same elements
    /// <see cref="Build"/> would, so animations register and transition
    /// snapshots seed as they do in a real build. Returns false at the first
    /// element whose composed style is not its static style: the tree is then
    /// stale and the caller must build a new one.
    /// </summary>
    public bool StylesMatchStaticTree(Document document, BlockBox staticRoot)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(staticRoot);

        if (_nowMs is not { } nowMs)
        {
            throw new InvalidOperationException("A frame timestamp is required.");
        }

        var root = document.DocumentElement;
        if (root is null)
        {
            return true;
        }

        // The boxes already hold the static cascade, so only elements that
        // produced no box are cascaded here.
        var cache = new CascadeCache();
        SeedStaticStyles(staticRoot, cache);
        return KeepsStaticStyle(root, cache, nowMs, out _) && ChildrenKeepStaticStyle(root, cache, nowMs);
    }

    private static void SeedStaticStyles(Box.Box box, CascadeCache cache)
    {
        if (box.Element is { } element && box.Style is { } style)
        {
            cache.Set(element, style);
        }

        foreach (var child in box.Children)
        {
            SeedStaticStyles(child, cache);
        }
    }

    private bool KeepsStaticStyle(Element element, CascadeCache cache, double nowMs, out ComputedStyle staticStyle)
    {
        staticStyle = _style.Compute(element, context: null, cache);
        return ReferenceEquals(_style.Compositor.Compose(element, staticStyle, nowMs), staticStyle)
            && !_style.Compositor.AnimatesPseudoElement(element);
    }

    // Visits the elements BuildChildren and BuildElementInto compute a style
    // for: the flat tree children, where a display:none subtree, a replaced
    // element and a form control stop the descent, so it stops here too.
    private bool ChildrenKeepStaticStyle(Node parentNode, CascadeCache cache, double nowMs)
    {
        foreach (var child in FlatTree.Children(parentNode))
        {
            if (child is not Element element)
            {
                continue;
            }

            if (!KeepsStaticStyle(element, cache, nowMs, out var style))
            {
                return false;
            }

            var display = DisplayKeyword(style);
            if (display == "none")
            {
                continue;
            }

            if (display != "contents" && string.Equals(element.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
            {
                // The svg's drawing reads every descendant's style, though they have no boxes.
                if (!SvgDescendantsKeepStaticStyle(element, cache, nowMs))
                {
                    return false;
                }

                continue;
            }

            if (display != "contents"
                && (string.Equals(element.LocalName, "img", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(element.LocalName, "video", StringComparison.OrdinalIgnoreCase)
                    || element.LocalName == "audio"
                    || ReplacesControlChildren(element)))
            {
                continue;
            }

            if (!ChildrenKeepStaticStyle(element, cache, nowMs))
            {
                return false;
            }
        }

        return true;
    }

    private bool SvgDescendantsKeepStaticStyle(Element svg, CascadeCache cache, double nowMs)
    {
        foreach (var child in svg.Children)
        {
            if (!KeepsStaticStyle(child, cache, nowMs, out _) || !SvgDescendantsKeepStaticStyle(child, cache, nowMs))
            {
                return false;
            }
        }

        return true;
    }

    // CSS Flexbox §4 / Grid §6: the in-flow children of a flex or grid
    // container are *blockified* — an inline-level child computes its
    // display to the equivalent block-level box and becomes its own flex/
    // grid item. Without this an inline child (e.g. a nav's <a>) would be
    // merged with its siblings into a single anonymous block by
    // WrapInlinesInAnonymousBlocks, collapsing the whole row into one item.
    // blockifyChildren follows parentBox, not parentNode: the children of a
    // display:contents element land in its parent's box (CSS Display 3 §2.7).
    private void BuildChildren(Node parentNode, ComputedStyle parentStyle, Box.Box parentBox, bool blockifyChildren, CascadeCache cache)
    {
        // CSS Shadow 1 §4.1: boxes come from the flat tree, so a host builds
        // its shadow tree and a slot its assigned nodes.
        foreach (var child in FlatTree.Children(parentNode))
        {
            switch (child)
            {
                case Element element:
                    BuildElementInto(element, parentStyle, parentBox, blockifyChildren, cache);
                    break;
                case Starling.Dom.Text text:
                    var data = text.Data;
                    if (data.Length == 0)
                    {
                        continue;
                    }

                    var textBox = new TextBox(data, parentStyle) { TextNode = text };
                    if (_textMap is not null)
                    {
                        _textMap[text] = textBox;
                    }

                    parentBox.AppendChild(textBox);
                    break;
            }
        }
    }

    /// <summary>
    /// Build the box(es) for one element child and append them to
    /// <paramref name="parentBox"/>. Factored out of <see cref="BuildChildren"/>
    /// so the incremental path can rebuild a single element's subtree in
    /// isolation (<see cref="RebuildElementSubtree"/>).
    /// </summary>
    private void BuildElementInto(Element element, ComputedStyle? parentStyle, Box.Box parentBox, bool blockifyChildren, CascadeCache cache)
    {
        if (!ReferenceEquals(element, _buildingTopLayer) && IsInTopLayer(element))
        {
            return;
        }

        var elementStyle = Compute(element, cache);
        var display = DisplayKeyword(elementStyle);
        if (display == "none")
        {
            return;
        }

        if (ViewportOverflowPropagation.CanChangeSource(element) && element.OwnerDocument?.DocumentElement is { } root
            && ReferenceEquals(Propagation(root, cache).Source, element))
        {
            elementStyle = ViewportOverflowPropagation.UsedStyleOfSource(elementStyle);
        }

        var usesBefore = _counters.Uses;
        ApplyCounters(elementStyle, display);
        _counters.EnterChildren(element, elementStyle);
        try
        {
            BuildElementBoxes(element, elementStyle, display, parentBox, blockifyChildren, cache);
        }
        finally
        {
            _counters.ExitChildren();
            if (_counters.Uses != usesBefore)
            {
                _counterUsers?.Add(element);
            }
            else
            {
                _counterUsers?.Remove(element);
            }
        }
    }

    /// <summary>The viewport's overflow for the styles of this build.</summary>
    internal ViewportOverflowPropagation Propagation(Element root, CascadeCache cache)
        => _propagation ??= ViewportOverflowPropagation.Resolve(root, Compute(root, cache), element => Compute(element, cache));

    private void BuildElementBoxes(Element element, ComputedStyle elementStyle, string display, Box.Box parentBox, bool blockifyChildren, CascadeCache cache)
    {
        element.OwnerDocument?.NoteBoxBuilt(element);
        if (display == "contents")
        {
            // CSS Display 3 §2.5. The element contributes its pseudo-elements
            // to the parent box on either side of its children.
            var first = parentBox.Children.Count;
            AppendPseudoElement(element, elementStyle, parentBox, PseudoElement.Before, cache);
            BuildChildren(element, elementStyle, parentBox, blockifyChildren, cache);
            AppendPseudoElement(element, elementStyle, parentBox, PseudoElement.After, cache);
            for (var i = first; i < parentBox.Children.Count; i++)
            {
                parentBox.Children[i].ParentThroughContents = parentBox.Element;
            }

            if (elementStyle.Get(PropertyId.AnchorScope) is not CssKeyword { Name: "none" })
            {
                Position.PositionLayout.RecordContentsScope(parentBox, first, element, elementStyle);
            }
            return;
        }
        // CSS Content 3 §2. A single image replaces the principal box's
        // contents, including any ::before, ::after or intrinsic HTML source.
        if (ContentImage(elementStyle.Get(PropertyId.Content)) is { } replacement)
        {
            var imageBox = ContentImageBox(element, elementStyle, replacement);
            if (_elementMap is not null)
            {
                _elementMap[element] = imageBox;
            }
            parentBox.AppendChild(imageBox);
            return;
        }
        switch (ReplacedTag(element))
        {
            case "img":
                BuildImage(element, elementStyle, display, parentBox, blockifyChildren);
                return;
            case "svg":
                BuildSvg(element, elementStyle, parentBox, cache);
                return;
            case "object":
            case "iframe":
                BuildIframe(element, elementStyle, parentBox);
                return;
            case "video":
                BuildVideo(element, elementStyle, parentBox);
                return;
            case "audio":
                BuildAudio(element, elementStyle, parentBox);
                return;
            case "canvas":
                BuildCanvas(element, elementStyle, parentBox);
                return;
        }

        var boxStyle = elementStyle;
        if (element is { Namespace: Element.HtmlNamespace, LocalName: "button" } && TableBoxes.IsTableInternal(display))
        {
            // HTML §15.5.3: button layout uses a flow root, not a table part.
            display = "flow-root";
            boxStyle = elementStyle.WithOverrides(new Dictionary<PropertyId, CssValue>
            {
                [PropertyId.Display] = new CssKeyword(display),
            });
        }
        else if (display == "inline" && IsInlineLevelBox(display, elementStyle, blockifyChildren)
            && parentBox.Style is { } parentBoxStyle
            && ((elementStyle.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb")
                != ((parentBoxStyle.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb"))
        {
            // CSS Writing Modes 3 §3.2: an in-flow inline box whose writing
            // mode differs from its parent computes to inline-block.
            boxStyle = elementStyle.WithOverrides(new Dictionary<PropertyId, CssValue>
            {
                [PropertyId.Display] = new CssKeyword("inline-block"),
            });
        }
        Box.Box box = IsInlineLevelBox(display, elementStyle, blockifyChildren)
            ? new InlineBox(boxStyle, element)
            : new BlockBox(boxStyle, element);
        SetFirstTextRules(box, element, display);
        box.Hints = StackingContextResolver.Resolve(box, elementStyle);
        if (_elementMap is not null)
        {
            _elementMap[element] = box;
        }

        if (ScrollCandidates is { } candidates && BoxCoordinates.ScrollsContents(box, elementStyle))
        {
            candidates.Add(element);
        }

        parentBox.AppendChild(box);

        if (CssDisplay.IsListItem(display) && CreateListMarker(element, elementStyle) is { } marker)
        {
            box.AppendChild(marker);
        }

        // CSS Content 3 §2 — synthesize ::before before children.
        AppendPseudoElement(element, elementStyle, box, PseudoElement.Before, cache);
        if (ReplacesControlChildren(element))
        {
            AppendFormControlLabel(element, elementStyle, box);
        }
        else
        {
            BuildChildren(element, elementStyle, box, EstablishesFlexOrGridItems(elementStyle), cache);
        }
        // ::after after children.
        AppendPseudoElement(element, elementStyle, box, PseudoElement.After, cache);
        // <input> is a void element with no DOM children — synthesize a TextBox
        // from its value/placeholder so the search box and submit button labels
        // actually show up.
        if (string.Equals(element.LocalName, "input", StringComparison.OrdinalIgnoreCase))
        {
            AppendInputLabel(element, elementStyle, box);
        }
    }

    private void SetFirstTextRules(Box.Box box, Element element, string display)
    {
        if (display is not ("block" or "flow-root" or "list-item" or "flow-root list-item" or "inline-block" or "table-cell" or "table-caption")
            && !CssDisplay.IsInlineListRoot(display))
        {
            return;
        }
        var line = _style.HasFirstLineRules && _style.HasPseudoElementRule(element, PseudoElement.FirstLine, authorOnly: false);
        var letter = _style.HasFirstLetterRules && _style.HasPseudoElementRule(element, PseudoElement.FirstLetter, authorOnly: false);
        if (line || letter)
        {
            box.FirstTextRules = new Inline.FirstTextRules(_style, element, line, letter);
        }
    }

    /// <summary>
    /// Incremental reconciliation: rebuild the box subtree for a single
    /// <paramref name="element"/> whose style or content changed, re-cascading
    /// it and its descendants against <paramref name="parentStyle"/> (the
    /// element's parent's computed style). Returns the freshly built box, or
    /// null when the element produces no single box (<c>display:none</c> or
    /// <c>display:contents</c>) — the caller falls back to a full rebuild in that
    /// case, since the parent's box structure would change. Anonymous-block
    /// wrapping is applied to the rebuilt subtree so it matches a full build.
    /// <paramref name="cache"/> must hold no entry for the subtree; the
    /// subtree's new styles are added to it.
    /// </summary>
    public Box.Box? RebuildElementSubtree(Element element, ComputedStyle? parentStyle, bool blockifyParent, CascadeCache cache)
    {
        Box.Box? old = null;
        if (_elementMap?.TryGetValue(element, out old) == true && old!.IsInlineSplitPiece)
        {
            return null;
        }

        _style.PrecomputeTree(element, cache);
        SeedParentFontFrame(element, parentStyle, cache);
        // A scratch parent collects the build output; we only keep the single
        // child box (if exactly one was produced).
        var scratch = new BlockBox(parentStyle, element: null);
        BuildElementInto(element, parentStyle, scratch, blockifyParent, cache);

        if (scratch.Children.Count != 1)
        {
            return null; // none / contents / multi
        }

        var box = scratch.Children[0];
        // A table part's siblings and anonymous wrappers come from its
        // parent's fix-up, which only a build of the parent repeats.
        if (TableBoxes.IsTable(TableBoxes.Display(box)) || TableBoxes.IsTableInternal(TableBoxes.Display(box))
            || (old?.Parent is { } oldParent && TableBoxes.IsAnonymousTablePart(oldParent)))
        {
            return null;
        }

        if (box is InlineBox inline && NeedsInlineSplit(inline))
        {
            return null; // the split changes the parent's child list
        }

        WrapInlinesInAnonymousBlocks(box);
        box.Parent = null;
        return box;
    }

    /// <summary>
    /// Put <paramref name="newBox"/>, an element's rebuilt box at another box
    /// level, in place of <paramref name="oldBox"/> among
    /// <paramref name="parentBox"/>'s children and bucket them into anonymous
    /// blocks again, as a build of the parent would. The other children keep
    /// their boxes. Returns false, changing nothing, when the parent's
    /// children cannot be put back in document order.
    /// </summary>
    /// <remarks><paramref name="cache"/> must hold the current style of each
    /// of the parent's flat tree children that has no box.</remarks>
    public bool SpliceLevelChange(Box.Box parentBox, Box.Box oldBox, Box.Box newBox, CascadeCache cache)
    {
        if (parentBox.Element is not { } parentElement
            || parentBox.IsInlineSplitPiece
            || (IsNonAtomicInline(parentBox) && IsInFlowBlock(newBox))
            || TableBoxes.HasTableStructure(parentBox)
            || _elementMap is null
            || _textMap is null)
        {
            return false;
        }

        // The children before wrapping, which a build appends in order.
        var children = new List<Box.Box>(parentBox.Children.Count);
        foreach (var child in parentBox.Children)
        {
            children.AddRange(child.Kind == BoxKind.AnonymousBlock ? child.Children : [child]);
        }

        var index = children.IndexOf(oldBox);
        if (index < 0)
        {
            return false;
        }

        children[index] = newBox;
        var present = new HashSet<Box.Box>(ReferenceEqualityComparer.Instance);
        foreach (var child in children)
        {
            if (child.IsInlineSplitPiece)
            {
                return false;
            }

            present.Add(child);
        }

        // Wrapping dropped whitespace-only text runs between blocks, and a
        // level change can join such a run to inline content. Each text box
        // goes back after the box of its previous sibling, or else before the
        // box of its next one.
        var nodes = new List<Node>();
        foreach (var node in FlatTree.Children(parentElement))
        {
            nodes.Add(node);
        }

        var boxes = new Box.Box?[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            switch (nodes[i])
            {
                case Element element when _elementMap.TryGetValue(element, out var box) && present.Contains(box):
                    boxes[i] = box;
                    break;
                case Element element:
                    if (!cache.TryGet(element, out var style) || DisplayKeyword(style) != "none")
                    {
                        return false;
                    }

                    break;
                case Starling.Dom.Text { Data.Length: > 0 } text:
                    if (!_textMap.TryGetValue(text, out var textBox))
                    {
                        return false;
                    }

                    boxes[i] = textBox;
                    break;
            }
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            if (boxes[i] is not { } missing || present.Contains(missing))
            {
                continue;
            }

            var at = -1;
            for (var j = i - 1; j >= 0 && at < 0; j--)
            {
                at = boxes[j] is { } previous && present.Contains(previous) ? children.IndexOf(previous) + 1 : -1;
            }

            for (var j = i + 1; j < nodes.Count && at < 0; j++)
            {
                at = boxes[j] is { } next && present.Contains(next) ? children.IndexOf(next) : -1;
            }

            if (at < 0)
            {
                return false;
            }

            children.Insert(at, missing);
            present.Add(missing);
        }

        foreach (var child in parentBox.Children)
        {
            child.Parent = null;
        }

        oldBox.Parent = null;
        parentBox.Children.Clear();
        foreach (var child in children)
        {
            child.Parent = parentBox;
            parentBox.Children.Add(child);
        }

        WrapDirectChildrenForReconcile(parentBox);
        return true;
    }

    /// <summary>
    /// Incremental reconciliation of a structural change (plan §3a + §3b): rebuild
    /// <paramref name="parentBox"/>'s child list from <paramref name="parentElement"/>'s
    /// current DOM children, reusing each unchanged child's already-laid-out box
    /// subtree and building only the inserted/changed one, then re-bucketing the
    /// parent's direct child run (localized anonymous re-wrap). The parent's
    /// subtree is brought up to date in <paramref name="cache"/> first, so a child whose computed style shifted — e.g.
    /// a positional <c>:nth-child</c> selector firing as a sibling moved — is
    /// detected and rebuilt; only style-unchanged subtrees are reused, which keeps
    /// it sound for sibling/positional selectors. Returns false (asking the caller
    /// to fall back to a full rebuild) for a <c>display:contents</c> child, whose
    /// hoisting this localized path doesn't handle, and for a shadow host or a
    /// slot, whose boxes do not come from its DOM children.
    /// </summary>
    public bool SpliceChildren(Element parentElement, Box.Box parentBox, CascadeCache cache)
    {
        // A split inline's children are spread over several pieces and its
        // blocks sit in the enclosing block, so only a full build is sound.
        if (parentElement.ShadowRoot is not null
            || parentBox is ImageBox { ContentImage: not null }
            || parentBox is { Children: [ImageBox { ContentImage: not null, Element: null, GeneratedFor: null }] }
            || FlatTree.IsSlotElement(parentElement)
            || parentBox.IsInlineSplitPiece
            || TableBoxes.HasTableStructure(parentBox))
        {
            return false;
        }

        _style.PrecomputeTree(parentElement, cache);
        var blockify = EstablishesFlexOrGridItems(parentBox.Style);

        // The element boxes currently contributed by this parent's DOM children,
        // for pruning the ones whose nodes were removed.
        var oldElementBoxes = CollectChildElementBoxes(parentBox);
        var oldTextBoxes = CollectChildTextBoxes(parentBox);
        foreach (var old in oldElementBoxes)
        {
            if (old.IsInlineSplitPiece || (old.Element?.ParentNode is { } domParent && domParent != parentElement))
            {
                return false;
            }
        }

        var newChildren = new List<Box.Box>();
        var kept = new HashSet<Element>();

        for (var dom = parentElement.FirstChild; dom is not null; dom = dom.NextSibling)
        {
            switch (dom)
            {
                case Element el when IsInTopLayer(el):
                    break;
                case Element el:
                    var style = Compute(el, cache);
                    var display = DisplayKeyword(style);
                    if (display == "none")
                    {
                        continue;
                    }

                    if (display == "contents")
                    {
                        return false; // hoisting — fall back
                    }

                    kept.Add(el);
                    if (_elementMap is not null
                        && _elementMap.TryGetValue(el, out var existing)
                        && existing.Parent is not null
                        && SubtreeStylesUnchanged(existing, cache))
                    {
                        newChildren.Add(existing); // reuse the laid-out subtree
                    }
                    else
                    {
                        var boxes = BuildElementBoxes(el, parentBox.Style, blockify, cache);
                        if (boxes.Count != 1)
                        {
                            return false; // unexpected shape — fall back
                        }

                        newChildren.Add(boxes[0]);
                    }
                    break;
                case Starling.Dom.Text t:
                    if (t.Data.Length == 0)
                    {
                        continue;
                    }

                    if (_textMap is not null && _textMap.TryGetValue(t, out var tb) && tb.Text == t.Data)
                    {
                        newChildren.Add(tb);
                    }
                    else
                    {
                        var fresh = new TextBox(t.Data, parentBox.Style) { TextNode = t };
                        if (_textMap is not null)
                        {
                            _textMap[t] = fresh;
                        }

                        newChildren.Add(fresh);
                    }
                    break;
            }
        }

        // Prune the maps of removed subtrees so a later re-insert rebuilds fresh
        // (a detached node may have been mutated without a recorded batch entry).
        foreach (var old in oldElementBoxes)
        {
            if (old.Element is { } e && !kept.Contains(e))
            {
                PruneElementEntries(old);
            }
        }

        foreach (var old in oldTextBoxes)
        {
            if (old.TextNode is { } t && !ReferenceEquals(t.ParentNode, parentElement))
            {
                PruneTextEntry(old);
            }
        }

        if (IsNonAtomicInline(parentBox))
        {
            foreach (var c in newChildren)
            {
                if (IsInFlowBlock(c) || (c is InlineBox ib && NeedsInlineSplit(ib)))
                {
                    return false; // the parent itself now splits
                }
            }
        }

        // Generated boxes do not come from DOM children, so they carry over
        // in build order: marker, ::before, children, ::after. A recount
        // corrects any counter text they show.
        if (FindGenerated(parentBox, PseudoElement.Before) is { } before)
        {
            newChildren.Insert(0, before);
        }

        if (ExistingMarker(parentBox) is { } marker)
        {
            newChildren.Insert(0, marker);
        }

        if (FindGenerated(parentBox, PseudoElement.After) is { } after)
        {
            newChildren.Add(after);
        }

        parentBox.Children.Clear();
        foreach (var c in newChildren)
        {
            c.Parent = parentBox;
            parentBox.Children.Add(c);
        }
        WrapDirectChildrenForReconcile(parentBox);
        return true;
    }

    /// <summary>The marker among <paramref name="box"/>'s children: its first
    /// child, or the first child of its first anonymous block.</summary>
    internal static MarkerBox? ExistingMarker(Box.Box box) => box.Children switch
    {
        [MarkerBox marker, ..] => marker,
        [{ Kind: BoxKind.AnonymousBlock, Children: [MarkerBox marker, ..] }, ..] => marker,
        _ => null,
    };

    /// <summary>Build the box(es) one element child contributes, each with its
    /// subtree wrapped: 0 = <c>display:none</c>, 1 = a normal element box,
    /// &gt;1 = <c>display:contents</c> expansion.</summary>
    private List<Box.Box> BuildElementBoxes(Element el, ComputedStyle? parentStyle, bool blockify, CascadeCache cache)
    {
        var scratch = new BlockBox(parentStyle, element: null);
        BuildElementInto(el, parentStyle, scratch, blockify, cache);
        var result = new List<Box.Box>(scratch.Children.Count);
        foreach (var box in scratch.Children)
        {
            WrapInlinesInAnonymousBlocks(box);
            box.Parent = null;
            result.Add(box);
        }
        return result;
    }

    /// <summary>True when re-cascading every element in <paramref name="box"/>'s
    /// subtree yields styles equal to the boxes' current styles — i.e. nothing
    /// the structural change touched restyled this subtree, so it can be reused
    /// wholesale. The subtree's DOM is unchanged (only a sibling moved), so equal
    /// styles imply an equal subtree.</summary>
    private bool SubtreeStylesUnchanged(Box.Box box, CascadeCache cache)
    {
        if (box.Element is { } e && (box.Style is null || !box.Style.ValuesEqual(Compute(e, cache))))
        {
            return false;
        }

        foreach (var child in box.Children)
        {
            if (!SubtreeStylesUnchanged(child, cache))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The element boxes contributed by a parent's DOM children — its
    /// direct element-box children plus the element boxes nested one level inside
    /// its anonymous blocks (inline runs).</summary>
    private static List<Box.Box> CollectChildElementBoxes(Box.Box parentBox)
    {
        var list = new List<Box.Box>();
        foreach (var c in parentBox.Children)
        {
            if (c.Element is not null)
            {
                list.Add(c);
            }
            else if (c.Kind == BoxKind.AnonymousBlock)
            {
                foreach (var gc in c.Children)
                {
                    if (gc.Element is not null)
                    {
                        list.Add(gc);
                    }
                }
            }
        }
        return list;
    }

    // The text boxes a parent's DOM text children contribute, directly or through an anonymous block.
    private static List<TextBox> CollectChildTextBoxes(Box.Box parentBox)
    {
        var list = new List<TextBox>();
        foreach (var c in parentBox.Children)
        {
            if (c is TextBox text)
            {
                list.Add(text);
            }
            else if (c.Kind == BoxKind.AnonymousBlock)
            {
                list.AddRange(c.Children.OfType<TextBox>());
            }
        }

        return list;
    }

    private void PruneTextEntry(TextBox box)
    {
        if (_textMap is not null && box.TextNode is { } t && _textMap.TryGetValue(t, out var mapped) && ReferenceEquals(mapped, box))
        {
            _textMap.Remove(t);
        }
    }

    private void PruneElementEntries(Box.Box box)
    {
        if (_elementMap is null)
        {
            return;
        }

        if (box.Element is { } e)
        {
            _elementMap.Remove(e);
            _counterUsers?.Remove(e);
        }

        if (box is TextBox text)
        {
            PruneTextEntry(text);
        }

        foreach (var child in box.Children)
        {
            PruneElementEntries(child);
        }
    }

    /// <summary>
    /// CSS 2.2 §9.2.1.1: when a block container has both block and inline
    /// children, runs of consecutive inline children are wrapped in anonymous
    /// block boxes so block layout sees a uniform list of blocks.
    /// </summary>
    /// <remarks>
    /// An <c>inline-block</c> establishes its own block formatting context
    /// (CSS 2.1 §10.1). When an inline-block has mixed block + inline
    /// children, we apply the same anonymous-block wrapping so the BFC sub-pass
    /// sees a uniform list of blocks. Inline boxes that contain only inline
    /// content are left alone — they continue to flatten into the parent IFC.
    /// </remarks>
    private static void WrapInlinesInAnonymousBlocks(Box.Box parent)
    {
        // Text and Replaced boxes have no children worth recursing into.
        if (parent.Kind == BoxKind.Text || parent.Kind == BoxKind.Replaced)
        {
            return;
        }

        // CSS 2.1 §17.2.1: table parts get their required parents and
        // children before inline runs are bucketed.
        TableBoxes.Fix(parent);

        // Bucket this level's inline runs (unless the node flattens into the
        // enclosing IFC), then descend. An anonymous block never re-buckets its
        // own children but is still descended through, because it may host an
        // inline-block with mixed children that needs its own wrapping.
        if (ShouldWrapDirectChildren(parent))
        {
            WrapDirectChildren(parent);
        }

        foreach (var child in parent.Children)
        {
            WrapInlinesInAnonymousBlocks(child);
        }
    }

    /// <summary>
    /// Whether <paramref name="parent"/>'s direct children need anonymous-block
    /// bucketing. Anonymous blocks, and inline boxes with no block-level child
    /// (and not establishing a flex/grid context), flatten into the enclosing
    /// inline formatting context and are left as-is.
    /// </summary>
    private static bool ShouldWrapDirectChildren(Box.Box parent)
    {
        if (parent.Kind is BoxKind.Text or BoxKind.Replaced or BoxKind.AnonymousBlock)
        {
            return false;
        }
        // An inline-flex / inline-grid box establishes a flex/grid context, so
        // its raw text/inline runs must still be wrapped into anonymous items —
        // otherwise a bare TextBox becomes a flex item the formatting context
        // can't lay out (the text silently vanishes). A plain inline never
        // wraps: the enclosing block splits it around its block children.
        if (parent.Kind == BoxKind.Inline && !EstablishesFlexOrGridItems(parent.Style))
        {
            return !IsNonAtomicInline(parent) && (HasBlockLevelChild(parent) || HasInlineChildToSplit(parent));
        }

        return true;
    }

    /// <summary>
    /// Bucket <paramref name="parent"/>'s direct inline runs (inline / text /
    /// replaced boxes) into anonymous block boxes so the block formatting
    /// context sees a uniform list of block-level children (CSS 2.2 §9.2.1.1).
    /// Does <em>not</em> recurse — shared by the full wrap pass and the
    /// incremental localized re-wrap (§3b), where the children are already
    /// wrapped internally.
    /// </summary>
    private static void WrapDirectChildren(Box.Box parent)
    {
        SplitInlinesAroundBlocks(parent);
        var newChildren = new List<Box.Box>();
        AnonymousBlockBox? bucket = null;
        // Flex and grid items are blockified, so no out-of-flow child joins an item.
        var inlineContext = !EstablishesFlexOrGridItems(parent.Style);
        foreach (var child in parent.Children)
        {
            // A replaced child of a flex/grid container is an item itself; only
            // contiguous text runs share an anonymous item (CSS Flexbox §4,
            // CSS Grid 2 §6).
            // Floats and positioned boxes can share a line with inline content.
            // FlushBucket leaves standalone block-level boxes in block flow.
            var isInline = child.Kind is BoxKind.Inline or BoxKind.Text
                || (inlineContext && ((child.Kind == BoxKind.Replaced && !IsInFlowBlock(child)) || Block.BlockLayout.IsInlineLevelOutOfFlow(child)
                    || (bucket is not null && (IsFloatBox(child) || IsBlockLevelOutOfFlow(child)))));
            if (isInline)
            {
                // An anonymous wrapper inherits only inherited (text) properties
                // from its parent; non-inherited props reset to initial. Passing
                // the parent style verbatim would leak width/flex/box-model onto
                // the wrapper — e.g. a flex container's width:100% becoming the
                // anonymous item's flex-basis, ballooning it (CSS 2.1 §9.2.1.1).
                bucket ??= new AnonymousBlockBox(parent.Style?.ForAnonymousChild());
                child.Parent = bucket;
                bucket.Children.Add(child);
            }
            else
            {
                FlushBucket(bucket, newChildren, parent);
                bucket = null;
                newChildren.Add(child);
                child.Parent = parent;
            }
        }

        FlushBucket(bucket, newChildren, parent);

        parent.Children.Clear();
        parent.Children.AddRange(newChildren);
    }

    /// <summary>Localized anonymous re-wrap (plan §3b): re-bucket only
    /// <paramref name="parent"/>'s direct child run, without recursing into the
    /// children (which the incremental splice has already wrapped internally,
    /// whether freshly built or reused).</summary>
    private static void WrapDirectChildrenForReconcile(Box.Box parent)
    {
        if (ShouldWrapDirectChildren(parent))
        {
            WrapDirectChildren(parent);
        }
    }

    /// <summary>
    /// CSS 2.1 §9.2.1.1: an inline box that contains an in-flow block-level
    /// box is broken around it. Replaces each such child of
    /// <paramref name="parent"/> with its inline pieces and the blocks
    /// between them, so the blocks join the block flow of
    /// <paramref name="parent"/> and the pieces keep the inline's style.
    /// </summary>
    private static void SplitInlinesAroundBlocks(Box.Box parent)
    {
        if (!HasInlineChildToSplit(parent))
        {
            return;
        }

        var children = parent.Children.ToList();
        parent.Children.Clear();
        foreach (var child in children)
        {
            if (child is InlineBox inline && NeedsInlineSplit(inline))
            {
                foreach (var part in SplitInline(inline))
                {
                    parent.AppendChild(part);
                }
            }
            else
            {
                parent.AppendChild(child);
            }
        }
    }

    /// <summary>The pieces of <paramref name="inline"/> and the in-flow
    /// blocks between them, in order. Pieces that would hold only collapsible
    /// white space are dropped: their line box would be empty. The first piece
    /// stays, without children, when no other piece does.</summary>
    private static List<Box.Box> SplitInline(InlineBox inline)
    {
        var parts = new List<Box.Box>();
        var children = inline.Children.ToList();
        inline.Children.Clear();
        inline.IsInlineSplitPiece = true;
        InlineBox? piece = null;
        var pieceCount = 0;

        foreach (var child in children)
        {
            var hoisted = child is InlineBox nested && NeedsInlineSplit(nested)
                ? SplitInline(nested)
                : [child];
            foreach (var part in hoisted)
            {
                if (IsInFlowBlock(part))
                {
                    FlushPiece(piece, parts);
                    piece = null;
                    part.IsBlockInInline = true;
                    parts.Add(part);
                }
                else
                {
                    piece ??= NewPiece(inline, pieceCount++);
                    piece.AppendChild(part);
                }
            }
        }

        FlushPiece(piece, parts);
        if (inline.Element is not null && !HasPieceOf(inline, parts))
        {
            // Every piece was dropped. The element keeps its first, now empty,
            // box so geometry reads and hit tests can still find it.
            inline.Children.Clear();
            parts.Insert(0, inline);
            return parts;
        }

        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i] is InlineBox { IsInlineSplitPiece: true } fragment)
            {
                fragment.StartsInline = i == 0;
                fragment.EndsInline = i == parts.Count - 1;
            }
        }

        return parts;

        static bool HasPieceOf(InlineBox inline, List<Box.Box> parts)
        {
            foreach (var part in parts)
            {
                if (part is InlineBox { IsInlineSplitPiece: true } piece && ReferenceEquals(piece.Element, inline.Element))
                {
                    return true;
                }
            }

            return false;
        }

        static InlineBox NewPiece(InlineBox inline, int index)
            => index == 0 ? inline : new InlineBox(inline.Style, inline.Element) { Hints = inline.Hints, IsInlineSplitPiece = true };

        static void FlushPiece(InlineBox? piece, List<Box.Box> parts)
        {
            if (piece is not null && !IsCollapsibleWhitespaceOnly(piece.Children))
            {
                parts.Add(piece);
            }
        }
    }

    private static bool HasInlineChildToSplit(Box.Box parent)
    {
        foreach (var child in parent.Children)
        {
            if (child is InlineBox inline && NeedsInlineSplit(inline))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="inline"/> is a plain inline with an
    /// in-flow block-level descendant reached through plain inlines only.
    /// Floats and absolutely positioned boxes do not split it.</summary>
    private static bool NeedsInlineSplit(InlineBox inline)
    {
        if (!IsNonAtomicInline(inline))
        {
            return false;
        }

        foreach (var child in inline.Children)
        {
            if (IsInFlowBlock(child) || (child is InlineBox nested && NeedsInlineSplit(nested)))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsNonAtomicInline(Box.Box box)
        => box is InlineBox && !box.IsFormWidget && box.Style is { } style && IsInlineFlowOrRuby(DisplayKeyword(style));

    private static bool IsInlineFlowOrRuby(string display)
        => display is "inline" or "ruby" or "ruby-base" or "ruby-text" or "ruby-base-container" or "ruby-text-container"
            || CssDisplay.IsInlineListItem(display);

    /// <summary>True for an in-flow, non-floating block container or
    /// block-level replaced box, such as <c>&lt;img style="display:block"&gt;</c>
    /// (CSS 2.2 §9.2.1).</summary>
    private static bool IsInFlowBlock(Box.Box box)
        => (box.Kind == BoxKind.BlockContainer || (box.Kind == BoxKind.Replaced && box.Style is { } style && IsBlockLevelDisplay(DisplayKeyword(style))))
            && !Block.BlockLayout.IsOutOfFlow(box.Style)
            && box.Style?.Get(PropertyId.Float) is not CssKeyword { Name: "left" or "right" };

    private static bool HasBlockLevelChild(Box.Box parent)
    {
        foreach (var child in parent.Children)
        {
            if ((child.Kind is BoxKind.BlockContainer or BoxKind.AnonymousBlock && !Block.BlockLayout.IsInlineLevelOutOfFlow(child))
                || (child.Kind == BoxKind.Replaced && IsInFlowBlock(child)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Append a finished anonymous-block bucket to <paramref name="newChildren"/>,
    /// unless it holds only collapsible whitespace. CSS 2.2 §9.2.2.1: an anonymous
    /// block that would contain only whitespace which subsequently collapses away
    /// is not generated — so the newlines/indentation between block-level siblings
    /// (e.g. between stacked <c>&lt;p&gt;</c>s) don't each become a line-height-tall
    /// box that bloats vertical spacing and breaks adjacent-margin collapse.
    /// </summary>
    private static void FlushBucket(AnonymousBlockBox? bucket, List<Box.Box> newChildren, Box.Box parent)
    {
        if (bucket is null || bucket.Children.Count == 0)
        {
            return;
        }

        if (IsCollapsibleWhitespaceOnly(bucket.Children))
        {
            return;
        }

        if (bucket.Children.TrueForAll(c => IsFloatBox(c) || IsBlockLevelOutOfFlow(c) || IsCollapsibleWhitespaceOnly([c])))
        {
            foreach (var child in bucket.Children)
            {
                if (IsFloatBox(child) || IsBlockLevelOutOfFlow(child))
                {
                    child.Parent = parent;
                    newChildren.Add(child);
                }
            }

            return;
        }

        bucket.Parent = parent;
        newChildren.Add(bucket);
    }

    private static readonly SearchValues<char> CollapsibleWhiteSpace = SearchValues.Create(" \t\n\r");

    private static bool IsCollapsibleWhitespaceOnly(List<Box.Box> children)
    {
        foreach (var child in children)
        {
            if (child is not TextBox text || text.IsControlValue || !IsCollapsibleWhitespace(text.Text, text.Style))
            {
                return false;
            }
        }
        return true;
    }

    // CSS Text 3 §4.1: only space, tab and segment breaks collapse; a no-break space is content.
    private static bool IsCollapsibleWhitespace(string text, ComputedStyle? style)
        => !text.AsSpan().ContainsAnyExcept(CollapsibleWhiteSpace)
            && style?.Get(PropertyId.WhiteSpaceCollapse) is not CssKeyword { Name: "preserve" or "preserve-breaks" or "preserve-spaces" or "break-spaces" };

    // Text shares its parent’s style but cannot itself float or be positioned.
    private static bool IsBlockLevelOutOfFlow(Box.Box box)
        => box is not TextBox && Block.BlockLayout.IsOutOfFlow(box.Style) && !Block.BlockLayout.IsInlineLevelOutOfFlow(box);

    private static bool IsFloatBox(Box.Box box) => box is not TextBox && Block.BlockLayout.IsFloat(box.Style);

    private static bool IsBlockLevelDisplay(string display)
        => display is not ("none" or "contents") && !IsInlineFlowOrRuby(display)
            && !display.StartsWith("inline", StringComparison.Ordinal);

    private static readonly FrozenSet<string> ReplacedTags =
        new[] { "img", "svg", "iframe", "video", "canvas" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static string? ReplacedTag(Element element)
    {
        if (HtmlImageElements.IsImageButton(element) && !HtmlImageElements.IsBroken(element)
            && element.GetAttributeNS(null, "src") is { Length: > 0 })
        {
            return "img";
        }

        if (element.ShowsEmbeddedDocument || HtmlEmbeddedImages.Current(element) is not null)
        {
            return "object";
        }
        if (element.LocalName == "audio")
        {
            return "audio";
        }

        return ReplacedTags.TryGetValue(element.LocalName, out var tag) ? tag : null;
    }

    // CSS Display 3 §2.7: flex/grid items, floats and out-of-flow boxes are blockified.
    internal static bool IsInlineLevelBox(string display, ComputedStyle style, bool blockifyChildren)
        => (IsInlineFlowOrRuby(display) || CssDisplay.IsInlineListRoot(display)
            || display is "inline-block" or "inline-flex" or "inline-grid" or "inline-grid-lanes")
            && !blockifyChildren && !Block.BlockLayout.IsOutOfFlow(style) && !Block.BlockLayout.IsFloat(style);

    private static string DisplayKeyword(ComputedStyle style)
        => style.Get(PropertyId.Display) is CssKeyword k ? k.Name.ToLowerInvariant() : "inline";

    /// <summary>
    /// True when <paramref name="style"/> establishes a flex or grid formatting
    /// context, whose in-flow children become blockified flex/grid items.
    /// </summary>
    internal static bool EstablishesFlexOrGridItems(ComputedStyle? style)
        => Block.BlockLayout.IsFlexContainer(style) || Block.BlockLayout.IsGridContainer(style);

    /// <summary>
    /// Build an <c>&lt;img&gt;</c> as an <see cref="ImageBox"/> when the
    /// resolver has decoded bytes for it; otherwise degrade to a
    /// <see cref="TextBox"/> carrying the <c>alt</c> (or <c>aria-label</c> /
    /// <c>title</c>) attribute when present. The HTML spec calls this the
    /// "missing image" rendering: nothing if alt="" was explicitly authored,
    /// otherwise show the alternative text.
    /// </summary>
    private void BuildImage(Element img, ComputedStyle style, string display, Box.Box parentBox, bool blockifyChildren)
    {
        if (_images.TryResolve(img, out var resolved))
        {
            AppendReplaced(img, style, parentBox, resolved);
            return;
        }

        var loading = HtmlImageElements.HasRequests(img) && !HtmlImageElements.IsBroken(img);
        var label = loading ? string.Empty : AccessibleName(img);
        if (label.Length == 0 || !IsBlockLevelDisplay(display) && !img.HasAttribute("alt")
            && ParseDimensionAttribute(img.GetAttribute("width")) is not null
            && ParseDimensionAttribute(img.GetAttribute("height")) is not null)
        {
            // HTML §15.4.4. An empty image still has a replaced box. Each
            // unspecified dimension is zero unless CSS supplies a ratio.
            var empty = new ImageBox(style, img, 0, 0, source: null, NaturalDimensions.None);
            empty.Hints = StackingContextResolver.Resolve(empty, style);
            if (_elementMap is not null)
            {
                _elementMap[img] = empty;
            }

            parentBox.AppendChild(empty);
            return;
        }

        if (IsBlockLevelDisplay(display))
        {
            // HTML §15.4.2: a block-level image that did not load keeps a box
            // holding its alt text. The cascade maps its width and height
            // attributes (HTML §15.4.3).
            var box = new BlockBox(style, img);
            box.Hints = StackingContextResolver.Resolve(box, style);
            if (_elementMap is not null)
            {
                _elementMap[img] = box;
            }

            parentBox.AppendChild(box);
            box.AppendChild(new TextBox(label, style));
            return;
        }

        // HTML §15.4.2: an image that represents text is a non-replaced
        // phrasing element whose content is the text.
        Box.Box textBox = IsInlineLevelBox(display, style, blockifyChildren)
            ? new InlineBox(style, img)
            : new BlockBox(style, img);
        textBox.Hints = StackingContextResolver.Resolve(textBox, style);
        if (_elementMap is not null)
        {
            _elementMap[img] = textBox;
        }

        parentBox.AppendChild(textBox);
        textBox.AppendChild(new TextBox(label, style));
    }

    /// <summary>
    /// Build an <c>&lt;iframe&gt;</c> as a replaced box: the child document's
    /// raster when the resolver made one, else an empty box with no natural
    /// ratio whose size is its <c>width</c> and <c>height</c> attributes,
    /// 300x150 by default (HTML §15.4.1, §15.4.3).
    /// </summary>
    private void BuildIframe(Element iframe, ComputedStyle style, Box.Box parentBox)
    {
        if (_images.TryResolve(iframe, out var frame))
        {
            AppendReplaced(iframe, style, parentBox, frame);
            return;
        }

        var width = ParseDimensionAttribute(iframe.GetAttribute("width")) ?? 300;
        var height = ParseDimensionAttribute(iframe.GetAttribute("height")) ?? 150;
        var natural = NaturalDimensions.None;
        if (HtmlEmbeddedImages.SvgDimensions(iframe) is { } svg)
        {
            (width, height, natural) = NaturalBoxSize(svg);
        }
        var box = new ImageBox(style, iframe, width, height, source: null, natural);
        box.Hints = StackingContextResolver.Resolve(box, style);
        if (_elementMap is not null)
        {
            _elementMap[iframe] = box;
        }

        parentBox.AppendChild(box);
    }

    private static BackgroundImage? ContentImage(CssValue value)
    {
        // The slash introduces alternative text, outside the image itself.
        if (value is CssValueList { Values: [var first, CssKeyword { Name: "/" }, ..] })
        {
            value = first;
        }
        if (value is CssUrl url)
        {
            return new BackgroundImage.Url(url.Value, 1);
        }
        return value is CssFunctionValue or CssGradient && CssBackground.ParseImages(value) is [not BackgroundImage.None and var image]
            ? image : null;
    }

    private ImageBox ContentImageBox(Element? element, ComputedStyle style, BackgroundImage image, double? symbolSize = null)
    {
        image = SelectContentImage(image);
        var natural = ContentImageSize(image, out var source, symbolSize ?? DefaultObjectWidth, symbolSize ?? DefaultObjectHeight);
        if (source is null && image is BackgroundImage.Url or BackgroundImage.None)
        {
            // A pending or unavailable URL still suppresses the DOM children.
            natural = NaturalSize.Partial(0, 0, null);
        }

        var (width, height, dimensions) = NaturalBoxSize(natural);
        if (symbolSize is { } em)
        {
            // CSS Counter Styles 3 §3.8. The default object size of
            // an inline image symbol is a one-em square.
            (width, height) = natural.Concrete(em, em);
        }
        var box = new ImageBox(style, element, width, height, source, dimensions) { ContentImage = image };
        box.Hints = StackingContextResolver.Resolve(box, style);
        return box;
    }

    private BackgroundImage SelectContentImage(BackgroundImage image)
        => image is BackgroundImage.ImageSet set
            ? _images.SelectImageSetOption(set.Options) ?? BackgroundImage.None.Instance
            : image;

    private NaturalSize ContentImageSize(BackgroundImage image, out ImageSource? source,
        double defaultWidth = DefaultObjectWidth, double defaultHeight = DefaultObjectHeight)
    {
        source = null;
        if (image is BackgroundImage.Url { Value.Length: > 0, Resolution: > 0 } url
            && _images.TryResolveUrl(url.Value, out var decoded))
        {
            source = decoded;
            var size = decoded.Natural;
            return NaturalSize.Partial(size.Width / url.Resolution, size.Height / url.Resolution, size.Ratio);
        }
        if (image is not BackgroundImage.CrossFade fade)
        {
            return default;
        }

        // CSS Images 4 §2.6.2. Use the same weighted dimensions as paint.
        var count = fade.Parts.Count;
        Span<double> sizes = count <= 16 ? stackalloc double[count * 3] : new double[checked(count * 3)];
        for (var i = 0; i < count; i++)
        {
            var part = fade.Parts[i];
            var natural = ContentImageSize(SelectContentImage(part.Image), out _, defaultWidth, defaultHeight);
            var (width, height) = natural == default
                ? (double.NaN, double.NaN) : natural.Concrete(defaultWidth, defaultHeight);
            sizes[i * 3] = part.Weight;
            sizes[i * 3 + 1] = width;
            sizes[i * 3 + 2] = height;
        }
        return CssBackground.CrossFadeSize(sizes);
    }

    private void AppendReplaced(Element element, ComputedStyle style, Box.Box parentBox, ResolvedImage resolved)
    {
        var (width, height, natural) = ResolveImageSize(element, resolved);
        var box = new ImageBox(style, element, width, height, resolved.Source, natural);
        // Replaced elements establish stacking contexts like any other element.
        box.Hints = StackingContextResolver.Resolve(box, style);
        if (_elementMap is not null)
        {
            _elementMap[element] = box;
        }

        parentBox.AppendChild(box);
    }

    /// <summary>
    /// Build a <c>&lt;video&gt;</c> as a replaced <see cref="ImageBox"/> whose
    /// source is its poster (HTML §4.8.9, §15.4.1). Paint draws the video frame
    /// instead when the element shows one. The natural size is the video's once
    /// its metadata loads, else the poster's. Its children are source selection
    /// and fallback content, so they get no boxes. Without either the box has
    /// no natural size or ratio: an absent <c>width</c>/<c>height</c> attribute
    /// takes the 300x150 default object size per axis.
    /// </summary>
    private void BuildVideo(Element video, ComputedStyle style, Box.Box parentBox)
    {
        ImageBox box;
        var hasPoster = _images.TryResolve(video, out var poster);
        if (HtmlMediaElements.MediaOf(video) is { VideoWidth: > 0 and var videoWidth, VideoHeight: > 0 and var videoHeight })
        {
            box = new ImageBox(style, video, videoWidth, videoHeight, hasPoster ? poster.Source : null, NaturalDimensions.Size);
        }
        else if (hasPoster)
        {
            var (width, height, natural) = ResolveImageSize(video, poster);
            box = new ImageBox(style, video, width, height, poster.Source, natural);
        }
        else
        {
            // The cascade maps the width and height attributes (HTML §15.4.3).
            box = new ImageBox(style, video, DefaultObjectWidth, DefaultObjectHeight, source: null, NaturalDimensions.None);
        }

        box.Hints = StackingContextResolver.Resolve(box, style);
        if (_elementMap is not null)
        {
            _elementMap[video] = box;
        }

        parentBox.AppendChild(box);
    }

    /// <summary>
    /// Build an <c>&lt;audio controls&gt;</c> as a replaced box for its control bar (HTML §15.4.1).
    /// It has no natural size or ratio, so each auto axis takes Chrome's 300x54 control size.
    /// Its children are source selection and fallback content, so they get no boxes.
    /// </summary>
    private void BuildAudio(Element audio, ComputedStyle style, Box.Box parentBox)
    {
        var box = new ImageBox(style, audio, DefaultObjectWidth, AudioControlsHeight, source: null, NaturalDimensions.None);
        box.Hints = StackingContextResolver.Resolve(box, style);
        if (_elementMap is not null)
        {
            _elementMap[audio] = box;
        }

        parentBox.AppendChild(box);
    }

    /// <summary>
    /// Build a <c>&lt;canvas&gt;</c> as a replaced <see cref="ImageBox"/> whose
    /// natural size is its bitmap size (HTML §4.12.5). Paint reads its bitmap from the
    /// element's context. Its children are fallback content, so they get no boxes.
    /// </summary>
    private void BuildCanvas(Element canvas, ComputedStyle style, Box.Box parentBox)
    {
        var (width, height) = CanvasElements.ContextOf(canvas)?.OutputSize ?? CanvasElements.AttributeSize(canvas);
        var box = new ImageBox(style, canvas, width, height, source: null,
            width == 0 || height == 0 ? NaturalDimensions.None : NaturalDimensions.Size);
        box.Hints = StackingContextResolver.Resolve(box, style);
        if (_elementMap is not null)
        {
            _elementMap[canvas] = box;
        }

        parentBox.AppendChild(box);
    }

    /// <summary>
    /// Build an inline <c>&lt;svg&gt;</c>. We rasterize it through the image
    /// resolver (which serializes the subtree and runs the managed SVG
    /// rasterizer) and place the result as a replaced <see cref="ImageBox"/>,
    /// so the box is sized by the same CSS width/height path as <c>&lt;img&gt;</c>
    /// (e.g. a <c>width:16px</c> icon). <c>currentColor</c> resolves against the
    /// element's computed <c>color</c> so a <c>stroke="currentColor"</c> icon
    /// picks up the surrounding text color.
    /// <para>
    /// When the resolver can't render the SVG (no renderer wired, or no drawable
    /// geometry) we keep accessibility-driven content visible by degrading to the
    /// element's accessible name — so a labelled icon like Google's logo
    /// (<c>&lt;svg aria-label="Google"&gt;</c>) still surfaces the word "Google"
    /// rather than vanishing.
    /// </para>
    /// </summary>
    private void BuildSvg(Element svg, ComputedStyle style, Box.Box parentBox, CascadeCache cache)
    {
        if (_images.TryResolveInlineSvg(svg, el => Compute(el, cache), out var resolved))
        {
            // SVG 2 §8.2: a viewBox-only svg has a ratio but no natural size,
            // so CSS decides its used size.
            var (width, height, natural) = ResolveImageSize(svg, resolved);
            var svgBox = new ImageBox(style, svg, width, height, resolved.Source, natural);
            svgBox.Hints = StackingContextResolver.Resolve(svgBox, style);
            if (_elementMap is not null)
            {
                _elementMap[svg] = svgBox;
            }

            parentBox.AppendChild(svgBox);
            return;
        }

        var label = AccessibleName(svg);
        if (string.IsNullOrEmpty(label))
        {
            return;
        }
        // Inline the label; the surrounding context controls block/inline
        // flow on the parent.
        parentBox.AppendChild(new TextBox(label, style));
    }

    /// <summary>
    /// The element's accessible name, in priority order: <c>aria-label</c>,
    /// then <c>alt</c> (for <c>&lt;img&gt;</c>), then <c>title</c>. Returns
    /// the empty string when no candidate is set.
    /// </summary>
    private static string AccessibleName(Element element)
    {
        var aria = element.GetAttribute("aria-label");
        if (!string.IsNullOrEmpty(aria))
        {
            return aria;
        }

        var alt = element.GetAttribute("alt");
        if (!string.IsNullOrEmpty(alt))
        {
            return alt;
        }

        var title = element.GetAttribute("title");
        if (!string.IsNullOrEmpty(title))
        {
            return title;
        }

        return string.Empty;
    }

    /// <summary>
    /// The natural size of a replaced box. The cascade maps an HTML element's
    /// <c>width</c> and <c>height</c> attributes (HTML §15.4.3), so only an
    /// <c>&lt;svg&gt;</c>'s attributes override its natural dimensions here,
    /// with a missing axis following the ratio.
    /// </summary>
    private static (double Width, double Height, NaturalDimensions Natural) ResolveImageSize(Element img, ResolvedImage resolved)
    {
        if (img.Namespace == Element.HtmlNamespace)
        {
            return NaturalBoxSize(resolved.Natural);
        }

        var attrW = Dom.Svg.SvgViewport.AbsoluteLength(img.GetAttribute("width"));
        var attrH = Dom.Svg.SvgViewport.AbsoluteLength(img.GetAttribute("height"));
        var natural = resolved.Natural;
        if (attrW is >= 0 && attrH is >= 0)
        {
            return NaturalBoxSize(NaturalSize.Partial(attrW, attrH, natural.Ratio));
        }

        if (attrW is >= 0 and { } onlyW)
        {
            return natural.Ratio is { } r
                ? (onlyW, onlyW / r, NaturalDimensions.Size)
                : (onlyW, natural.Height ?? DefaultObjectHeight, NaturalDimensions.None);
        }

        if (attrH is >= 0 and { } onlyH)
        {
            return natural.Ratio is { } r
                ? (onlyH * r, onlyH, NaturalDimensions.Size)
                : (natural.Width ?? DefaultObjectWidth, onlyH, NaturalDimensions.None);
        }

        return NaturalBoxSize(natural);
    }

    private const double DefaultObjectWidth = 300;
    private const double DefaultObjectHeight = 150;
    private const double AudioControlsHeight = 54;

    /// <summary>
    /// An <see cref="ImageBox"/>'s intrinsic size for natural dimensions. A
    /// missing dimension follows the ratio. An image with a ratio but no size
    /// carries its contain fit in the 300 x 150 default object size, which
    /// keeps the ratio; one without a ratio carries the default per axis.
    /// </summary>
    private static (double Width, double Height, NaturalDimensions Natural) NaturalBoxSize(NaturalSize natural)
    {
        var (width, height) = natural.Concrete(DefaultObjectWidth, DefaultObjectHeight);
        if (height == 0 && natural.Ratio is { } ratio)
        {
            height = width / ratio;
        }

        var sized = natural switch
        {
            { Ratio: null } => NaturalDimensions.None,
            { Width: null, Height: null } => NaturalDimensions.RatioOnly,
            _ => NaturalDimensions.Size,
        };
        return (width, height, sized);
    }

    private void AppendInputLabel(Element input, ComputedStyle style, Box.Box box)
    {
        var type = HtmlFormControls.InputType(input);
        if (type == "image")
        {
            // An unavailable image button is a submit button labelled by alt.
            var label = input.GetAttributeNS(null, "alt") is { Length: > 0 } alt ? alt : "Submit";
            box.AppendChild(new TextBox(label, style));
            return;
        }

        // Controls whose label isn't text content (checkbox/radio glyph, file
        // picker, hidden) get no synthetic text.
        if (type is "checkbox" or "radio" or "file" or "hidden" or "color" or "range")
        {
            return;
        }

        // The live IDL value (typed text / scripted assignment) shadows the
        // `value` content attribute once the field has been edited; until then
        // the attribute supplies the initial value.
        if (HtmlFormControls.IsTextControl(input))
        {
            AppendControlValue(input, style, box);
            return;
        }

        if (type is "date" or "month" or "week" or "time" or "datetime-local")
        {
            var current = HtmlFormControls.Value(input);
            var fields = current.Length > 0 ? current : EmptyCalendarFields(input, type);
            box.AppendChild(new TextBox(fields, style));
            return;
        }

        // Only a missing value requests the default caption.
        var caption = input.GetAttributeNS(null, "value") ?? type switch
        {
            "submit" => "Submit",
            "reset" => "Reset",
            _ => null,
        };
        if (!string.IsNullOrEmpty(caption))
        {
            box.AppendChild(new TextBox(caption, style));
        }
    }

    private static string EmptyCalendarFields(Element input, string type)
    {
        // Keep the field order of the serialized value when no locale-specific
        // picker is available. Time steps and the step base use milliseconds.
        if (type is "time" or "datetime-local")
        {
            var step = HtmlInputTypes.AllowedStep(input, type) ?? 60000;
            var origin = HtmlInputTypes.StepBase(input, type);
            var clock = step % 1000 != 0 || origin % 1000 != 0 ? "--:--:--.---"
                : step % 60000 != 0 || origin % 60000 != 0 ? "--:--:--" : "--:--";
            return type == "time" ? clock : "yyyy-mm-dd " + clock;
        }

        return type switch
        {
            "month" => "yyyy-mm",
            "week" => "yyyy-W--",
            _ => "yyyy-mm-dd",
        };
    }

    // Textareas and drop-downs draw a label. Gauges depict their value.
    // List boxes instead lay out their options as rows.
    internal static bool ReplacesControlChildren(Element element)
        => element.Namespace == Element.HtmlNamespace
            && (element.LocalName is "textarea" or "meter" or "progress"
                || (element.LocalName == "select" && !HtmlFormControls.IsListBox(element)));

    private void AppendFormControlLabel(Element element, ComputedStyle style, Box.Box box)
    {
        if (element.LocalName is "meter" or "progress")
        {
            return;
        }

        if (element.LocalName == "select")
        {
            var label = SelectedOptionLabel(element);
            if (!string.IsNullOrEmpty(label))
            {
                box.AppendChild(new TextBox(label, style));
            }

            return;
        }

        if (HtmlFormControls.IsTextControl(element))
        {
            AppendControlValue(element, style, box);
            return;
        }

        var value = HtmlFormControls.Value(element);
        if (!string.IsNullOrEmpty(value))
        {
            box.AppendChild(new TextBox(value, style));
            return;
        }

        box.AppendChild(element.GetAttribute("placeholder") is { Length: > 0 } placeholder
            ? PlaceholderText(element, placeholder, style)
            : new TextBox(string.Empty, style));
    }

    // A text control holds one run: its value, or its placeholder while the value is empty. An empty
    // value without a placeholder is an empty run, whose one line holds the caret. Focus alone does
    // not hide the placeholder.
    private void AppendControlValue(Element control, ComputedStyle style, Box.Box box)
        => box.AppendChild(ControlRun(_style, control, style));

    /// <summary>The run text control <paramref name="control"/> shows now: its value, or its
    /// placeholder, styled by <c>::placeholder</c>, while the value is empty.</summary>
    public static TextBox ControlRun(StyleEngine styles, Element control, ComputedStyle controlStyle)
    {
        ArgumentNullException.ThrowIfNull(styles);
        ArgumentNullException.ThrowIfNull(controlStyle);
        return ShownControlValue(control) is { } shown
            ? new TextBox(shown, controlStyle) { IsControlValue = true }
            : PlaceholderText(styles, control, control.GetAttribute("placeholder")!, controlStyle);
    }

    /// <summary>The text the value run of text control <paramref name="control"/> shows, or null when
    /// the control shows its placeholder.</summary>
    public static string? ShownControlValue(Element control)
    {
        ArgumentNullException.ThrowIfNull(control);
        var value = HtmlFormControls.EditText(control);
        if (value.Length == 0)
        {
            return control.GetAttribute("placeholder") is { Length: > 0 } ? null : string.Empty;
        }

        // A password field shows one mask character per code point: one per UTF-16 unit, and one for a
        // surrogate pair, as Chrome and Firefox do. The bullet is the mask Chrome and Safari draw.
        return control.LocalName == "input" && HtmlFormControls.InputType(control) == "password"
            ? new string('•', PasswordMask.Length(value))
            : value;
    }

    /// <summary>
    /// CSS Pseudo 4 §4.3: the placeholder text is styled by the control's
    /// <c>::placeholder</c> rules, so author <c>opacity</c> or
    /// <c>visibility</c> there applies to the placeholder alone.
    /// </summary>
    private TextBox PlaceholderText(Element control, string placeholder, ComputedStyle controlStyle)
        => PlaceholderText(_style, control, placeholder, controlStyle);

    private static TextBox PlaceholderText(StyleEngine styles, Element control, string placeholder, ComputedStyle controlStyle)
    {
        // HTML §4.10.5 and §4.10.11. Single-line controls strip line breaks.
        // A textarea keeps each one as a single line feed.
        var text = control.LocalName == "textarea" ? HtmlFormControls.NormalizeNewlines(placeholder)
            : HtmlInputTypes.StripNewlines(placeholder);
        return new(text, styles.ComputePseudoElement(control, PseudoElement.Placeholder, controlStyle)) { IsPlaceholder = true };
    }

    private static string SelectedOptionLabel(Element select)
        => HtmlFormControls.FirstSelectedOption(select) is { } option
            ? HtmlFormControls.OptionLabel(option)
            : string.Empty;

    /// <summary>
    /// CSS Content 3 §2 — synthesize a <c>::before</c>/<c>::after</c> box for
    /// <paramref name="element"/> when an author rule sets a renderable
    /// <c>content</c>. The pseudo-element box carries the generated
    /// text as a child <see cref="TextBox"/> styled by the pseudo's own cascade
    /// (so e.g. <c>::before { color: red }</c> tints the generated glyph).
    /// </summary>
    private void AppendPseudoElement(
        Element element,
        ComputedStyle elementStyle,
        Box.Box box,
        PseudoElement pseudo,
        CascadeCache cache)
    {
        if (ResolvePseudoElement(element, elementStyle, pseudo) is not (var pseudoStyle, var text, var images, var marker))
        {
            return;
        }
        var display = DisplayKeyword(pseudoStyle);
        if (marker is null && text is null && images is [{ Image: var image }]
            && !(display == "inline" && image is BackgroundImage.Url))
        {
            var replacement = ContentImageBox(null, pseudoStyle, image);
            replacement.Generated = new GeneratedPseudo(element, pseudo);
            box.AppendChild(replacement);
            return;
        }
        if (text is null && images is null)
        {
            return;
        }

        // The generated box follows the pseudo's display like an element box
        // (CSS Pseudo 4 §2.1); its text inherits the pseudo's computed style.
        // Empty strings still generate a box per spec, but contribute no
        // fragment, so we keep the TextBox.
        Box.Box generated = IsInlineLevelBox(display, pseudoStyle, EstablishesFlexOrGridItems(box.Style))
            ? new InlineBox(pseudoStyle, element: null)
            : new BlockBox(pseudoStyle, element: null);
        // Pseudo boxes establish stacking contexts like element boxes.
        generated.Hints = StackingContextResolver.Resolve(generated, pseudoStyle);
        generated.Generated = new GeneratedPseudo(element, pseudo);
        if (marker is not null)
        {
            generated.AppendChild(marker);
        }
        if (images is null)
        {
            generated.AppendChild(new TextBox(text!, pseudoStyle));
        }
        else
        {
            // Inline ::before/::after with a URL keep their own line box
            // around an anonymous image, as discussed in CSSWG issue 2889.
            var imageStyle = pseudoStyle.ForAnonymousChild();
            var start = 0;
            foreach (var item in images)
            {
                if (text is not null && item.Offset > start)
                {
                    generated.AppendChild(new TextBox(text[start..item.Offset], pseudoStyle));
                }
                generated.AppendChild(ContentImageBox(null, imageStyle, item.Image, item.SymbolSize));
                start = item.Offset;
            }
            if (text is not null && start < text.Length)
            {
                generated.AppendChild(new TextBox(text[start..], pseudoStyle));
            }
        }
        box.AppendChild(generated);
    }

    private readonly record struct GeneratedImage(int Offset, BackgroundImage Image, double? SymbolSize = null);

    /// <summary>The style and generated content of <paramref name="element"/>'s
    /// <c>::before</c> or <c>::after</c>, after applying its counters.</summary>
    private (ComputedStyle Style, string? Text, List<GeneratedImage>? Images, MarkerBox? Marker)? ResolvePseudoElement(Element element, ComputedStyle elementStyle, PseudoElement pseudo)
    {
        var pseudoStyle = _style.ComputeGeneratedPseudoElement(element, pseudo, elementStyle);
        if (pseudoStyle is null)
        {
            _style.Compositor.ForgetGeneratedPseudoElement(element, pseudo);
            return null;
        }

        pseudoStyle = _style.Compositor.SamplePseudoElement(element, pseudo, pseudoStyle, elementStyle);
        var display = DisplayKeyword(pseudoStyle);
        var content = pseudoStyle.Get(PropertyId.Content);
        if (display == "none" || content is CssKeyword { Name: "none" or "normal" })
        {
            return null;
        }

        ApplyCounters(pseudoStyle, display);
        if (!CssDisplay.IsListItem(display))
        {
            var text = ContentText(content, pseudoStyle, out var images);
            return (pseudoStyle, text, images, null);
        }

        _counters.EnterChildren(element, pseudoStyle);
        try
        {
            var marker = CreateListMarker(element, pseudoStyle, pseudo);
            var text = ContentText(content, pseudoStyle, out var images);
            return (pseudoStyle, text, images, marker);
        }
        finally
        {
            _counters.ExitChildren();
        }
    }

    /// <summary>
    /// The rendered string of a computed <c>content</c> value, or null for
    /// <c>none</c>, <c>normal</c> and content with no text part. Strings,
    /// resolved <c>attr()</c>, counters and quotation marks contribute text.
    /// </summary>
    private string? ContentText(CssValue content, ComputedStyle style, out List<GeneratedImage>? images)
    {
        images = null;
        IReadOnlyList<CssValue> parts = content is CssValueList list ? list.Values : [content];
        var sb = new System.Text.StringBuilder();
        var any = false;
        foreach (var part in parts)
        {
            switch (part)
            {
                case CssKeyword { Name: "/" }:
                    // The rest is alternative text for speech.
                    return any ? sb.ToString() : null;
                case CssKeyword keyword when QuotationMarks.Action(keyword.Name) is { } action:
                    _counters.AppendQuote(sb, style.Get(PropertyId.Quotes), action);
                    any = true;
                    break;
                case CssString text:
                    sb.Append(text.Value);
                    any = true;
                    break;
                case CssFunctionValue { Name: var name } function when name.Equals("counter", StringComparison.OrdinalIgnoreCase) || name.Equals("counters", StringComparison.OrdinalIgnoreCase):
                    any |= AppendCounter(sb, function, style, ref images);
                    break;
                default:
                    if (ContentImage(part) is { } image)
                    {
                        (images ??= []).Add(new GeneratedImage(sb.Length, SelectContentImage(image)));
                    }
                    break;
            }
        }

        return any ? sb.ToString() : null;
    }

    private bool AppendCounter(System.Text.StringBuilder text, CssFunctionValue function, ComputedStyle style, ref List<GeneratedImage>? images)
    {
        var args = function.Arguments;
        var nested = function.Name == "counters";
        if (args.Count == 0 || args[0] is not CssKeyword { Ident: var name } || !CssCounters.IsCounterName(name)
            || nested && (args.Count < 2 || args[1] is not CssString))
        {
            return false;
        }

        var styleIndex = nested ? 2 : 1;
        var counterStyle = args.Count > styleIndex ? args[styleIndex] : null;
        var resolver = _style.CounterStylesFor(style, PropertyId.Content);
        if (!nested)
        {
            AppendRepresentation(text, _counters.Value(name), counterStyle, resolver, style, ref images);
            return true;
        }

        var separator = ((CssString)args[1]).Value;
        var values = _counters.Values(name);
        for (var i = 0; i < values.Count; i++)
        {
            if (i != 0)
            {
                text.Append(separator);
            }
            AppendRepresentation(text, values[i], counterStyle, resolver, style, ref images);
        }
        return true;
    }

    private void AppendRepresentation(System.Text.StringBuilder text, int value, CssValue? counterStyle,
        CounterStyleResolver resolver, ComputedStyle style, ref List<GeneratedImage>? images)
    {
        var output = counterStyle is CssFunctionValue { Name: "symbols" } symbols
            ? CounterStyleResolver.Anonymous(symbols, value, marker: false)
            : resolver.RenderOutput((counterStyle as CssKeyword)?.Ident ?? "decimal", value, style, marker: false);
        AppendImages(output, style, text.Length, ref images);
        text.Append(output.Text);
    }

    private void AppendImages(CounterOutput output, ComputedStyle style, int offset, ref List<GeneratedImage>? images)
    {
        if (output.Images.Count == 0)
        {
            return;
        }
        var em = Block.BlockLayout.ToPx(style.GetLength(PropertyId.FontSize));
        foreach (var symbol in output.Images)
        {
            if (ContentImage(symbol.Image) is { } image)
            {
                (images ??= []).Add(new GeneratedImage(offset + symbol.Offset, SelectContentImage(image), em));
            }
        }
    }

    private static bool IsBulletStyle(string styleName)
        => styleName.ToLowerInvariant() is "disc" or "circle" or "square";

    /// <summary>
    /// CSS Lists 3 §4.1: applies the counter-reset, counter-increment and
    /// counter-set of <paramref name="style"/>, in that order, with the
    /// implicit <c>list-item</c> increment. HTML list attributes already
    /// participated in the cascade as presentational hints.
    /// </summary>
    private void ApplyCounters(ComputedStyle style, string display)
    {
        if (display is "none" or "contents")
        {
            return;
        }
        _counters.BeginElement();
        if (CssCounters.TryParse(style.Get(PropertyId.CounterReset), 0, out var resets))
        {
            foreach (var reset in resets)
            {
                _counters.Reset(reset.Name, reset.Value, reset.IsReversed, reset.AutomaticStart);
            }
        }

        CssCounters.TryParse(style.Get(PropertyId.CounterIncrement), 1, out var increments);
        foreach (var increment in increments)
        {
            _counters.Increment(increment.Name, increment.Value);
        }

        if (CssDisplay.IsListItem(display) && !increments.Any(increment => increment.Name == ListItemCounter))
        {
            _counters.Increment(ListItemCounter, _counters.IsReversed(ListItemCounter) ? -1 : 1);
        }

        if (CssCounters.TryParse(style.Get(PropertyId.CounterSet), 0, out var sets))
        {
            foreach (var set in sets)
            {
                _counters.Set(set.Name, set.Value);
            }
        }
    }

    private const string ListItemCounter = "list-item";

    /// <summary>
    /// CSS Lists 3 §3: gives a <c>display: list-item</c> box its marker. The
    /// <c>::marker</c> style decides it: its <c>content</c> replaces the
    /// marker, else a loaded <c>list-style-image</c> shows, else the
    /// <c>list-style-type</c> renders the <c>list-item</c> counter.
    /// </summary>
    private MarkerBox? CreateListMarker(Element element, ComputedStyle style, PseudoElement? origin = null)
    {
        if (ResolveMarker(element, style, origin) is not var (markerStyle, content))
        {
            return null;
        }

        // CSS Lists 3 §3.5: an inline flow item has no block edge for an outside marker.
        var position = style.Get(PropertyId.ListStylePosition) is CssKeyword { Name: "inside" }
            || CssDisplay.IsInlineListItem(DisplayKeyword(style))
            ? MarkerPosition.Inside
            : MarkerPosition.Outside;
        // A shape or image inside marker is an atomic inline.
        if (position == MarkerPosition.Inside && content is not (MarkerContent.Text or MarkerContent.Sequence))
        {
            markerStyle = markerStyle.WithOverrides(new Dictionary<PropertyId, CssValue> { [PropertyId.Display] = new CssKeyword("inline-block") });
        }

        return new MarkerBox(markerStyle, position, content);
    }

    /// <summary>The <c>::marker</c> style and content of list item <paramref name="element"/>, or null when it has no marker.</summary>
    private (ComputedStyle Style, MarkerContent Content)? ResolveMarker(Element element, ComputedStyle style, PseudoElement? origin = null)
    {
        var markerStyle = origin is { } generated
            ? _style.ComputeNestedMarkerPseudoElement(element, generated, style)
            : _style.Compositor.SamplePseudoElement(element, PseudoElement.Marker, _style.ComputeMarkerPseudoElement(element, style), style);
        var specified = markerStyle.Get(PropertyId.Content);
        if (specified is CssKeyword { Name: "none" }
            || specified is CssKeyword { Name: "normal" }
                && markerStyle.Get(PropertyId.ListStyleType) is CssKeyword { Name: "none" }
                && markerStyle.Get(PropertyId.ListStyleImage) is CssKeyword { Name: "none" })
        {
            return null;
        }
        if (markerStyle.Get(PropertyId.CounterReset) is not CssKeyword { Name: "none" }
            || markerStyle.Get(PropertyId.CounterIncrement) is not CssKeyword { Name: "none" }
            || markerStyle.Get(PropertyId.CounterSet) is not CssKeyword { Name: "none" })
        {
            ApplyCounters(markerStyle, "inline");
        }
        var content = specified switch
        {
            CssKeyword { Name: "normal" } => ImageMarker(markerStyle) ?? TypeMarker(markerStyle),
            var value when ContentImage(value) is { } image => ImageMarker(markerStyle, image),
            var value => MarkerSequence(markerStyle, ContentText(value, markerStyle, out var images), images),
        };

        return content is null ? null : (markerStyle, content);
    }

    private MarkerContent? TypeMarker(ComputedStyle style) => style.Get(PropertyId.ListStyleType) switch
    {
        CssString symbol => new MarkerContent.Text(symbol.Value),
        CssFunctionValue { Name: "symbols" } symbols => CounterMarker(style,
            CounterStyleResolver.Anonymous(symbols, _counters.Value(ListItemCounter), marker: true)),
        CssKeyword { Name: var name } when name.Equals("none", StringComparison.OrdinalIgnoreCase) => null,
        // A bullet does not read the counter, so a page of bullet lists needs no recount.
        CssKeyword keyword when IsBulletStyle(keyword.Name) => ListMarker.Render(keyword.Name, 0, _style.CounterStylesFor(style, PropertyId.ListStyleType)),
        CssKeyword keyword => CounterMarker(style, _style.CounterStylesFor(style, PropertyId.ListStyleType)
            .RenderOutput(keyword.Ident, _counters.Value(ListItemCounter), style, marker: true)),
        _ => new MarkerContent.Symbol(MarkerSymbol.Disc),
    };

    private MarkerContent? CounterMarker(ComputedStyle style, CounterOutput output)
    {
        List<GeneratedImage>? images = null;
        AppendImages(output, style, 0, ref images);
        return MarkerSequence(style, output.Text, images);
    }

    private MarkerContent? MarkerSequence(ComputedStyle style, string? text, List<GeneratedImage>? images)
    {
        if (images is null)
        {
            return text is null ? null : new MarkerContent.Text(text);
        }
        text ??= "";
        var parts = new List<MarkerContent>(images.Count + 1);
        var start = 0;
        foreach (var image in images)
        {
            if (ImageMarker(style, image.Image) is not { } symbol)
            {
                continue;
            }
            if (image.Offset > start)
            {
                parts.Add(new MarkerContent.Text(text[start..image.Offset]));
                start = image.Offset;
            }
            parts.Add(symbol);
        }
        if (text.Length > start)
        {
            parts.Add(new MarkerContent.Text(text[start..]));
        }
        return parts switch
        {
            [] => null,
            [MarkerContent.Text label] => label,
            _ => new MarkerContent.Sequence(parts),
        };
    }

    /// <summary>The <c>list-style-image</c> marker, or null while it is not
    /// loaded or failed. An image without a natural size, such as a gradient
    /// or a viewBox-only SVG, sizes against a 1em square default object
    /// [CSS Lists 3 §3.1].</summary>
    private MarkerContent? ImageMarker(ComputedStyle style, BackgroundImage? image = null)
    {
        image ??= ContentImage(style.Get(PropertyId.ListStyleImage));
        if (image is null)
        {
            return null;
        }

        var em = Block.BlockLayout.ToPx(style.GetLength(PropertyId.FontSize));
        switch (SelectContentImage(image))
        {
            case (BackgroundImage.Solid or BackgroundImage.CrossFade) and var generated:
                var size = ContentImageSize(generated, out _, em, em).Concrete(em, em);
                return new MarkerContent.Generated(generated, size.Width, size.Height);
            case BackgroundImage.Gradient gradient:
                return new MarkerContent.Gradient(gradient.Value, em);
            case BackgroundImage.Url url when _images.TryResolveUrl(url.Value, out var source):
                var resolution = url.Resolution > 0 ? url.Resolution : 1;
                var (width, height) = source.ConcreteSize(em * resolution, em * resolution);
                return width > 0 && height > 0 ? new MarkerContent.Image(source, width / resolution, height / resolution) : null;
            default:
                return null;
        }
    }

    private static double? ParseDimensionAttribute(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        // HTML allows trailing "px"; we accept that and bare integers/decimals.
        var trimmed = raw.Trim().TrimEnd('p', 'P', 'x', 'X');
        return double.TryParse(trimmed, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : null;
    }

    /// <summary>True once this builder read a counter value.</summary>
    public bool CountersRead => _counters.WasRead;

    /// <summary>True once this builder created, changed or read a counter.</summary>
    public bool CountersUsed => _counters.Uses > 0;

    /// <summary>
    /// Recomputes every counter over the retained tree under
    /// <paramref name="rootBox"/> in document order, as a build would, and
    /// updates in place each marker and <c>::before</c>/<c>::after</c> text
    /// whose value changed, adding it to <paramref name="changed"/>. Builds no
    /// boxes. Returns false when a counter change needs a box created or
    /// removed, or the retained tree does not map an element.
    /// </summary>
    public bool RecountCounters(Box.Box rootBox, List<Box.Box> changed)
    {
        if (rootBox.Element is not { } root || rootBox.Style is not { } rootStyle)
        {
            return false;
        }

        var live = new HashSet<Box.Box>(ReferenceEqualityComparer.Instance);
        CollectBoxes(rootBox, live);
        var cache = new CascadeCache();
        _counters = new CounterScopes();
        ApplyCounters(rootStyle, DisplayKeyword(rootStyle));
        _counters.EnterChildren(root, rootStyle);
        if (!RecountChildren(root, live, cache, changed))
        {
            return false;
        }

        // Build counts the top layer after the root's children, in top-layer order.
        foreach (var element in root.OwnerDocument?.TopLayer ?? [])
        {
            if (element != root && element.IsConnected && !RecountElement(element, live, cache, changed))
            {
                return false;
            }
        }

        // Changing a late increment can change already visited boxes.
        // Rebuild with the full log in that case.
        return !_counters.HasPendingStarts;
    }

    private static void CollectBoxes(Box.Box box, HashSet<Box.Box> live)
    {
        live.Add(box);
        foreach (var child in box.Children)
        {
            CollectBoxes(child, live);
        }
    }

    private bool RecountChildren(Node parent, HashSet<Box.Box> live, CascadeCache cache, List<Box.Box> changed)
    {
        foreach (var child in FlatTree.Children(parent))
        {
            if (child is Element element && !IsInTopLayer(element) && !RecountElement(element, live, cache, changed))
            {
                return false;
            }
        }

        return true;
    }

    // Mirrors the counter order of BuildElementInto and BuildElementBoxes.
    private bool RecountElement(Element element, HashSet<Box.Box> live, CascadeCache cache, List<Box.Box> changed)
    {
        var mapped = _elementMap is not null && _elementMap.TryGetValue(element, out var found) ? found : null;
        var box = mapped is not null && live.Contains(mapped) ? mapped : null;
        var style = box?.Style ?? Compute(element, cache);
        var display = DisplayKeyword(style);
        if (display == "none")
        {
            return true;
        }

        // A split drops an inline's first piece, the box the map holds, when it
        // has only collapsible white space, so it has no generated content.
        if (box is null && display == "inline" && mapped is { IsInlineSplitPiece: true })
        {
            box = mapped;
        }

        ApplyCounters(style, display);
        _counters.EnterChildren(element, style);
        try
        {
            if (display == "contents")
            {
                // The counter walk has no local box to update for these
                // pseudo-elements. Rebuild their containing box instead.
                if (_style.HasPseudoElementRule(element, PseudoElement.Before, authorOnly: false)
                    || _style.HasPseudoElementRule(element, PseudoElement.After, authorOnly: false))
                {
                    return false;
                }

                return RecountChildren(element, live, cache, changed);
            }

            if (ReplacedTag(element) is not null || box is ImageBox { ContentImage: not null })
            {
                return true;
            }

            if (box is null)
            {
                return false;
            }

            if (CssDisplay.IsListItem(display) && !RecountMarker(element, style, box, changed))
            {
                return false;
            }

            if (!RecountPseudoElement(element, style, box, PseudoElement.Before, changed))
            {
                return false;
            }

            if (!ReplacesControlChildren(element) && !RecountChildren(element, live, cache, changed))
            {
                return false;
            }

            return RecountPseudoElement(element, style, box, PseudoElement.After, changed);
        }
        finally
        {
            _counters.ExitChildren();
        }
    }

    private bool RecountMarker(Element element, ComputedStyle style, Box.Box box, List<Box.Box> changed)
    {
        var resolved = ResolveMarker(element, style);
        var marker = box.IsInlineSplitPiece ? null : ExistingMarker(box);
        switch (resolved, marker)
        {
            case (null, null):
                return true;
            case ({ Content: MarkerContent.Text text }, { Content: MarkerContent.Text }):
                if (marker.UpdateText(text.Value))
                {
                    changed.Add(marker);
                }

                return true;
            case ({ } now, { } old):
                return now.Content == old.Content;
            default:
                return false;
        }
    }

    private bool RecountPseudoElement(Element element, ComputedStyle style, Box.Box box, PseudoElement pseudo, List<Box.Box> changed)
    {
        var resolved = ResolvePseudoElement(element, style, pseudo);
        var generated = box.IsInlineSplitPiece ? null : FindGenerated(box, pseudo);
        if (resolved is { Marker: not null })
        {
            return false;
        }
        if (resolved is { Images: not null })
        {
            // Mixed image and counter runs need a fresh wrapper if recounted.
            return generated is ImageBox { ContentImage: not null };
        }
        if (resolved is not (var pseudoStyle, { } text, _, _))
        {
            return generated is null;
        }

        // A block-level generated box holds its text in an anonymous block,
        // which wrapping drops when the text is only collapsible whitespace.
        var collapses = IsCollapsibleWhitespace(text, pseudoStyle);
        TextBox label;
        switch (generated)
        {
            case { Children: [TextBox inline] }:
                label = inline;
                break;
            case { Children: [AnonymousBlockBox { Children: [TextBox wrapped] }] } when !collapses:
                label = wrapped;
                break;
            case { Kind: not BoxKind.Inline, Children: [] } when collapses:
                return true;
            default:
                return false;
        }

        if (label.Text != text)
        {
            label.Text = text;
            label.Fragments.Clear();
            changed.Add(label);
        }

        return true;
    }

    // A generated box is a child of its element's box or of one of its anonymous blocks.
    private static Box.Box? FindGenerated(Box.Box box, PseudoElement pseudo)
    {
        foreach (var child in box.Children)
        {
            if (child.Generated is { } generated && generated.Kind == pseudo && generated.Origin == box.Element)
            {
                return child;
            }

            if (child.Kind == BoxKind.AnonymousBlock)
            {
                foreach (var grandchild in child.Children)
                {
                    if (grandchild.Generated is { } nested && nested.Kind == pseudo && nested.Origin == box.Element)
                    {
                        return grandchild;
                    }
                }
            }
        }

        return null;
    }
}
