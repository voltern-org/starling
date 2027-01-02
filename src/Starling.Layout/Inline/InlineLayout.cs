using System.Buffers;
using System.Globalization;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

/// <summary>
/// Lays out an anonymous block's inline children into line boxes. Produces
/// <see cref="TextFragment"/> entries on each <see cref="TextBox"/> describing
/// where each piece appears on its parent's line.
/// </summary>
internal sealed partial class InlineLayout
{
    private readonly ITextMeasurer _measurer;
    private readonly Size? _viewport;
    private readonly bool _hasFirstLetterRules;
    private double? _percentageHeightBasis;
    private readonly Dictionary<TextBox, RunTokens> _tokens = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<List<(TextBox Owner, int Index)>> _fragmentLists = new();
    // The line state of each LayoutLines call in progress; atomic inlines
    // re-enter it for their own content.
    private readonly Stack<LineState> _lineStates = new();

    /// <summary>Lays out and places floats met in inline content. Without it
    /// such floats are skipped.</summary>
    internal Block.BlockLayout? FloatLayout { get; init; }

    public InlineLayout(ITextMeasurer measurer, bool hasFirstLetterRules, Size? viewport = null)
    {
        _measurer = measurer;
        _viewport = viewport;
        _hasFirstLetterRules = hasFirstLetterRules;
    }

    public double Layout(Box.Box container, double availableWidth)
        => Layout(container, availableWidth, measure: false, verticalLines: false);

    /// <summary>
    /// Internal overload used by the inline-block shrink-to-fit measurement
    /// pass. When <paramref name="measure"/> is <c>true</c>, alignment shifts
    /// (<see cref="AlignLines"/>) are skipped so callers walking the resulting
    /// frames (via <see cref="Block.IntrinsicSizes.ContentExtent(Box.Box, List{Box.Box}?, bool)"/>) see the natural pre-shift
    /// positions. Otherwise a text-align:center under a huge measurement
    /// width would shift everything right by ~availableWidth/2, defeating
    /// shrink-to-fit. <paramref name="percentageHeightBasis"/> is the
    /// containing block's definite height, or null when it is auto; replaced
    /// elements resolve percentage min/max-height against it.
    /// </summary>
    /// <remarks><paramref name="floats"/> is the float context of the block
    /// formatting context the lines sit in, seen from the container's content
    /// box. Without one the container is the root of its own context and
    /// grows to hold its floats (CSS 2.2 §10.6.7).</remarks>
    internal double Layout(Box.Box container, double availableWidth, bool measure, bool verticalLines, double? percentageHeightBasis = null, Block.FloatSpace? floats = null)
    {
        // Atomic inlines lay out nested block contexts that can re-enter this
        // instance, so restore the outer basis afterwards.
        var outerBasis = _percentageHeightBasis;
        _percentageHeightBasis = percentageHeightBasis;
        try
        {
            if (!measure && ShouldBalance(container, availableWidth))
            {
                return LayoutBalancedLines(container, availableWidth, floats, verticalLines);
            }

            return LayoutLines(container, availableWidth, measure, floats, verticalLines);
        }
        finally
        {
            _percentageHeightBasis = outerBasis;
        }
    }

    /// <summary>
    /// <see cref="ResolveReplacedSize"/> for a block-level replaced box, whose
    /// percentage heights resolve against <paramref name="percentageHeightBasis"/>:
    /// the containing block's definite height, or null when it is auto.
    /// </summary>
    internal (double Width, double Height) ResolveBlockReplacedSize(ImageBox image, double availableWidth, double? percentageHeightBasis, double stretchWidth)
        => ResolveReplacedSize(image, availableWidth, Block.IntrinsicSizes.PercentageBasis(availableWidth), percentageHeightBasis, stretchWidth);

    private double LayoutLines(Box.Box container, double availableWidth, bool measure, Block.FloatSpace? floats, bool verticalLines,
        BalanceProbe? balance = null, bool editableValue = false, bool firstParagraph = true)
    {
        var fontSize = ResolveFontSize(container.Style);
        var containerSpec = ResolveFontSpec(container.Style);
        var lineHeight = ResolveLineHeight(container.Style, fontSize, containerSpec);
        // CSS 2.2 §10.8.1: the strut's baseline, half-leading below the line top.
        var strutBaseline = _measurer.Baseline(fontSize, containerSpec, lineHeight);

        // Collect a flat sequence of inline-formatting items by walking the
        // container's inline subtree. Regular `<span>` wrappers flatten so
        // their text contributes directly; `inline-block` boxes (form
        // controls, explicit display:inline-block) stay atomic and lay out
        // as a single unit with their own frame + box model.
        var runs = new List<InlineRun>();
        container.FirstLine = null;
        Flatten(container, runs);
        TrimWhiteSpace(container, runs);
        var firstLine = _hasFirstLetterRules && firstParagraph ? ApplyFirstTextRules(container, runs) : null;
        if (runs.Count > 1)
        {
            MarkTextBoundaries(runs, verticalLines);
        }
        if (_measurer is not DefaultTextMeasurer && runs.Count > 1)
        {
            ShapeAcrossBoundaries(runs, container.Style, availableWidth);
        }

        // No content. Editable text fields (text-family <input>, <textarea>)
        // still reserve one empty line box so an empty field keeps a text
        // line's height — and a place for the caret — instead of collapsing to
        // padding+border the moment its value and placeholder are both gone.
        // Every other empty container stays zero-height (an empty <div> is 0).
        if (runs.Count == 0)
        {
            return ReservesEmptyTextLine(container.Element) ? lineHeight : 0;
        }

        double cursorX = 0, cursorY = 0;
        var normalStrut = new LineStrut(lineHeight, strutBaseline);
        var firstStrut = normalStrut;
        if (firstLine is not null)
        {
            var firstSize = ResolveFontSize(firstLine);
            var firstSpec = ResolveFontSpec(firstLine);
            var firstHeight = ResolveLineHeight(firstLine, firstSize, firstSpec);
            firstStrut = new LineStrut(firstHeight, _measurer.Baseline(firstSize, firstSpec, firstHeight));
        }
        var currentLineHeight = firstStrut.Height;
        // Atomic inlines re-enter this method, so each call takes its own list.
        var fragments = _fragmentLists.TryPop(out var pooled) ? pooled : [];
        var placedImages = new List<ImageBox>();
        var placedAtomics = new List<InlineBox>();
        var lines = new List<LineSpan>();
        var clearFloors = new Dictionary<int, double>();
        var aligned = new List<AlignedItem>();
        var staticBoxes = new List<Box.Box>();
        var line = new LineState(lines, floats ?? new Block.FloatSpace(new Block.FloatContext(availableWidth), 0, 0),
            availableWidth, normalStrut, firstStrut, container.Style, verticalLines, balance, runs.Exists(static run => run is FloatRun), aligned, fragments, placedImages, placedAtomics, staticBoxes);
        line.IsMinContentProbe = measure && availableWidth == 0;
        line.Indent = ResolveTextIndent(container.Style, fontSize, availableWidth);
        var first = firstParagraph && (line.Indent.Length == 0 || IsFirstFormattedLine(container));
        line.StartLine(first, forced: true);
        line.FitEdges(0, currentLineHeight);
        _lineStates.Push(line);
        cursorX = line.Left;

        // Start edges of inline boxes placed since the last word. They move
        // with that word when it wraps, as no break opportunity separates them.
        double pendingStartEdge = 0;

        // The words since the last soft wrap opportunity, and the end edges
        // of inline boxes, which move with those words when they wrap.
        UnbreakableWords? openWords = null;
        var endEdges = new List<InlineEdges>();

        // The inline boxes open at the cursor: the text placed before each
        // began and where its content starts, so a box that closes without
        // text of its own gets an anchor.
        var openBoxes = new Stack<(int Fragments, double X, double Y, double LineHeight, int Line)>();

        var hasInFlow = false;
        var afterTrailingBreak = false;
        var lastDecoratedLine = -1;

        void RecordInlineEdge(InlineBox box)
        {
            // A negative margin can cancel a border's advance. Both still make
            // the line nonempty (CSS 2.2 §9.4.2).
            lastDecoratedLine = lines.Count;
            afterTrailingBreak = false;
            hasInFlow = true;
            currentLineHeight = Math.Max(currentLineHeight,
                ResolveLineHeight(box.Style, ResolveFontSize(box.Style), ResolveFontSpec(box.Style)));
        }

        for (var runIndex = 0; runIndex < runs.Count; runIndex++)
        {
            var run = runs[runIndex];
            if (run is OutOfFlowRun oof)
            {
                if (oof.Begin)
                {
                    // CSS 2.1 §10.3.7 / §10.6.4: the static position is where
                    // the box would sit in this line. Plain inline ancestors
                    // share this formatting context's coordinates.
                    if (Block.BlockLayout.IsInlineLevelOutOfFlow(oof.Box))
                    {
                        var x = cursorX;
                        if (CollapsedSpaceWidthBefore(fragments, x, cursorY) is double spaceWidth && !HasFollowingInlineContent(runs, runIndex, container.Style))
                        {
                            x -= spaceWidth;
                        }
                        oof.Box.SetStaticPosition(x + line.RightIndent, cursorY);
                    }
                    else
                    {
                        // A hypothetical block starts below a nonempty preceding line.
                        var occupied = cursorX != LineLeft || pendingStartEdge != 0 || lastDecoratedLine == lines.Count;
                        if (occupied && oof.Box.Parent is InlineBox parentInline
                            && (parentInline.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" })
                                != (container.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }))
                        {
                            // At the start of an opposing inline run, the
                            // hypothetical block precedes its text visually.
                            occupied = false;
                        }
                        oof.Box.SetStaticPosition(0, occupied ? cursorY + line.UsedHeight(currentLineHeight) : cursorY);
                    }
                    staticBoxes.Add(oof.Box);
                }

                continue;
            }

            if (run is FloatRun floated)
            {
                PlaceFloat(floated.Box, ref cursorX, cursorY, currentLineHeight, fragments, runs, runIndex + 1, openWords is not null);

                continue;
            }

            if (run is InlineBoxEdgeRun edge)
            {
                // CSS 2.1 §10.3.1 / §8.4: inline-axis padding and border take
                // space at the box's start and end edges; the block-axis ones
                // do not change the line box (CSS 2.1 §10.6.1).
                if (edge.Begin)
                {
                    if (IsWordBreakOpportunity(edge.Box))
                    {
                        openWords = null;
                    }

                    var metrics = ResolveInlineBoxMetrics(edge.Box, availableWidth, lines.Count == 0 ? edge.FirstLine : null);
                    var start = InlineEdgeSize(edge.Box, metrics, line.Floats.Axes, start: true, out var decorated);
                    if (decorated)
                    {
                        RecordInlineEdge(edge.Box);
                    }

                    cursorX += start;
                    pendingStartEdge += start;
                    if (InlineBoxFragments.Clones(edge.Box))
                    {
                        line.OpenClone(start, InlineEdgeSize(edge.Box, metrics, line.Floats.Axes, start: false, out _));
                    }

                    edge.Box.EmptyAnchor = null;
                    openBoxes.Push((fragments.Count, cursorX, cursorY, currentLineHeight, lines.Count));
                    OpenInlineBounds(line, edge.Box, edge.FirstLine);
                }
                else if (edge.Box.Metrics is { } metrics)
                {
                    var opened = openBoxes.TryPop(out var before);
                    if (opened && before.Fragments == fragments.Count)
                    {
                        // Content on one line, such as an image, spans the
                        // anchor; content that wrapped leaves it at the end.
                        var sameLine = before.Y.Equals(cursorY);
                        var anchorX = sameLine ? before.X : cursorX;
                        PlaceEmptyAnchor(edge.Box, fragments, anchorX, cursorX - anchorX, cursorY, currentLineHeight);
                    }
                    else if (opened && !HasFragmentAtY(fragments, before.Fragments, before.Y)
                        && (before.Line >= lines.Count || lines[before.Line].ForcedBreak
                            || InlineEdgeSize(edge.Box, metrics, line.Floats.Axes, start: true, out _) == 0))
                    {
                        // A pending start edge moves with its first word at a soft wrap.
                        PlaceOpeningAnchor(edge.Box, fragments, before.Fragments, before.X, before.Y, before.LineHeight);
                    }

                    line.CloseInlineBox();

                    var end = InlineEdgeSize(edge.Box, metrics, line.Floats.Axes, start: false, out var decorated);
                    if (decorated)
                    {
                        RecordInlineEdge(edge.Box);
                    }

                    if (InlineBoxFragments.Clones(edge.Box))
                    {
                        line.CloseClone(InlineEdgeSize(edge.Box, metrics, line.Floats.Axes, start: true, out _), end);
                    }

                    cursorX += end;
                    edge.Box.EndEdgeX = cursorX;
                    endEdges.Add(new(edge.Box, before.Fragments, fragments.Count));
                }

                continue;
            }

            // CSS 2.1 §9.4.2: collapsible white space alone leaves the line
            // empty, so it stays zero-height.
            if (run is not TextRun textRun || HasLineContent(textRun, container.Style))
            {
                hasInFlow = true;
                afterTrailingBreak = run is LineBreakRun
                    || run is TextRun textWithBreak && textWithBreak.Text.EndsWith('\n')
                    && WhiteSpaceMode.Resolve(textWithBreak.Style ?? container.Style).PreserveNewlines;
            }
            switch (run)
            {
                case TextRun text:
                    var firstFragment = text.Owner.Fragments.Count;
                    text.Hanging = HangingForRun(text, container, runs, runIndex, line, firstParagraph);
                    // A sliced end edge must fit with the last word. Clones already
                    // reserve their end edges on every line.
                    text.EndEdge = 0;
                    for (var i = runIndex + 1; i < runs.Count && runs[i] is InlineBoxEdgeRun { Begin: false } closing; i++)
                    {
                        if (!InlineBoxFragments.Clones(closing.Box) && closing.Box.Metrics is { } closingMetrics)
                        {
                            text.EndEdge += InlineEdgeSize(closing.Box, closingMetrics, line.Floats.Axes, start: false, out _);
                        }
                    }
                    LayoutText(text, container.Style,
                        fragments, endEdges, ref cursorX, ref cursorY, ref currentLineHeight, ref pendingStartEdge, ref openWords);
                    ApplyEmphasis(text.Owner, firstFragment, text.Owner.Fragments.Count, text.Style ?? container.Style, line);
                    if (text.IsFirstLetter && text.Style is { } letterStyle)
                    {
                        text.Owner.FirstLetter = (firstFragment, text.Owner.Fragments.Count, letterStyle);
                    }

                    break;
                case RubyRun ruby:
                    LayoutRuby(ruby.Container, availableWidth, fragments, endEdges, runs, runIndex, line, ref cursorX, ref cursorY,
                        ref currentLineHeight, ref pendingStartEdge, ref openWords);
                    break;
                case ImageRun image:
                    LayoutImage(image.Box, availableWidth, line);
                    PlaceReplacedOrAtomic(image.Box, lineHeight, pendingStartEdge, openWords, fragments, endEdges,
                        ref cursorX, ref cursorY, ref currentLineHeight);
                    placedImages.Add(image.Box);
                    line.AddAlignedItem(AlignReplaced(image.Box, line));

                    pendingStartEdge = 0;
                    _lineStates.Peek().PlaceContent();
                    break;
                case AtomicRun atomic:
                    LayoutAtomic(atomic.Box, availableWidth);
                    PlaceReplacedOrAtomic(atomic.Box, lineHeight, pendingStartEdge, openWords, fragments, endEdges,
                        ref cursorX, ref cursorY, ref currentLineHeight);
                    placedAtomics.Add(atomic.Box);
                    line.AddAlignedItem(AlignAtomic(atomic.Box, line));

                    pendingStartEdge = 0;
                    _lineStates.Peek().PlaceContent();
                    break;
                case LineBreakRun breakRun:
                    // <br>: a forced line break. Close the current line and
                    // start a fresh one at the container's line height.
                    line.PlaceContent();
                    BreakLine(ref cursorY, ref currentLineHeight, lineHeight, forced: true);
                    if (breakRun.Box?.Style?.Get(PropertyId.Clear) is CssKeyword { Name: "left" or "right" or "both" } clear
                        && line.Floats.Context.Count > 0)
                    {
                        clearFloors[lines.Count] = line.Floats.Context.ClearY(clear.Name) - line.Floats.Y;
                    }

                    cursorX = LineLeft;
                    pendingStartEdge = 0;
                    break;
            }

            // A line may break on either side of a replaced or atomic inline.
            if (run is not (TextRun or RubyRun))
            {
                openWords = null;
                line.CollapseBoundary = fragments.Count;
            }
        }

        // CSS 2.2 §9.4.2: the empty line opened by a terminal br has no height.
        var finalLineHeight = afterTrailingBreak && !ReservesEmptyTextLine(container.Element) ? 0 : currentLineHeight;
        // At the block end, pre-wrap spaces hang only if they overflow.
        lines.Add(new LineSpan(cursorY, finalLineHeight, line.Left, line.Right, ForcedBreak: !editableValue));
        foreach (var (index, floor) in clearFloors)
        {
            if (index < lines.Count)
            {
                lines[index] = lines[index] with { ClearFloor = floor };
            }
        }

        line.PlacePendingFloats(cursorY + line.UsedHeight(finalLineHeight));
        _lineStates.Pop();

        // Vertical alignment can move fragments on the same line to different heights.
        foreach (var (owner, index) in fragments)
        {
            if (owner.Fragments[index].Y != lines[0].Top)
            {
                break;
            }

            owner.FirstLineFragments = index + 1;
        }

        TrimLineEndSpaces(lines, fragments, endEdges, placedImages, placedAtomics, line.Floats.Axes);
        MarkHangingWhitespace(lines, fragments, placedImages, placedAtomics);
        TrimLinePunctuation(fragments);
        var lineBaselines = new List<double>(lines.Count);
        var growth = AlignLinesVertically(lines, aligned, line.Texts, fragments, staticBoxes, normalStrut, firstStrut, lineBaselines,
            Block.BlockLayout.IsQuirksMode(container));

        // A line holding only out-of-flow content is zero-height.
        var contentHeight = hasInFlow
            ? cursorY + finalLineHeight + growth
            : ReservesEmptyTextLine(container.Element) ? lineHeight : 0;
        if (balance is { IncludesClamp: false })
        {
            balance?.Read(lines, fragments, placedImages, placedAtomics, container.Style, line.Floats.Axes, contentHeight);
        }
        var block = container is AnonymousBlockBox ? container.Parent : container;
        var clampSpec = LineClampSpec.Resolve(block);
        if (floats is null && clampSpec is null)
        {
            contentHeight = Math.Max(contentHeight, line.Floats.Context.MaxFloatBottom());
        }

        // CSS UI 4 §7 (text-overflow: ellipsis), CSS Overflow 4 §4.2
        // (block-ellipsis) and §5.1 (line-clamp): fragment surgery on the
        // finished lines, applied before alignment so paint just draws the kept
        // fragments. The block's own style lives on the anonymous wrapper's
        // parent (the wrapper only inherits text properties).
        var blockStyle = block?.Style;
        var clampContext = FloatLayout?.ActiveLineClamp;
        var clamped = false;
        if (blockStyle is not null && fragments.Count > 0)
        {
            contentHeight = ApplyEllipsisAndClamp(
                blockStyle, clampSpec, clampContext, container, availableWidth, contentHeight,
                lines, fragments, placedImages, placedAtomics, measure && balance is not { IncludesClamp: true },
                displaceOverlongWord: balance is { IncludesClamp: true }, out clamped);
        }

        if (balance is { IncludesClamp: true })
        {
            balance.Read(lines, fragments, placedImages, placedAtomics, container.Style, line.Floats.Axes, contentHeight, clamped);
        }

        var deferred = false;
        if (!measure)
        {
            deferred = AlignLines(container, lines, fragments, placedImages, placedAtomics, endEdges,
                line.Floats.Axes, line.RubySlots, firstLine, aligned);
            if (!deferred)
            {
                contentHeight = ApplyTextBoxTrim(container, firstLine, lines, lineBaselines, fragments, placedImages, placedAtomics, staticBoxes, contentHeight);
            }

            if (!deferred && firstLine is not null)
            {
                container.FirstLine = FirstLineGeometry(firstLine, fragments, aligned);
            }
        }

        if (!deferred && line.RubySlots is { } slots)
        {
            PositionRuby(slots);
        }

        var fromRight = !verticalLines && container.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        foreach (var box in staticBoxes)
        {
            // Alignment uses the final line extent after all inline boxes
            // contribute to the line, including those after the static box.
            box.StaticLineSize = lines.Count == 0 ? 0 : lines[LineAt(lines, box.StaticY)].Height;
            if (fromRight)
            {
                box.SetStaticPosition(availableWidth - box.StaticX, box.StaticY, fromRight: true);
            }
        }

        if (balance is not { Trial: true } && container is AnonymousBlockBox { ColumnLineStarts: { } starts })
        {
            foreach (var span in lines)
            {
                if (span.Top < contentHeight)
                {
                    starts.Add(span.Top);
                }
            }
        }

        fragments.Clear();
        _fragmentLists.Push(fragments);
        return contentHeight;
    }

    // The first-line background follows the inline content area. The line
    // box can be taller and can extend past the last painted character.
    private FirstLineFragment? FirstLineGeometry(ComputedStyle style, List<(TextBox Owner, int Index)> fragments,
        List<AlignedItem> items)
    {
        var left = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        double? baseline = null;
        foreach (var (owner, index) in fragments)
        {
            if (index >= owner.FirstLineFragments)
            {
                break;
            }
            var fragment = owner.Fragments[index];
            baseline ??= fragment.Y + fragment.Baseline;
            left = Math.Min(left, fragment.X);
            right = Math.Max(right, fragment.X + fragment.Width);
        }
        foreach (var item in items)
        {
            if (item.Line != 0)
            {
                break;
            }
            left = Math.Min(left, item.Box.Frame.X);
            right = Math.Max(right, item.Box.Frame.Right);
            baseline ??= item.Box.Frame.Bottom;
        }
        if (baseline is null)
        {
            return null;
        }
        var size = ResolveFontSize(style);
        var spec = ResolveFontSpec(style);
        var rect = new Rect(left, baseline.Value - _measurer.Baseline(size, spec),
            right - left, _measurer.NormalLineHeight(size, spec));
        return new FirstLineFragment(rect, style);
    }

    private void LayoutText(
        TextRun run,
        ComputedStyle? containerStyle,
        List<(TextBox Owner, int Index)> fragments,
        List<InlineEdges> endEdges,
        ref double cursorX,
        ref double cursorY,
        ref double currentLineHeight,
        ref double pendingStartEdge,
        ref UnbreakableWords? openWords,
        int fromSegment = 0, int fromToken = 0, Hyphenation? continuation = null)
    {
        var line = _lineStates.Peek();
        var firstLine = !run.IsFirstLetter && line.Lines.Count == 0 ? run.Owner.FirstLineStyle : null;
        var effectiveStyle = firstLine ?? run.Style ?? containerStyle;
        var localFontSize = ResolveFontSize(effectiveStyle);
        var localSpec = ResolveFontSpec(effectiveStyle);
        var localLineHeight = ResolveLineHeight(effectiveStyle, localFontSize, localSpec);
        var includeFallback = effectiveStyle?.Get(PropertyId.LineHeight) is null or CssKeyword { Name: "normal" };
        var localBaseline = _measurer.Baseline(localFontSize, localSpec, localLineHeight);
        run.Owner.ContentAreaAscent = _measurer.Baseline(localFontSize, localSpec);
        run.Owner.ContentAreaHeight = _measurer.NormalLineHeight(localFontSize, localSpec);
        run.Owner.UprightAscent = line.VerticalLines ? FontBand(localFontSize, localSpec).Above : 0;

        // CSS Text 3 §3 / §4 — resolve the white-space behaviour and the
        // spacing/tab/transform controls for this run from its effective style.
        var ws = WhiteSpaceMode.Resolve(effectiveStyle);
        var letterSpacing = ResolveSpacing(effectiveStyle, PropertyId.LetterSpacing, localFontSize);
        var wordSpacing = ResolveSpacing(effectiveStyle, PropertyId.WordSpacing, localFontSize);
        var breakMode = ResolveBreakMode(effectiveStyle, line.IsMinContentProbe);
        var wrapping = LineBreakRules.CharacterWrappingFor(effectiveStyle);

        if (run.WidthAfterSoftHyphen is { } following)
        {
            if (ws.Wrap && cursorX + following > LineRight + WrapTolerance
                && effectiveStyle?.Get(PropertyId.Hyphens) is not CssKeyword { Name: "none" }
                && (line.ContainerStyle?.Get(PropertyId.HyphenateLimitLines) is not CssNumber limit
                    || line.ConsecutiveHyphens < limit.Value))
            {
                var mark = effectiveStyle?.Get(PropertyId.HyphenateCharacter) is CssString custom
                    ? custom.Value : DefaultHyphen(localFontSize, localSpec);
                if (mark.Length > 0)
                {
                    var part = ShapeWordPart(mark, localFontSize, localSpec, letterSpacing);
                    currentLineHeight = Math.Max(currentLineHeight, localLineHeight);
                    var start = run.Owner.Fragments.Count;
                    AddFragment(run.Owner, fragments, new TextFragment(mark, cursorX, cursorY, part.Advance,
                        currentLineHeight, localBaseline, part.Shaped));
                    line.AddText(run.Owner, start, localBaseline, localLineHeight, includeFallback);
                }
                BreakLine(ref cursorY, ref currentLineHeight, line.NormalHeight, hyphenated: true);
                cursorX = LineLeft;
                pendingStartEdge = 0;
                openWords = null;
            }
            return;
        }

        var segments = SegmentTokens(run, effectiveStyle, ws, letterSpacing, localFontSize, localSpec, wrapping, containerStyle);
        var firstFragment = run.Owner.Fragments.Count;
        for (var s = fromSegment; s < segments.Length; s++)
        {
            if (s > fromSegment)
            {
                // Preserved forced line break between segments.
                BreakLine(ref cursorY, ref currentLineHeight, firstLine is null ? localLineHeight : line.NormalHeight, forced: true);
                cursorX = LineLeft;
                pendingStartEdge = 0;
                line.PlaceContent();
                openWords = null;
                if (firstLine is not null)
                {
                    line.AddText(run.Owner, firstFragment, localBaseline, localLineHeight, includeFallback);
                    LayoutText(run, containerStyle, fragments, endEdges, ref cursorX, ref cursorY, ref currentLineHeight,
                        ref pendingStartEdge, ref openWords, s);
                    return;
                }
            }

            if (!line.Floats.Context.HasShapes)
            {
                currentLineHeight = Math.Max(currentLineHeight, localLineHeight);
            }

            for (var t = s == fromSegment ? fromToken : 0; t < segments[s].Length; t++)
            {
                do
                {
                    if (!LayoutToken(run.Owner, segments[s][t], effectiveStyle, ws, breakMode, wrapping, firstLine is not null,
                        TokenHanging(run, segments, s, t, ws),
                        s == segments.Length - 1 && t == segments[s].Length - 1 ? run.EndEdge : 0,
                        localFontSize, localSpec, localLineHeight, localBaseline,
                        letterSpacing, wordSpacing, ref continuation,
                        fragments, endEdges, ref cursorX, ref cursorY, ref currentLineHeight, ref pendingStartEdge, ref openWords))
                    {
                        line.AddText(run.Owner, firstFragment, localBaseline, localLineHeight, includeFallback);
                        currentLineHeight = line.NormalHeight;
                        LayoutText(run, containerStyle, fragments, endEdges, ref cursorX, ref cursorY, ref currentLineHeight,
                            ref pendingStartEdge, ref openWords, s, t, continuation);
                        return;
                    }
                }
                while (continuation is not null);
            }
        }

        _lineStates.Peek().AddText(run.Owner, firstFragment, localBaseline, localLineHeight, includeFallback);
    }

    /// <summary>
    /// The tokens of each forced-break segment of <paramref name="run"/>, or no
    /// segment when the run's rendered text is empty. Flex and grid sizing lay the same run out many
    /// times per pass at different widths, so each run is tokenized once.
    /// </summary>
    private Token[][] SegmentTokens(
        TextRun run,
        ComputedStyle? style,
        WhiteSpaceMode ws,
        double letterSpacing,
        double fontSize,
        FontSpec spec,
        CharacterWrapping wrapping,
        ComputedStyle? containerStyle)
    {
        if (run.Joined is { } shaped && ReferenceEquals(shaped.Style, style))
        {
            return shaped.Segments;
        }
        if (_tokens.TryGetValue(run.Owner, out var cached)
            && ReferenceEquals(cached.Text, run.Text)
            && cached.Continuation == run.Continuation
            && ReferenceEquals(cached.Style, style))
        {
            return cached.Segments;
        }

        // CSS Text 3 §2.1 — `text-transform` rewrites the rendered text before
        // measuring/shaping so the produced glyphs and advances match the
        // transformed string the painter will draw.
        var source = ws.DiscardSpaces ? DiscardWhitespace(run.Text) : run.Text;
        var text = TextTransforms.ApplyToRun(source, style, run.Owner, keepLength: false, sourceOffset: run.SourceOffset);
        Token[][] segments = [];
        if (text.Length > 0)
        {
            var vertical = VerticalMode(style, run);
            var joinUpright = (vertical & 3) == 1 && ws.Wrap && wrapping is not (CharacterWrapping.Anywhere or CharacterWrapping.BreakAll)
                && (style?.Get(PropertyId.Hyphens) is CssKeyword { Name: "auto" } || text.Contains('\u00ad'));
            var tabSize = ws.PreserveSpaces && text.Contains('\t') ? ResolveTabSize(style, fontSize, containerStyle) : 0;
            var justify = style?.Get(PropertyId.TextAlignAll) is CssKeyword { Name: "justify" }
                || style?.Get(PropertyId.TextAlignLast) is CssKeyword { Name: "justify" };
            var autospace = AutospaceMode(style?.Get(PropertyId.TextAutospace));
            var punctuation = FrenchSpacing(run.Owner, autospace);
            ShapedRun? space = null;
            // Unicode line and paragraph separators survive document
            // white-space collapsing, including in a non-wrapping line.
            var hardBreaks = text.AsSpan().ContainsAny('\u2028', '\u2029');
            if (ws.CollapseSpaces && !ws.PreserveNewlines)
            {
                text = NormalizeWhitespace(text);
            }
            if (hardBreaks)
            {
                text = MapWhiteSpace(text, text.Length, WhiteSpaceMap.HardBreaks);
            }
            if ((autospace & 16) != 0)
            {
                text = RemoveReplacedSpaces(text, punctuation ? autospace : autospace & ~4, SpacingOrientation(style));
            }
            if ((vertical >> 2) == 1)
            {
                // Combine the horizontal contents as one inline block.
                text = text.Replace("\n", "", StringComparison.Ordinal);
                if (ws.CollapseSpaces)
                {
                    text = text.Trim(' ', '\t');
                }
                var forceDirection = style?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "bidi-override" or "isolate-override" };
                segments = text.Length == 0 ? [] : [[Compose(text, fontSize, spec, forceDirection)]];
            }
            else if (hardBreaks || ws.PreserveNewlines && text.Contains('\n'))
            {
                // TextTransforms has already handled carriage returns. Empty
                // segments still force a line break.
                segments = new Token[text.AsSpan().Count('\n') + 1][];
                var i = 0;
                foreach (var range in text.AsSpan().Split('\n'))
                {
                    var mode = vertical;
                    if (i > 0)
                    {
                        mode &= ~ContinuesBefore;
                    }
                    if (i + 1 < segments.Length)
                    {
                        mode &= ~ContinuesAfter;
                    }
                    segments[i++] = Tokenize(text[range], ws, tabSize, fontSize, spec, letterSpacing, wrapping, justify, punctuation, mode, joinUpright, ref space);
                }
            }
            else
            {
                segments = [Tokenize(text, ws, tabSize, fontSize, spec, letterSpacing, wrapping, justify, punctuation, vertical, joinUpright, ref space)];
            }
        }

        _tokens[run.Owner] = new RunTokens(run.Text, style, segments, run.Continuation);
        return segments;
    }

    private sealed record RunTokens(string Text, ComputedStyle? Style, Token[][] Segments, int Continuation = 0);

    /// <summary>
    /// Place one token (a word, a run of preserved spaces, or a tab) onto the
    /// current line, soft-wrapping per the resolved white-space wrap policy and
    /// applying letter-/word-spacing to the advance.
    /// </summary>
    private bool LayoutToken(
        TextBox owner,
        Token token,
        ComputedStyle? style,
        WhiteSpaceMode ws,
        BreakMode breakMode,
        CharacterWrapping wrapping,
        bool firstLine,
        Hanging hanging,
        double endEdge,
        double fontSize,
        FontSpec spec,
        double lineHeight,
        double baseline,
        double letterSpacing,
        double wordSpacing,
        ref Hyphenation? continuation,
        List<(TextBox Owner, int Index)> fragments,
        List<InlineEdges> endEdges,
        ref double cursorX,
        ref double cursorY,
        ref double currentLineHeight,
        ref double pendingStartEdge,
        ref UnbreakableWords? openWords)
    {
        if (token.Text.Length == 0)
        {
            return true;
        }

        // A preserved tab can shrink when a ruby note extends over it.
        // Do not pull the next glyph into the part reserved for that tab.
        if (!token.IsSpace && _lineStates.Peek() is { RubyClearance.TabEnd: > 0 } state
            && state.RubyClearance.Line == state.Lines.Count)
        {
            cursorX = Math.Max(cursorX, state.RubyClearance.TabEnd);
        }
        var lineOrigin = LineLeft;
        var contentX = cursorX - pendingStartEdge;
        var atLineStart = contentX <= lineOrigin + 0.0001;

        if (token.IsSpace)
        {
            // In collapsing modes (white-space: normal/nowrap/pre-line) a
            // collapsed space that would lead a line contributes nothing
            // visible, so drop it (CSS Text 3 §4.1.1 trimming).
            var separator = WhiteSpaceMode.IsOtherSpaceSeparator(token.Text[0]);
            if (!separator && !ws.PreserveSpaces && (atLineStart || HasCollapsingSpace(fragments, cursorY, _lineStates.Peek().CollapseBoundary)))
            {
                // A space can collapse against a nowrap sibling and still
                // supply a break opportunity before the following word.
                if (ws.Wrap && !atLineStart)
                {
                    openWords = null;
                }
                return true;
            }

            if (token.Text[0] == '\u3000')
            {
                TrimPunctuation(owner, ref token, style, fragments, fontSize, spec, letterSpacing,
                    atLineStart, pendingStartEdge == 0, ref cursorX, cursorY);
                HangPunctuation(token, hanging, fontSize, spec, letterSpacing, _lineStates.Peek(),
                    atLineStart, pendingStartEdge == 0, ref cursorX);
            }
            var spaceWidth = token.IsTab
                ? TabAdvance(cursorX + RtlTabOffset(style), token.Advance, fontSize, spec, UsesUprightGlyphs(style))
                : token.Advance + wordSpacing * token.SpaceCount;

            // A preserved tab cannot hang under white-space:pre, so it wraps at
            // a break opportunity before it rather than overflowing the line.
            if (token.IsTab && !ws.Wrap && cursorX + spaceWidth > LineRight + WrapTolerance
                && !atLineStart && openWords is null
                && CollapsedSpaceWidthBefore(fragments, cursorX, cursorY).HasValue)
            {
                BreakLine(ref cursorY, ref currentLineHeight, lineHeight);
                cursorX = LineLeft + pendingStartEdge;
                spaceWidth = TabAdvance(cursorX + RtlTabOffset(style), token.Advance, fontSize, spec, UsesUprightGlyphs(style));
            }

            if (ws.BreakSpaces && ws.Wrap && cursorX + spaceWidth > LineRight + WrapTolerance)
            {
                // Break-spaces keeps the first space with the preceding word
                // unless line-break:anywhere also allows a break before it.
                if (wrapping != CharacterWrapping.Anywhere && openWords is { } wordsBeforeSpace)
                {
                    TryMoveWordsToNextLine(wordsBeforeSpace, spaceWidth, lineHeight, lineOrigin,
                        fragments, endEdges, ref cursorX, ref cursorY, ref currentLineHeight);
                }
                if (cursorX > LineLeft && cursorX + spaceWidth > LineRight + WrapTolerance
                    && (openWords is null || wrapping == CharacterWrapping.Anywhere || breakMode != BreakMode.None))
                {
                    BreakLine(ref cursorY, ref currentLineHeight, lineHeight);
                    cursorX = LineLeft + pendingStartEdge;
                }

                if (firstLine && _lineStates.Peek().Lines.Count != 0)
                {
                    return false;
                }
                if (token.IsTab)
                {
                    spaceWidth = TabAdvance(cursorX + RtlTabOffset(style), token.Advance, fontSize, spec, UsesUprightGlyphs(style));
                }
            }

            if (separator && ws.Wrap && IsGlueSeparator(token.Text[0]) && wrapping != CharacterWrapping.Anywhere)
            {
                openWords = openWords is { } glued
                    ? glued with { LastWord = token.Text, AfterSpace = false }
                    : new UnbreakableWords(fragments.Count, pendingStartEdge, token.Text, AfterSpace: false, lineHeight);
            }
            else
            {
                openWords = !ws.Wrap && openWords is { } spaced
                    ? spaced with { AfterSpace = true }
                    : null;
            }

            AddFragment(owner, fragments,
                new TextFragment(token.Text, cursorX, cursorY, spaceWidth, currentLineHeight, baseline, token.Shaped) { Form = token.Form });
            cursorX += spaceWidth;
            pendingStartEdge = 0;
            _lineStates.Peek().PlaceContent();
            return true;
        }

        var plan = continuation;
        continuation = null;
        if (plan is not null)
        {
            if (plan.Start == plan.Word.Length)
            {
                return true;
            }
            var suffix = plan.JoinsAt(plan.Start) ? string.Concat("\u200d", plan.Word.AsSpan(plan.Start)) : plan.Word[plan.Start..];
            token = ShapeWordPart(suffix, fontSize, spec, letterSpacing, token.Cells is not null);
        }
        var originalShape = token.Shaped;
        var punctuation = token.Form == VerticalForm.Combined ? Punctuation.None : TrimPunctuation(owner, ref token, style, fragments, fontSize, spec, letterSpacing,
            atLineStart, pendingStartEdge == 0, ref cursorX, cursorY);
        var width = token.Advance;
        var line = _lineStates.Peek();
        var hangingEnd = HangPunctuation(token, hanging, fontSize, spec, letterSpacing, line,
            atLineStart, pendingStartEdge == 0, ref cursorX);
        var replacesSpace = false;
        var spacing = atLineStart || pendingStartEdge != 0 || token.Form == VerticalForm.Combined ? 0
            : SpacingBefore(fragments, owner, token.Text, style, cursorX, cursorY, out replacesSpace);
        var expanded = lineHeight <= currentLineHeight || !line.Floats.Context.HasShapes
            || line.TryExpandBand(cursorY, line.UsedHeight(lineHeight), spacing + width - hangingEnd, ref cursorX);
        if (expanded)
        {
            lineOrigin = LineLeft;
            contentX = cursorX - pendingStartEdge;
        }

        // Sub-pixel tolerance: when a box is sized to its own max-content width
        // (e.g. a shrink-to-fit flex item), the sum of word advances equals the
        // available width exactly in theory, but float accumulation can push the
        // final word a hair over and trigger a spurious wrap. Allow a fraction
        // of a pixel of slack so exact-fit content stays on one line.
        // A nowrap group can move as a unit when it meets a float. Text
        // that preserves spaces keeps its existing break and overflow rules.
        var retryNowrap = !ws.Wrap && ws.CollapseSpaces && line.HasFloats;
        var followsBreakableSpace = openWords is null && !atLineStart
            && CollapsedSpaceWidthBefore(fragments, cursorX, cursorY).HasValue;
        // CSS Text 4 §5. At a character boundary the nearest common
        // ancestor controls wrapping, even between two nowrap spans.
        var boundaryWrap = ws.Wrap;
        var emergency = ws.Wrap && breakMode != BreakMode.None;
        if (openWords is { AfterSpace: false } && fragments.Count != 0 && fragments[^1].Owner is { Parent: not null } prior
            && !ReferenceEquals(prior, owner) && CommonStyle(prior, owner) is { } common)
        {
            boundaryWrap = WhiteSpaceMode.Resolve(common).Wrap;
            wrapping = LineBreakRules.CharacterWrappingFor(common);
            emergency = boundaryWrap && ResolveBreakMode(common, line.IsMinContentProbe) != BreakMode.None;
        }
        var mayWrapGroup = boundaryWrap || followsBreakableSpace || openWords is { MayWrapBefore: true } or { EmergencyFragment: >= 0 }
            || retryNowrap && WhiteSpaceMode.Resolve(line.ContainerStyle).Wrap;
        var overflows = (mayWrapGroup || (retryNowrap && line.Narrowed))
            && (!expanded || cursorX + spacing + width + endEdge - hangingEnd > LineRight + WrapTolerance);

        var following = plan?.Following ?? token.JoinedBreaks?.Following ?? 0;
        if (ws.Wrap && (token.Form == VerticalForm.Sideways || token.Cells is not null)
            && (overflows || following > 0 && cursorX + spacing + width + following > LineRight + WrapTolerance))
        {
            plan ??= token.JoinedBreaks?.Restart()
                ?? Hyphenation.Create(owner, line.ContainerStyle, token.Text, token.SoftSource, line.ConsecutiveHyphens);
            if (plan is not null && HyphenatedPrefix(plan, LineRight - cursorX - spacing, fontSize, spec, letterSpacing,
                atLineStart && breakMode == BreakMode.None && !line.Narrowed, token.Cells is not null) is { } prefix)
            {
                continuation = plan;
                token = prefix;
                width = prefix.Advance;
                hangingEnd = 0;
                overflows = false;
            }
        }

        // A word that meets the previous one with no space between them, as
        // across adjacent inline boxes, starts a line only where a break
        // between their characters is allowed (CSS Text 3 §5.1).
        UnbreakableWords? joinedTo = openWords is { } open
            && (!boundaryWrap || (!open.AfterSpace && !LineBreakRules.IsBreakBetweenWords(open.LastWord, token.Text, wrapping)))
                ? open
                : null;
        if (joinedTo is { } words && overflows)
        {
            var nextWidth = spacing + width + endEdge - hangingEnd;
            var moved = TryMoveWordsToNextLine(words, nextWidth, lineHeight, lineOrigin,
                fragments, endEdges, ref cursorX, ref cursorY, ref currentLineHeight, mayWrapGroup, retry: retryNowrap);
            if ((!moved || cursorX + nextWidth > LineRight + WrapTolerance) && cursorX - pendingStartEdge > LineLeft)
            {
                // Exhaust ordinary opportunities first. A nowrap box may
                // overflow only after its first word has already fitted.
                if (emergency)
                {
                    BreakLine(ref cursorY, ref currentLineHeight, lineHeight);
                    cursorX = LineLeft + pendingStartEdge;
                    joinedTo = null;
                }
                else if (words.EmergencyFragment >= 0)
                {
                    var tail = words with
                    {
                        FirstFragment = words.EmergencyFragment,
                        LeadingEdge = words.EmergencyEdge,
                        EmergencyFragment = -1,
                    };
                    if (TryMoveWordsToNextLine(tail, nextWidth, lineHeight, LineLeft, fragments, endEdges,
                        ref cursorX, ref cursorY, ref currentLineHeight))
                    {
                        joinedTo = tail;
                    }
                }
            }
        }
        else if (joinedTo is null && mayWrapGroup && overflows && contentX > lineOrigin)
        {
            // Soft-wrap: move to a new line before this word.
            BreakLine(ref cursorY, ref currentLineHeight, lineHeight);
            cursorX = LineLeft + pendingStartEdge;
        }

        if (firstLine && line.Lines.Count != 0)
        {
            return false;
        }
        currentLineHeight = Math.Max(currentLineHeight, lineHeight);
        if (!expanded)
        {
            line.TryExpandBand(cursorY, line.UsedHeight(currentLineHeight), 0, ref cursorX, allowOverflow: true);
        }

        var leadingEdge = pendingStartEdge;
        var firstFragment = fragments.Count;

        // A token wider than an empty line can use an emergency opportunity.
        var lineHasContent = cursorX - pendingStartEdge > LineLeft + 0.0001;
        if (!lineHasContent)
        {
            spacing = 0;
            if (!atLineStart && (punctuation & Punctuation.Opening) != 0)
            {
                // A punctuation pair no longer shares a line after a wrap.
                var shape = TrimsOpening(style?.Get(PropertyId.TextSpacingTrim), line)
                    ? HalfWidthShape(token.Text, width, fontSize, spec, letterSpacing) ?? token.Shaped
                    : originalShape;
                width = shape.Advance;
                token = token with { Advance = width, Shaped = shape };
            }
        }
        else if (spacing != 0)
        {
            cursorX += spacing;
            if (replacesSpace)
            {
                var (previous, position) = fragments[^1];
                var space = previous.Fragments[position];
                previous.Fragments[position] = space with { Width = space.Width + spacing };
                spacing = 0;
            }
        }
        if ((ws.Wrap || retryNowrap) && !lineHasContent)
        {
            FitLine(width - hangingEnd, ref cursorX, ref cursorY);
        }

        if (plan is not null && continuation is null && !lineHasContent && cursorX + width + following > LineRight + WrapTolerance
            && HyphenatedPrefix(plan, LineRight - cursorX, fontSize, spec, letterSpacing, breakMode == BreakMode.None, token.Cells is not null) is { } shorter)
        {
            continuation = plan;
            token = shorter;
            width = token.Advance;
        }

        pendingStartEdge = 0;
        _lineStates.Peek().PlaceContent();
        if (hangingEnd != 0 && (hanging & Hanging.AllowEnd) != 0 && cursorX + width <= LineRight + WrapTolerance)
        {
            hangingEnd = 0;
        }
        if (token.Cells is { } cells)
        {
            var x = cursorX;
            foreach (var cell in cells)
            {
                AddFragment(owner, fragments, new TextFragment(cell.Text, x, cursorY, cell.Advance, currentLineHeight, baseline, cell.Shaped)
                    { LeadingAutospace = spacing, Form = cell.Form });
                x += cell.Advance;
                spacing = 0;
            }
        }
        else if (continuation is not null)
        {
            AddFragment(owner, fragments, new TextFragment(token.Text, cursorX, cursorY, width, currentLineHeight, baseline, token.Shaped)
                { LeadingAutospace = spacing });
        }
        if (continuation is not null)
        {
            BreakLine(ref cursorY, ref currentLineHeight, lineHeight, hyphenated: true);
            cursorX = LineLeft;
            openWords = null;
            return !firstLine;
        }
        if (ws.Wrap && token.Form == VerticalForm.Sideways && breakMode != BreakMode.None && width > line.Right - line.CloneEnd - LineLeft && !lineHasContent)
        {
            LayoutBrokenWord(owner, token.Text, fontSize, spec,
                lineHeight, baseline, letterSpacing,
                fragments, ref cursorX, ref cursorY, ref currentLineHeight);

            // Only the last slice shares a line with what follows.
            openWords = new UnbreakableWords(fragments.Count - 1, 0, token.Text, AfterSpace: false, lineHeight);
            return true;
        }

        if (token.Cells is null)
        {
            AddFragment(owner, fragments,
                new TextFragment(token.Text, cursorX, cursorY, width, currentLineHeight, baseline, token.Shaped)
                { LeadingAutospace = spacing, Form = token.Form, HangingEnd = hangingEnd });
        }
        cursorX += width;
        if (joinedTo is { } preceding && emergency && !ws.Wrap)
        {
            joinedTo = preceding with { EmergencyFragment = firstFragment, EmergencyEdge = leadingEdge };
        }
        openWords = joinedTo is { } joined
            ? joined with { LastWord = token.Text, AfterSpace = false, LineHeight = Math.Max(joined.LineHeight, lineHeight) }
            : new UnbreakableWords(firstFragment, leadingEdge, token.Text, AfterSpace: false, lineHeight,
                MayWrapBefore: followsBreakableSpace || boundaryWrap && !ws.Wrap);
        return true;
    }

    /// <summary>
    /// Breaks the line before <paramref name="words"/> and moves their
    /// fragments, and the end edges of inline boxes that closed after them,
    /// onto the new line, so a word <paramref name="nextWidth"/> wide that is
    /// joined to them can follow. A nowrap group at the line start can also
    /// retry the current line below a float.
    /// </summary>
    private bool TryMoveWordsToNextLine(
        UnbreakableWords words,
        double nextWidth,
        double lineHeight,
        double lineOrigin,
        List<(TextBox Owner, int Index)> fragments,
        List<InlineEdges> endEdges,
        ref double cursorX,
        ref double cursorY,
        ref double currentLineHeight,
        bool mayWrap = true,
        bool retry = false)
    {
        var (firstOwner, firstIndex) = fragments[words.FirstFragment];
        var first = firstOwner.Fragments[firstIndex];
        var start = first.X - words.LeadingEdge;
        if (first.Y != cursorY)
        {
            return false;
        }

        var movedWidth = cursorX - start;
        var oldY = cursorY;
        var startsLater = start > lineOrigin + 0.0001;
        if (startsLater)
        {
            if (!mayWrap)
            {
                return false;
            }

            BreakLine(ref cursorY, ref currentLineHeight, Math.Max(lineHeight, words.LineHeight), floatsBefore: words.FirstFragment);
            cursorX = LineLeft + movedWidth;
        }
        else if (!retry)
        {
            return false;
        }

        FitLine(nextWidth, ref cursorX, ref cursorY);
        if (cursorY == oldY && !startsLater)
        {
            return false;
        }

        var dx = cursorX - movedWidth - start;
        var dy = cursorY - oldY;
        for (var i = words.FirstFragment; i < fragments.Count; i++)
        {
            var (owner, index) = fragments[i];
            var fragment = owner.Fragments[index];
            owner.Fragments[index] = fragment with { X = fragment.X + dx, Y = fragment.Y + dy };
        }

        for (var i = endEdges.Count - 1; i >= 0 && endEdges[i].FragmentCount > words.FirstFragment; i--)
        {
            endEdges[i].Box.EndEdgeX += dx;
        }

        return true;
    }

    /// <summary>
    /// The words placed since the last soft wrap opportunity, which move to
    /// the next line together. <paramref name="FirstFragment"/> indexes the
    /// first word's fragment in the line's fragment list.
    /// <paramref name="LeadingEdge"/> is the inline-box start padding and
    /// border placed just before that word. <paramref name="AfterSpace"/> is
    /// true when a space that cannot wrap follows <paramref name="LastWord"/>.
    /// <paramref name="LineHeight"/> is the tallest line height among the words.
    /// </summary>
    private readonly record struct UnbreakableWords(int FirstFragment, double LeadingEdge, string LastWord, bool AfterSpace,
        double LineHeight, bool MayWrapBefore = false, int EmergencyFragment = -1, double EmergencyEdge = 0);

    /// <summary>
    /// Break an over-long unbreakable token across lines one character at a time
    /// (CSS Text 3 §6.2 emergency breaking via <c>overflow-wrap</c>/<c>word-break</c>).
    /// Each emitted slice is re-shaped from its substring so the painter gets a
    /// faithful glyph run.
    /// </summary>
    private void LayoutBrokenWord(
        TextBox owner,
        string word,
        double fontSize,
        FontSpec spec,
        double lineHeight,
        double baseline,
        double letterSpacing,
        List<(TextBox Owner, int Index)> fragments,
        ref double cursorX,
        ref double cursorY,
        ref double currentLineHeight)
    {
        var start = 0;
        while (start < word.Length)
        {
            var count = 0;
            double sliceWidth = 0;
            // Accumulate characters until adding one more would overflow.
            while (start + count < word.Length)
            {
                var ch = word[start + count].ToString();
                var chW = _measurer.MeasureWidth(ch, fontSize, spec) + letterSpacing;
                if (count > 0 && cursorX + sliceWidth + chW > PhysicalLineRight)
                {
                    break;
                }

                sliceWidth += chW;
                count++;
            }
            if (count == 0)
            {
                count = 1; // always make progress
            }

            var slice = word.Substring(start, count);
            var shaped = _measurer.Shape(slice, fontSize, spec).WithLetterSpacing(slice, letterSpacing);
            var w = shaped.Advance;
            AddFragment(owner, fragments,
                new TextFragment(slice, cursorX, cursorY, w, currentLineHeight, baseline, shaped));
            cursorX += w;
            start += count;

            if (start < word.Length)
            {
                BreakLine(ref cursorY, ref currentLineHeight, lineHeight);
                cursorX = LineLeft;
            }
        }
    }

    // ---- CSS Text 3 helpers -------------------------------------------------

    /// <summary>
    /// One layout token produced by <see cref="Tokenize"/>: either a word (the
    /// non-space characters up to the next soft wrap opportunity), a run of preserved spaces, or a
    /// single tab. Carries letter spacing in both the glyphs and advance;
    /// word spacing and tab stops depend on placement.
    /// </summary>
    private readonly record struct Token(
        string Text,
        ShapedRun Shaped,
        double Advance,
        bool IsSpace,
        bool IsTab,
        int SpaceCount,
        string? SoftSource = null,
        Hyphenation? JoinedBreaks = null,
        VerticalForm Form = VerticalForm.Sideways,
        Token[]? Cells = null);

    // Most segments fit inline. A large paragraph only keeps its final
    // token array. Return temporary storage even when shaping fails.
    [System.Runtime.CompilerServices.InlineArray(8)]
    private struct ShortSegment
    {
        private Token _first;
    }

    private ref struct TokenBuffer
    {
        private ShortSegment _short;
        private Token[]? _rented;
        private int _count;

        public void Add(Token token)
        {
            Span<Token> buffer = _rented is null ? _short : _rented;
            if (_count == buffer.Length)
            {
                var larger = ArrayPool<Token>.Shared.Rent(checked(buffer.Length * 2));
                buffer.CopyTo(larger);
                if (_rented is not null)
                {
                    ArrayPool<Token>.Shared.Return(_rented, clearArray: true);
                }
                _rented = larger;
                buffer = larger;
            }
            buffer[_count++] = token;
        }

        public readonly Token[] ToArray()
        {
            ReadOnlySpan<Token> buffer = _rented is null ? _short : _rented;
            return buffer[.._count].ToArray();
        }

        public readonly void Dispose()
        {
            if (_rented is not null)
            {
                ArrayPool<Token>.Shared.Return(_rented, clearArray: true);
            }
        }
    }

    /// <summary>
    /// Split a run into tokens honouring the resolved white-space mode, shaping
    /// the whole segment <em>once</em> and slicing each word out of it (the
    /// per-run shape optimisation: a 9-word paragraph fires the shaper once, not
    /// 10×). Slicing relies on a 1:1 glyph-to-character mapping; when that does
    /// not hold (ligatures, combining marks, surrogate pairs) we fall back to
    /// shaping each word on its own. Tabs expand to the next tab-stop; runs of
    /// spaces are kept verbatim in preserving modes and collapsed to a single
    /// space in collapsing modes (e.g. pre-line).
    /// </summary>
    private Token[] Tokenize(
        string segment,
        WhiteSpaceMode ws,
        double tabSize,
        double fontSize,
        FontSpec spec,
        double letterSpacing,
        CharacterWrapping wrapping,
        bool justify,
        bool punctuation,
        int vertical,
        bool joinUpright,
        ref ShapedRun? spaceShape)
    {
        if (segment.Length == 0)
        {
            return [];
        }

        // Collapsed spaces get a separate advance below. Exclude edge spaces
        // so omitted trailing glyphs and kerning against a leading space do
        // not change the shaping of the adjacent word.
        var content = segment.AsSpan();
        if (ws.CollapseSpaces)
        {
            content = content.TrimStart(" \t");
        }
        var startOffset = segment.Length - content.Length;
        var shapingLength = ws.CollapseSpaces ? content.TrimEnd(" \t").Length : content.Length;
        var forms = VerticalForms(segment, vertical);
        ShapedRun? whole = null;
        if (_measurer is not DefaultTextMeasurer && shapingLength > 0 && !segment.Contains('\u00ad')
            && (forms is null || !forms.AsSpan().ContainsAnyExcept((byte)0)))
        {
            var shapingText = segment.Substring(startOffset, shapingLength);
            whole = _measurer.Shape(shapingText, fontSize, spec).WithLetterSpacing(shapingText, letterSpacing);
        }
        var sliced = whole is { GlyphsInSourceOrder: true } && whole.Glyphs.Length == shapingLength ? whole : null;
        using var tokens = new TokenBuffer();

        var i = 0;
        while (i < segment.Length)
        {
            var c = segment[i];
            var form = forms?[i] ?? 0;
            if (form >= 2)
            {
                var length = form == 2 ? segment.Length : form - 2;
                tokens.Add(Compose(segment.Substring(i, length), fontSize, spec));
                i += length;
                continue;
            }
            if (form == 1 && c is not (' ' or '\t' or '\u00ad') && !ShapedRun.IsBidiControl(c))
            {
                if (joinUpright && char.IsLetter(segment, i))
                {
                    var start = i;
                    do
                    {
                        i += StringInfo.GetNextTextElementLength(segment.AsSpan(i));
                    }
                    while (i < segment.Length && forms![i] == 1
                        && (segment[i] == '\u00ad' || char.IsLetter(segment, i))
                        && !LineBreakRules.IsBreakBetweenCharacters(segment, i, wrapping));
                    var source = segment[start..i];
                    var plain = source.Replace("\u00ad", "", StringComparison.Ordinal);
                    tokens.Add(UprightWord(plain, fontSize, spec, letterSpacing) with
                    {
                        SoftSource = ReferenceEquals(source, plain) ? null : source,
                    });
                    continue;
                }
                tokens.Add(UprightUnit(segment, ref i, fontSize, spec, letterSpacing));
                continue;
            }
            if (ws.PreserveSpaces && c == '\t')
            {
                // Tab: advance to the next multiple of tab-size (CSS Text 3 §6.4).
                var tabShape = sliced?.Slice(i, i + 1, "\t") ?? _measurer.Shape("\t", fontSize, spec);
                tokens.Add(new Token("\t", tabShape, tabSize, IsSpace: true, IsTab: true, SpaceCount: 0));
                i++;
                continue;
            }
            if (c == ' ' || c == '\t')
            {
                // Run of whitespace. In collapsing modes (e.g. pre-line) a run
                // of spaces becomes a single space; in preserving modes the run
                // is kept verbatim.
                var start = i++;
                while (!ws.BreakSpaces && !(form == 1 && ws.PreserveSpaces) && i < segment.Length && (segment[i] == ' ' || (!ws.PreserveSpaces && segment[i] == '\t')))
                {
                    i++;
                }

                if (form == 1)
                {
                    var shaped = spaceShape ??= _measurer.Shape(" ", fontSize, spec);
                    tokens.Add(new Token(" ", shaped, fontSize + letterSpacing, true, false, 1, Form: VerticalForm.Upright));
                }
                else if (ws.PreserveSpaces)
                {
                    var spaces = i - start == 1 ? " " : segment[start..i];
                    var shaped = sliced?.Slice(start, i, spaces) ?? _measurer.Shape(spaces, fontSize, spec).WithLetterSpacing(spaces, letterSpacing);
                    // Without a glyph for every space, the run's advance may
                    // account for only one. Preserve the authored count.
                    var advance = shaped.Glyphs.Length < spaces.Length
                        ? (spaceShape ??= _measurer.Shape(" ", fontSize, spec).WithLetterSpacing(" ", letterSpacing)).Advance * spaces.Length
                        : shaped.Advance;
                    tokens.Add(new Token(spaces, shaped, advance, IsSpace: true, IsTab: false, SpaceCount: spaces.Length));
                }
                else
                {
                    // Collapsed: a single space; its exact glyph data is unused
                    // by the painter (whitespace-only fragments are skipped).
                    var shaped = spaceShape ??= _measurer.Shape(" ", fontSize, spec).WithLetterSpacing(" ", letterSpacing);
                    tokens.Add(new Token(" ", shaped, shaped.Advance, IsSpace: true, IsTab: false, SpaceCount: 1));
                }
                continue;
            }

            // Other Unicode space separators keep their advance even when
            // ordinary spaces are collapsed. A separate fragment lets a
            // line hang the separator without losing its paint geometry.
            if (Separates(c, ws))
            {
                var space = segment.Substring(i, 1);
                var shaped = sliced?.Slice(i - startOffset, i + 1 - startOffset, space) ?? _measurer.Shape(space, fontSize, spec).WithLetterSpacing(space, letterSpacing);
                tokens.Add(new Token(space, shaped, shaped.Advance, IsSpace: true, IsTab: false, SpaceCount: 0));
                i++;
                continue;
            }

            // Word: a run of non-space characters up to the next space or
            // soft wrap or spacing opportunity. A spacing boundary alone
            // does not permit a break in a non-wrapping run.
            var wordStart = i;
            while (i < segment.Length && segment[i] != ' ' && segment[i] != '\t' && !Separates(segment[i], ws))
            {
                if (i > wordStart && forms is not null && forms[i] != 0)
                {
                    break;
                }
                // A no-break space is a justification opportunity, even though
                // the words beside it still form one unbreakable sequence.
                if (justify && segment[i] == '\u00a0')
                {
                    if (i == wordStart)
                    {
                        i++;
                    }
                    break;
                }
                if (ws.Wrap && wrapping is CharacterWrapping.BreakAll or CharacterWrapping.Anywhere)
                {
                    var unitStart = i;
                    i += StringInfo.GetNextTextElementLength(segment.AsSpan(i));
                    if (LineBreakRules.CanBreakAfterUnit(segment, unitStart, i, wrapping))
                    {
                        break;
                    }
                }
                else
                {
                    i++;
                    if (LineBreakRules.IsBreakAfterHyphen(segment, i)
                        || (ws.Wrap && LineBreakRules.IsBreakBetweenCharacters(segment, i, wrapping))
                        || SpacingBoundary(segment, i, punctuation))
                    {
                        break;
                    }
                }
            }

            var word = segment[wordStart..i];
            string? softSource = null;
            if (word.Contains('\u00ad'))
            {
                softSource = word;
                word = word.Replace("\u00ad", "", StringComparison.Ordinal);
                if (word.Length == 0)
                {
                    continue;
                }
            }
            // A fullwidth punctuation mark can carry a negative GPOS
            // offset from halt. Preserve it when splitting at the mark.
            var wordShaped = (FullWidthPunctuation(word[0])
                ? sliced?.SliceWithinWord(wordStart - startOffset, i - startOffset, word)
                : sliced?.Slice(wordStart - startOffset, i - startOffset, word))
                ?? (word.Length == shapingLength ? whole : null)
                ?? _measurer.Shape(word, fontSize, spec).WithLetterSpacing(word, letterSpacing);
            tokens.Add(new Token(word, wordShaped, wordShaped.Advance, IsSpace: false, IsTab: false, SpaceCount: 0, softSource));
        }

        return tokens.ToArray();
    }

    private Token? HyphenatedPrefix(Hyphenation plan, double available, double size, FontSpec spec, double spacing, bool allowOverflow, bool upright)
    {
        if (_lineStates.Peek().ConsecutiveHyphens >= plan.Limit || plan.Next >= plan.Offsets.Length)
        {
            return null;
        }

        // Include the mark in shaping. A custom mark can contain several
        // glyphs and can change the kerning of the last visible letter.
        Token? best = null;
        var next = plan.Next;
        var leading = plan.JoinsAt(plan.Start) ? "\u200d" : "";
        var mark = plan.Mark ?? DefaultHyphen(size, spec);
        while (next < plan.Offsets.Length)
        {
            var end = plan.Offsets[next];
            var joiner = plan.JoinsAt(end) ? "\u200d" : "";
            var text = string.Concat(leading, plan.Word.AsSpan(plan.Start, end - plan.Start), joiner, mark);
            var part = ShapeWordPart(text, size, spec, spacing, upright);
            if (part.Advance > available + WrapTolerance)
            {
                if (best is null && allowOverflow)
                {
                    best = part;
                    next++;
                }
                break;
            }
            best = part;
            next++;
        }
        if (best is not null)
        {
            plan.Start = plan.Offsets[next - 1];
            plan.Next = next;
        }
        return best;
    }

    private string DefaultHyphen(double size, FontSpec spec)
        => _measurer.Shape("\u2010", size, spec).FallbackBounds is null ? "\u2010" : "-";

    private Token ShapeWordPart(string text, double size, FontSpec spec, double spacing, bool upright = false)
    {
        if (upright)
        {
            return UprightWord(text, size, spec, spacing);
        }
        var shaped = _measurer.Shape(text, size, spec).WithLetterSpacing(text, spacing);
        return new Token(text, shaped, shaped.Advance, false, false, 0);
    }

    private static bool Separates(char c, WhiteSpaceMode mode)
        => WhiteSpaceMode.IsOtherSpaceSeparator(c) && (!mode.BreakSpaces || !IsGlueSeparator(c));

    private static bool IsGlueSeparator(char c) => c is '\u2007' or '\u202F';

    /// <summary>
    /// Resolve <c>letter-spacing</c> / <c>word-spacing</c> to px. The initial
    /// keyword <c>normal</c> is zero extra spacing. Percentages use the
    /// font size of the element that lays out the text (CSS Text 4 §8).
    /// </summary>
    private double ResolveSpacing(ComputedStyle? style, PropertyId id, double fontSize)
    {
        if (style is null)
        {
            return 0;
        }

        return style.Get(id) switch
        {
            CssKeyword { Name: "normal" } => 0,
            CssLength len => ToPxRelative(len, fontSize),
            CssNumber n => n.Value,
            CssPercentage pct => fontSize * pct.Value / 100d,
            CssCalc calc => Block.BlockLayout.ResolveCalcPx(calc, fontSize, _viewport) ?? 0,
            _ => 0,
        };
    }

    // CSS Text 3 §8.1. An anonymous block after an in-flow block continues
    // its parent. Anonymous flex and grid items have their own first line.
    private static bool IsFirstFormattedLine(Box.Box container)
    {
        if (container is AnonymousBlockBox { Parent: { } parent }
            && !Block.BlockLayout.IsFlexContainer(parent.Style) && !Block.BlockLayout.IsGridContainer(parent.Style))
        {
            return IsBlockEdge(parent, container, reverse: false);
        }

        return true;
    }

    private static bool IsBlockEdge(Box.Box parent, Box.Box container, bool reverse)
    {
        for (var i = 0; i < parent.Children.Count; i++)
        {
            var child = parent.Children[reverse ? parent.Children.Count - 1 - i : i];
            if (child == container)
            {
                return true;
            }
            if (child is MarkerBox { Position: MarkerPosition.Outside }
                || Block.BlockLayout.IsOutOfFlow(child.Style) || Block.BlockLayout.IsFloat(child.Style))
            {
                continue;
            }
            if (child is not AnonymousBlockBox anonymous || HasFormattedLine(anonymous))
            {
                break;
            }
        }
        return false;
    }

    // A list marker and collapsible white space can form an anonymous
    // block before a real block child without generating a line box.
    private static bool HasFormattedLine(AnonymousBlockBox anonymous)
    {
        foreach (var item in anonymous.Children)
        {
            if (item is TextBox text)
            {
                if (HasLineContent(text.Text.AsSpan(), text.Style ?? anonymous.Style))
                {
                    return true;
                }
            }
            else if (item is not MarkerBox { Position: MarkerPosition.Outside }
                && !Block.BlockLayout.IsOutOfFlow(item.Style) && !Block.BlockLayout.IsFloat(item.Style))
            {
                return true;
            }
        }
        return false;
    }

    private readonly record struct TextIndent(double Length, bool Hanging, bool EachLine)
    {
        public double At(bool first, bool forced) => (first || (EachLine && forced)) != Hanging ? Length : 0;
    }

    private TextIndent ResolveTextIndent(ComputedStyle? style, double fontSize, double availableWidth)
    {
        var value = style?.Get(PropertyId.TextIndent);
        var hanging = false;
        var eachLine = false;
        if (value is CssValueList { Values: [var length, _, ..] } list)
        {
            value = length;
            hanging = list.Values[1] is CssKeyword { Name: "hanging" };
            eachLine = list.Values[^1] is CssKeyword { Name: "each-line" };
        }

        // A percentage contributes zero during intrinsic sizing. Keep the
        // absolute part of a mixed calc() even when there is no basis.
        var width = Block.IntrinsicSizes.PercentageBasis(availableWidth) ?? 0;
        var indent = value switch
        {
            CssLength len => ToPxRelative(len, fontSize),
            CssPercentage pct => width * pct.Value / 100d,
            CssCalc calc => Block.BlockLayout.ResolveCalcPx(calc, width, _viewport) ?? 0,
            CssNumber n => n.Value,
            _ => 0,
        };
        return new TextIndent(indent, hanging, eachLine);
    }

    /// <summary>
    /// Resolve <c>tab-size</c> to px. A bare number is that many advance widths
    /// of the space (U+0020) glyph; a length is used directly (CSS Text 3 §6.4).
    /// </summary>
    private double TabAdvance(double inlinePosition, double interval, double fontSize, FontSpec spec, bool upright)
    {
        if (interval <= 0)
        {
            return 0;
        }

        var nextStop = (Math.Floor(inlinePosition / interval) + 1) * interval;
        var advance = nextStop - inlinePosition;
        // CSS Text 3 §4.2 skips the nearest stop when it is less than half a ch
        // away. CSS Values 4 §5.1.1 falls back to 0.5em, or 1em upright, when
        // the font has no 0 glyph.
        var digit = _measurer.MeasureWidth("0", fontSize, spec);
        var halfCh = digit > 0 ? digit / 2 : fontSize / 4;
        if (upright)
        {
            // Upright text uses the 1em fallback for a font without a 0 glyph.
            halfCh = Math.Max(halfCh, fontSize / 2);
        }
        return advance < halfCh ? advance + interval : advance;
    }

    private static bool UsesUprightGlyphs(ComputedStyle? style)
        => style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" }
            && style?.Get(PropertyId.TextOrientation) is CssKeyword { Name: "upright" };

    // CSS Text 4 §4.3.2 anchors tab stops at the block's starting content
    // edge, which is the right edge in right-to-left text.
    private double RtlTabOffset(ComputedStyle? style)
        => style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }
            ? _lineStates.Peek().Width - LineRight
            : 0;

    private double ResolveTabSize(ComputedStyle? style, double fontSize, ComputedStyle? container)
    {
        if (style?.Get(PropertyId.TabSize) is CssLength len)
        {
            return ToPxRelative(len, fontSize);
        }

        // CSS Text 3 §4.2. A number counts spaces in the block's font.
        var block = container ?? style;
        var size = ResolveFontSize(block);
        var space = _measurer.MeasureWidth(" ", size, ResolveFontSpec(block));
        if (space <= 0)
        {
            space = size * 0.28;
        }
        space += ResolveSpacing(block, PropertyId.LetterSpacing, size) + ResolveSpacing(block, PropertyId.WordSpacing, size);
        return (style?.Get(PropertyId.TabSize) is CssNumber n ? n.Value : 8) * space;
    }

    /// <summary>
    /// Length-to-px that resolves <c>em</c> against the actual element font size
    /// (the shared <see cref="Block.BlockLayout.ToPx(CssLength, Size?)"/> assumes
    /// a 16px em). Other units defer to the shared helper.
    /// </summary>
    private double ToPxRelative(CssLength len, double fontSize)
        => len.Unit switch
        {
            CssLengthUnit.Em => len.Value * fontSize,
            CssLengthUnit.Rem => len.Value * 16d,
            _ => Block.BlockLayout.ToPx(len, _viewport),
        };

    /// <summary>How an over-long word may break inside itself.</summary>
    private enum BreakMode { None, Anywhere }

    /// <summary>CSS Text 3 §5.5: overflow-wrap adds emergency opportunities
    /// only when an otherwise unbreakable token overflows.</summary>
    private static BreakMode ResolveBreakMode(ComputedStyle? style, bool minContentProbe)
    {
        if (style is null)
        {
            return BreakMode.None;
        }

        // CSS Text 3 §5.2: the legacy word-break value implies overflow-wrap:anywhere.
        if (style.Get(PropertyId.WordBreak) is CssKeyword { Name: "break-word" }
            || (style.Get(PropertyId.OverflowWrap) is CssKeyword wrap
                && (wrap.Name == "anywhere" || (wrap.Name == "break-word" && !minContentProbe))))
        {
            return BreakMode.Anywhere;
        }

        return BreakMode.None;
    }

    /// <summary>
    /// Size an inline-block box before placing it on the line. Resolve its
    /// own box model, lays its children out within its content box, and sets
    /// its <see cref="Box.Box.Frame"/> in the enclosing anonymous block's
    /// content-coordinate space. The painter walks the box like any other
    /// block: background + border first, then children translated by our
    /// padding+border edge.
    /// </summary>
    /// <remarks>
    /// Per CSS 2.1 §10.1, an inline-block establishes a new block formatting
    /// context. We dispatch on the child mix:
    /// <list type="bullet">
    ///   <item>Any block-level child → nested <see cref="Block.BlockLayout"/>
    ///   pass (true BFC sub-pass, with anonymous-block wrapping already done
    ///   by <see cref="Tree.BoxTreeBuilder"/>).</item>
    ///   <item>Only inline-level non-text children (nested inline-blocks,
    ///   images, <c>&lt;br&gt;</c>, spans) → a recursive inline-formatting
    ///   sub-pass via <see cref="Layout(Box.Box, double)"/>, sized via a max-content
    ///   approximation so the inline-block shrinks-to-fit (CSS 2.1 §10.3.5).</item>
    ///   <item>Only text children → the lightweight
    ///   <see cref="LayoutAtomicContent"/> path that measures glyph widths
    ///   directly.</item>
    /// </list>
    /// </remarks>
    private void LayoutAtomic(InlineBox box, double availableWidth)
    {
        // An atomic inline establishes an independent formatting context: its
        // own line boxes are skipped by an enclosing line-clamp container.
        var layout = FloatLayout;
        var savedClamp = layout?.ActiveLineClamp;
        if (layout is not null)
        {
            layout.ActiveLineClamp = null;
        }

        try
        {
            LayoutAtomicBox(box, availableWidth);
        }
        finally
        {
            if (layout is not null)
            {
                layout.ActiveLineClamp = savedClamp;
            }
        }
    }

    private void LayoutAtomicBox(InlineBox box, double availableWidth)
    {
        if (box is MarkerBox marker)
        {
            var (markerWidth, markerHeight, margin) = InsideMarkerGeometry(marker);
            box.Margin = margin;
            box.Padding = Edges.Zero;
            box.Border = Edges.Zero;
            SetAtomicSize(box, markerWidth, markerHeight);
            return;
        }

        if (_lineStates.Peek().VerticalLines && FloatLayout is not null && !IsSingleLineFormControl(box) && !IsTextarea(box.Element))
        {
            var inlineContents = !HasBlockLevelChild(box);
            if (inlineContents && box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "horizontal-tb" }
                && !Block.BlockLayout.IsFlexContainer(box.Style) && !Block.BlockLayout.IsGridContainer(box.Style))
            {
                // The inline-block owns a horizontal formatting context.
                // Its children have no anonymous block for block layout.
                var blockSize = _percentageHeightBasis;
                _percentageHeightBasis = availableWidth;
                try
                {
                    LayoutHorizontalAtomic(box, blockSize ?? _viewport?.Width ?? availableWidth);
                }
                finally
                {
                    _percentageHeightBasis = blockSize;
                }
            }
            else
            {
                FloatLayout.LayoutVerticalFloatBox(box, availableWidth, _percentageHeightBasis ?? availableWidth,
                    measure: false, inlineContents: inlineContents);
            }
            var frame = box.Frame;
            box.Frame = new Rect(0, 0, frame.Height, frame.Width);
            return;
        }

        if (FloatLayout is not null && box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" }
            && !IsSingleLineFormControl(box) && !IsTextarea(box.Element)
            && !Block.BlockLayout.IsFlexContainer(box.Style) && !Block.BlockLayout.IsGridContainer(box.Style)
            && !Table.TableLayout.IsTable(box))
        {
            // The parent places an ordinary atomic border box. Only its
            // contents use the perpendicular inline axis.
            FloatLayout.LayoutVerticalFloatBox(box, _percentageHeightBasis ?? _viewport?.Height ?? availableWidth,
                availableWidth, measure: false, inlineContents: !HasBlockLevelChild(box),
                orthogonal: true, percentageHeight: _percentageHeightBasis);
            return;
        }

        LayoutHorizontalAtomic(box, availableWidth);
    }

    private void LayoutHorizontalAtomic(InlineBox box, double availableWidth)
    {
        ResolveAtomicBoxModel(box, availableWidth);

        if (Block.BlockLayout.IsGridContainer(box.Style) && !IsTextarea(box.Element))
        {
            // An inline grid participates as a single atomic box. Its own
            // tracks size the contents and supply its intrinsic widths.
            var layout = FloatLayout ?? new Block.BlockLayout(_measurer, _viewport ?? new Size(availableWidth, 0), _hasFirstLetterRules);
            layout.LayoutShrinkToFitBox(box, availableWidth, _percentageHeightBasis);
            return;
        }

        // CSS 2.1 §10.3.9: shrink-to-fit is
        // min(max(min-content, available), max-content), where the available
        // width is the containing block's less this box's own edges, not the
        // space left on the current line.
        var shrinkAvailable = Math.Max(0, availableWidth - box.Margin.Horizontal - box.Border.Horizontal - box.Padding.Horizontal);
        var widthBasis = Block.IntrinsicSizes.PercentageBasis(availableWidth);
        // css-sizing-3 §4.2: stretch fills the containing block, and the
        // stretch() function sizes the margin box to its argument.
        var stretchedWidth = Block.BlockLayout.StretchInlineWidth(box, availableWidth, widthBasis, _viewport);
        var stretchedHeight = Block.BlockLayout.StretchInlineHeight(box, _percentageHeightBasis, _percentageHeightBasis, _viewport);

        var fontSize = ResolveFontSize(box.Style);
        var spec = ResolveFontSpec(box.Style);
        var lineHeight = ResolveLineHeight(box.Style, fontSize, spec);

        double contentWidth;
        double contentHeight;
        // An inline-size-contained box shrinks to fit as if it were empty
        // (css-contain-2 §3.2), so its contents are laid out at that width.
        var containedWidth = Block.IntrinsicSizes.ContainedWidth(box);
        var explicitHeight = stretchedHeight ?? Block.BlockLayout.ContentBoxSize(box,
            Block.BlockLayout.ResolveHeight(box.Style, PropertyId.Height, _percentageHeightBasis, _viewport, allowAuto: true), horizontal: false);
        var definiteHeight = explicitHeight is { } height ? ClampAtomicHeight(box, height) : (double?)null;
        var contentPercentageHeight = definiteHeight ?? (Block.BlockLayout.IsQuirksMode(box) ? _percentageHeightBasis : null);

        // css-sizing-4 §5: an authored preferred aspect ratio transfers a
        // definite block size into the inline size and derives an automatic
        // block size from the used inline size, with the same constraint
        // transfers and automatic minimum as block boxes.
        var ratioAuthored = Block.IntrinsicSizes.TryGetPreferredRatio(box.Style, out var preferredRatio);
        var ratioWidthValue = box.Style?.Get(PropertyId.Width);
        var ratioWidthAllowed = ratioAuthored
            && (ratioWidthValue is null or CssKeyword { Name: "auto" }
                || Block.IntrinsicSizes.IsIntrinsicSizeKeyword(ratioWidthValue));
        double? ratioInnerWidth = ratioWidthAllowed && definiteHeight is { } ratioHeight
            ? Block.IntrinsicSizes.RatioContentWidth(box, ratioHeight, preferredRatio) : null;
        Block.BlockLayout? ratioLayout = null;
        double ClampInlineWidth(double width)
        {
            if (!ratioAuthored)
            {
                return ClampAtomicWidth(box, width, availableWidth, contentPercentageHeight);
            }

            ratioLayout ??= FloatLayout ?? new Block.BlockLayout(_measurer, _viewport ?? new Size(availableWidth, 0), _hasFirstLetterRules);
            var transfers = ratioLayout.TransferredHeightConstraints(box, _percentageHeightBasis);
            return ratioLayout.ClampWidth(box, Math.Max(0, width), shrinkAvailable, availableWidth,
                containerHeight: _percentageHeightBasis, transferredMin: transfers.Min, transferredMax: transfers.Max,
                definiteHeight: definiteHeight ?? contentPercentageHeight);
        }

        if (IsTextarea(box.Element))
        {
            var explicitInner = stretchedWidth ?? Block.BlockLayout.ContentBoxSize(box, ResolveLength(box.Style, PropertyId.Width, widthBasis), horizontal: true);
            box.TextControlWidth = TextareaContentWidth(box);
            contentWidth = ClampAtomicWidth(box, explicitInner ?? box.TextControlWidth.Value, availableWidth);
            LayoutTextareaValue(box, contentWidth);
            contentHeight = TextareaContentHeight(box);
        }
        else if (Block.BlockLayout.IsFlexContainer(box.Style))
        {
            // display:inline-flex — an atomic inline whose contents lay out as
            // a flex container, shrunk-to-fit: its structural max-content
            // width (css-flexbox-1 §9.9.1), clamped to the space left on the
            // line, then flex runs at that width so descendants settle.
            var viewport = _viewport ?? new Size(availableWidth, 0);
            var explicitInner = stretchedWidth ?? ratioInnerWidth ?? Block.BlockLayout.ContentBoxSize(box, ResolveLength(box.Style, PropertyId.Width, widthBasis), horizontal: true);
            double subWidth;
            if (explicitInner is { } iw)
            {
                subWidth = iw;
            }
            else if (containedWidth is { } cw)
            {
                subWidth = cw;
            }
            else
            {
                var measureBlock = new Block.BlockLayout(_measurer, viewport, _hasFirstLetterRules);
                var measureFlex = new Starling.Layout.Flex.FlexLayout(measureBlock, viewport);
                subWidth = box.Style?.Get(PropertyId.Width) switch
                {
                    CssKeyword { Name: "min-content" } => measureFlex.MinContentWidth(box),
                    CssKeyword { Name: "max-content" } => measureFlex.NaturalWidth(box, availableWidth),
                    _ => ShrinkToFit(box, measureFlex.NaturalWidth(box, availableWidth), shrinkAvailable, () => measureFlex.Layout(box, 0, null)),
                };
            }

            subWidth = ClampInlineWidth(subWidth);

            // A definite height sizes the flex lines (css-flexbox-1 §9.4).
            var block = new Block.BlockLayout(_measurer, viewport, _hasFirstLetterRules);
            var flex = new Starling.Layout.Flex.FlexLayout(block, viewport);
            contentHeight = flex.Layout(box, subWidth, definiteHeight);
            contentWidth = subWidth;
        }
        else if (HasBlockLevelChild(box))
        {
            // Inline-block with mixed/block children: run a BFC sub-pass.
            //
            // CSS 2.1 §10.3.5 shrink-to-fit:
            //     used-width = min(max(min-content, available), max-content).
            //
            // The hard problem here: block children sized at the available
            // width inflate their *frame* to that width even when their
            // content is narrow. A naive single-pass therefore paints the
            // block child's background across the whole row. We approximate
            // max-content with a measurement pass at "infinite" width, walk
            // text/atomic descendants to find the rightmost edge they
            // actually used (block frames after this pass are at the wide
            // width — we deliberately ignore them), then re-layout at the
            // shrunk width so block descendants' frames match too.
            //
            // Cost: two BFC passes per inline-block-with-block-child. At
            // this stage of the project that's fine; real engines compute
            // intrinsic sizes recursively without an extra placement pass.
            var viewport = _viewport ?? new Size(availableWidth, 0);
            var explicitInner = stretchedWidth ?? ratioInnerWidth ?? Block.BlockLayout.ContentBoxSize(box, ResolveLength(box.Style, PropertyId.Width, widthBasis), horizontal: true);

            double subWidth;
            if (explicitInner is { } iw)
            {
                subWidth = iw;
            }
            else if (containedWidth is { } cw)
            {
                subWidth = cw;
            }
            else
            {
                var measureLayout = new Block.BlockLayout(_measurer, viewport, _hasFirstLetterRules);
                subWidth = MeasureAtomicWidth(box, shrinkAvailable, width => measureLayout.LayoutChildren(box, width, contentPercentageHeight, measure: true));
            }

            subWidth = ClampInlineWidth(subWidth);

            var sub = new Block.BlockLayout(_measurer, viewport, _hasFirstLetterRules);
            var consumed = sub.LayoutChildren(box, subWidth, contentPercentageHeight);
            contentWidth = subWidth;
            contentHeight = consumed;
        }
        else if (HasNonTextInlineChild(box) || containedWidth is not null || !IsSingleLineFormControl(box))
        {
            // Inline-block whose children are inline-level non-text (nested
            // inline-blocks, <br>, <img>, spans). The text-only path would
            // silently drop these. Run an IFC sub-pass shrunk-to-fit via the
            // same two-pass approach used for BFC sub-pass above: measure at
            // huge width to find max-content, then re-lay at the constrained
            // width so atomic-inline frames sit at their final X.
            //
            // CSS 2.1 §10.3.5: used-width = min(max(min-content, available), max-content).
            var explicitInner = stretchedWidth ?? ratioInnerWidth ?? Block.BlockLayout.ContentBoxSize(box, ResolveLength(box.Style, PropertyId.Width, widthBasis), horizontal: true);
            double subWidth;
            if (explicitInner is { } iw)
            {
                subWidth = iw;
            }
            else if (containedWidth is { } cw)
            {
                subWidth = cw;
            }
            else
            {
                subWidth = MeasureAtomicWidth(box, shrinkAvailable, width => Layout(box, width, measure: true, verticalLines: false, percentageHeightBasis: contentPercentageHeight));
            }

            subWidth = ClampInlineWidth(subWidth);

            var consumed = Layout(box, subWidth, measure: false, verticalLines: false, percentageHeightBasis: contentPercentageHeight);
            contentHeight = consumed;
            contentWidth = subWidth;
        }
        else
        {
            contentWidth = LayoutAtomicContent(box, fontSize, spec);
            contentHeight = WidgetContentHeight(box, lineHeight);
            if (box.Element is { LocalName: "select" })
            {
                // A single-line select cannot wrap its label at spaces.
                box.TextControlWidth = contentWidth;
            }
            if (box.VerticalInput && box.ScrollsInput)
            {
                (contentWidth, contentHeight) = (contentHeight, contentWidth);
                box.TextControlHeight = contentHeight;
                box.TextControlWidth = contentWidth;
            }
        }

        // CSS width: prefer an explicit value if the cascade gave us one.
        // Percentages resolve against the enclosing block's content width.
        var explicitWidth = stretchedWidth ?? ratioInnerWidth
            ?? Block.BlockLayout.ContentBoxSize(box, ResolveLength(box.Style, PropertyId.Width, widthBasis), horizontal: true);
        contentWidth = ClampInlineWidth(explicitWidth ?? contentWidth);

        if (Block.BlockLayout.OutsideMarker(box) is var (marker, parentX, parentY))
        {
            contentHeight = Math.Max(contentHeight, PlaceOutsideMarker(box, marker, parentX, parentY, contentWidth));
        }

        var naturalHeight = contentHeight;
        if (ratioAuthored && explicitHeight is null && Block.IntrinsicSizes.ContainedHeight(box) is null)
        {
            ratioLayout ??= FloatLayout ?? new Block.BlockLayout(_measurer, _viewport ?? new Size(availableWidth, 0), _hasFirstLetterRules);
            contentHeight = ratioLayout.TransferredHeight(box, contentWidth, _percentageHeightBasis, naturalHeight)
                ?? Block.IntrinsicSizes.RatioContentHeight(box, contentWidth, preferredRatio);
        }
        else
        {
            var containedHeight = Block.IntrinsicSizes.ContainedHeight(box);
            if (containedHeight is not null && box.Element is { LocalName: "select" } select && !HtmlFormControls.IsListBox(select)
                && box.Style?.Get(PropertyId.ContainIntrinsicHeight) is CssKeyword { Name: "none" })
            {
                containedHeight = WidgetContentHeight(box, lineHeight);
            }
            contentHeight = ClampAtomicHeight(box, explicitHeight ?? containedHeight ?? contentHeight, naturalHeight);
        }
        Block.BlockLayout.AlignBlockContent(box, contentHeight, naturalHeight);
        if (HasControlTextLine(box))
        {
            PlaceControlTextLine(box, contentHeight);
        }

        SetAtomicSize(box, contentWidth, contentHeight);
    }

    private void SetAtomicSize(Box.Box box, double contentWidth, double contentHeight)
    {
        var outerWidth = contentWidth + box.Padding.Horizontal + box.Border.Horizontal;
        var outerHeight = contentHeight + box.Padding.Vertical + box.Border.Vertical;

        box.Frame = _lineStates.Peek().VerticalLines
            ? new Rect(0, 0, outerHeight, outerWidth)
            : new Rect(0, 0, outerWidth, outerHeight);
    }

    // CSS Sizing 3 §4.2. Intrinsic keywords request one size directly.
    // Only automatic sizing needs both probes when the box does not fit.
    private double MeasureAtomicWidth(InlineBox box, double available, Action<double> layout)
    {
        var width = (box.Style?.Get(PropertyId.Width) as CssKeyword)?.Name;
        if (width != "min-content")
        {
            layout(Block.IntrinsicSizes.ProbeWidth);
            var maxContent = Block.IntrinsicSizes.ContentExtent(box, null, true, FloatLayout);
            if (width == "max-content" || maxContent <= available)
            {
                return maxContent;
            }
        }
        layout(0);
        var minContent = Block.IntrinsicSizes.ContentExtent(box, null, false, FloatLayout);
        return width == "min-content" ? minContent : Math.Max(minContent, available);
    }

    private double ShrinkToFit(InlineBox box, double maxContent, double available, Action layoutAtZero)
    {
        if (maxContent <= available)
        {
            return maxContent;
        }

        layoutAtZero();
        return Math.Max(Block.IntrinsicSizes.ContentExtent(box, null, false, FloatLayout), available);
    }

    /// <summary>An inline text-entry or button-type <c>&lt;input&gt;</c> laid
    /// out as one text line, the value, placeholder or label, even when it is
    /// empty.</summary>
    private static bool HasControlTextLine(InlineBox box)
        => IsSingleLineInput(box.Element)
            && !HasNonTextInlineChild(box)
            && !HasBlockLevelChild(box);

    /// <summary>
    /// HTML §15.5.15: the text line of <paramref name="box"/>, centred in its
    /// <paramref name="contentHeight"/>: its top and its baseline, from the
    /// content box's top.
    /// </summary>
    private (double Top, double Baseline) ControlTextLine(Box.Box box, double contentHeight)
    {
        var fontSize = ResolveFontSize(box.Style);
        var spec = ResolveFontSpec(box.Style);
        var lineHeight = ResolveLineHeight(box.Style, fontSize, spec);
        var top = (contentHeight - lineHeight) / 2;
        return (top, top + _measurer.Baseline(fontSize, spec, lineHeight));
    }

    /// <summary>Puts the text fragments of one-line control <paramref name="box"/>
    /// on its text line, centred in its <paramref name="contentHeight"/>.</summary>
    private void PlaceControlTextLine(Box.Box box, double contentHeight)
    {
        var lineHeight = ResolveLineHeight(box.Style, ResolveFontSize(box.Style), ResolveFontSpec(box.Style));
        var (lineTop, lineBaseline) = ControlTextLine(box, contentHeight);
        Place(box);
        if (box.Element is { } control && HtmlFormControls.IsTextControl(control))
        {
            RecordInputLine(box, control, lineTop, lineHeight);
        }

        void Place(Box.Box parent)
        {
            foreach (var child in parent.Children)
            {
                if (child is TextBox text)
                {
                    for (var i = 0; i < text.Fragments.Count; i++)
                    {
                        text.Fragments[i] = text.Fragments[i] with { Y = lineTop, Height = lineHeight, Baseline = lineBaseline - lineTop };
                    }
                }
                else if (child.Kind == BoxKind.AnonymousBlock)
                {
                    // A blockified control wraps its text in an anonymous
                    // block one line tall.
                    Place(child);
                }
            }
        }
    }

    /// <summary>The content height of a one-line form control: Chrome's 16px
    /// range track, a file control's button (the line plus 1px padding and a
    /// 2px border on each side), else one line.</summary>
    private static double WidgetContentHeight(Box.Box box, double lineHeight)
        => IsRangeInput(box.Element) ? RangeTrackHeight(box)
            : box.Element is { Namespace: Element.HtmlNamespace, LocalName: "input" } input
                && HtmlFormControls.InputType(input) == "file"
                ? lineHeight + 6
                : lineHeight;

    /// <summary>Chrome's content height of a range control, inline or blockified.</summary>
    internal static double RangeTrackHeight(Box.Box box)
        => box.VerticalInput ? RangeControlLayout.InlineSize : RangeControlLayout.BlockSize;

    internal static bool IsRangeInput(Element? element)
        => element is { Namespace: Element.HtmlNamespace, LocalName: "input" } input
            && HtmlFormControls.InputType(input) == "range";

    /// <summary>A form control whose text stays on one line: <c>&lt;input&gt;</c> and
    /// <c>&lt;select&gt;</c>.</summary>
    private static bool IsSingleLineFormControl(InlineBox box)
    {
        if (box.Element is not { Namespace: Element.HtmlNamespace, LocalName: "input" or "select" } element)
        {
            return false;
        }

        return element.LocalName == "select" || HtmlFormControls.InputType(element) switch
        {
            "button" or "submit" or "reset" => !box.VerticalInput && IsSingleLineInput(element),
            "date" or "time" or "week" or "month" or "datetime-local" => false,
            _ => true,
        };
    }

    /// <summary>
    /// Measure and place the inline-block's direct text children, returning
    /// the natural content width. The synthesized TextBox for an
    /// <c>&lt;input&gt;</c>'s value/placeholder lives here, as does a
    /// <c>&lt;button&gt;</c>'s label text.
    /// </summary>
    private double LayoutAtomicContent(Box.Box box, double fontSize, FontSpec spec)
    {
        var baseline = _measurer.Baseline(fontSize, spec);
        double width = 0;
        double height = 0;

        // A blockified control wraps its value in an anonymous block.
        var textControl = (box.Element ?? box.Parent?.Element) is { } control && HtmlFormControls.IsTextControl(control);
        foreach (var child in box.Children)
        {
            if (child is TextBox tb)
            {
                tb.Fragments.Clear();
                if (ControlRunFragment(tb, box.Style, textControl, width, fontSize, spec, baseline) is { } fragment)
                {
                    tb.Fragments.Add(fragment);
                    width += fragment.Width;
                    height = Math.Max(height, fontSize);
                }
            }
        }

        // [Spec] HTML §15.5.15: <input size=N> asks for N average character widths. A text field's
        // width does not grow with its value, which scrolls inside it, as in Chrome and Firefox.
        if (IsTextEntryInput(box.Element))
        {
            var entryWidth = InputContentWidth(box);
            if (SizesWidthToContent(box))
            {
                box.TextControlWidth = entryWidth;
            }

            return entryWidth;
        }

        return Math.Max(width, InputContentWidth(box));
    }

    /// <summary>The one fragment of a single-line text control's value run at pen position
    /// <paramref name="x"/>, or null for an empty value. It keeps every character, one fragment
    /// character per shown character, so caret and selection offsets index it directly.</summary>
    // The one fragment of a control's text run: its value, keeping every character, or its placeholder
    // or label, with collapsed white space.
    private TextFragment? ControlRunFragment(TextBox run, ComputedStyle? controlStyle, bool textControl, double x, double fontSize,
        FontSpec spec, double baseline)
    {
        if (textControl && !run.IsPlaceholder)
        {
            return ControlValueFragment(run, controlStyle, x, fontSize, spec, baseline);
        }

        var style = run.Style ?? controlStyle;
        var preserve = style?.Get(PropertyId.WhiteSpaceCollapse) is CssKeyword { Name: "preserve" or "break-spaces" };
        var text = TextTransforms.ApplyToRun(preserve ? run.Text : NormalizeWhitespace(run.Text), style, run, keepLength: false);
        return text.Length == 0 ? null : new TextFragment(text, x, 0, _measurer.MeasureWidth(text, fontSize, spec), fontSize, baseline);
    }

    private TextFragment? ControlValueFragment(TextBox run, ComputedStyle? controlStyle, double x, double fontSize, FontSpec spec, double baseline)
    {
        var value = TextTransforms.ApplyToRun(PreserveControlWhitespace(run.Text), run.Style ?? controlStyle, run, keepLength: true);
        if (value.Length == 0)
        {
            return null;
        }

        var shaped = _measurer.Shape(value, fontSize, spec);
        return new TextFragment(value, x, 0, shaped.Advance, fontSize, baseline, shaped);
    }

    /// <summary>
    /// Lays out a blockified text-entry or button-type <c>&lt;input&gt;</c>,
    /// which keeps its widget layout (HTML §15.5.4, §15.5.15): its value,
    /// placeholder or label sits on one line, and its content box is one line
    /// tall even when empty. Sets <see cref="Box.Box.TextControlWidth"/> to its
    /// intrinsic width: the <c>size</c> width for a text field, the label
    /// width for a button. Returns the content height.
    /// </summary>
    internal double LayoutBlockTextControl(Box.Box control, double contentWidth)
    {
        var fontSize = ResolveFontSize(control.Style);
        var spec = ResolveFontSpec(control.Style);
        var lineHeight = ResolveLineHeight(control.Style, fontSize, spec);
        var labelWidth = 0d;
        foreach (var child in control.Children)
        {
            if (child.Kind == BoxKind.AnonymousBlock)
            {
                child.Frame = new Rect(0, 0, contentWidth, lineHeight);
                labelWidth = Math.Max(labelWidth, LayoutAtomicContent(child, fontSize, spec));
            }
        }

        labelWidth = Math.Max(labelWidth, LayoutAtomicContent(control, fontSize, spec));
        // The block formatting context centres this line in a taller box.
        PlaceControlTextLine(control, lineHeight);
        var height = lineHeight;
        if (TryTrimControlTextBox(control, lineHeight, out var startTrim, out var endTrim))
        {
            height = Math.Max(0, lineHeight - startTrim - endTrim);
            if (startTrim > 0)
            {
                ShiftControlText(control, -startTrim);
            }
        }

        var advance = IsTextEntryInput(control.Element) ? InputContentWidth(control) : labelWidth;
        if (control.VerticalInput && control.ScrollsInput)
        {
            control.TextControlWidth = lineHeight;
            control.TextControlHeight = advance;
            return advance;
        }

        control.TextControlWidth = advance;
        return height;
    }

    /// <summary>True for an <c>&lt;input&gt;</c> whose <c>size</c> attribute sets its width.</summary>
    internal static bool IsTextEntryInput(Element? element) => ResolveInputSizeCols(element) > 0;

    /// <summary>
    /// True for a text-entry <c>&lt;input&gt;</c> or a button-type one
    /// (<c>submit</c>, <c>button</c>, <c>reset</c>): a control whose one-line
    /// value or label sets its intrinsic width.
    /// </summary>
    internal static bool IsSingleLineInput(Element? element)
        => IsTextEntryInput(element)
            || (element is { Namespace: Element.HtmlNamespace, LocalName: "input" }
                && HtmlFormControls.InputType(element) is "submit" or "button" or "reset"
                && element.GetAttributeNS(null, "value").AsSpan().IndexOfAny('\r', '\n') < 0);

    /// <summary>
    /// The intrinsic content width of an <c>&lt;input&gt;</c>: the width its
    /// <c>size</c> asks for, Chrome's range track or file label width, or 0
    /// for other elements.
    /// </summary>
    internal double InputContentWidth(Box.Box box)
    {
        if (box.Element is { Namespace: Element.HtmlNamespace, LocalName: "input" } input)
        {
            var type = HtmlFormControls.InputType(input);
            if (type == "range")
            {
                return box.VerticalInput ? RangeControlLayout.BlockSize : RangeControlLayout.InlineSize;
            }

            if (type == "file")
            {
                return ColumnAdvance(box, 34, file: true);
            }
        }

        var cols = ResolveInputSizeCols(box.Element);
        if (cols == 0)
        {
            return 0;
        }

        if (SizesWidthToContent(box) && box.Element is { } control && HtmlFormControls.IsTextControl(control))
        {
            return ContentSizedInputWidth(box);
        }

        return ColumnAdvance(box, cols);
    }

    /// <summary>
    /// Whether an empty element still reserves one line box of height. True for
    /// editable text fields — text-family <c>&lt;input&gt;</c>s and
    /// <c>&lt;textarea&gt;</c> — which always show a text line (and a caret)
    /// even with no value or placeholder, so their box must not collapse to
    /// padding+border. Everything else collapses to zero height when empty.
    /// </summary>
    private static bool ReservesEmptyTextLine(Element? element)
    {
        if (element is null)
        {
            return false;
        }

        if (string.Equals(element.LocalName, "textarea", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ResolveInputSizeCols(element) > 0;
    }

    private static int ResolveInputSizeCols(Element? element)
    {
        if (element is not { Namespace: Element.HtmlNamespace, LocalName: "input" })
        {
            return 0;
        }

        var type = HtmlFormControls.InputType(element);
        return HtmlInputTypes.SupportsLength(type)
            ? (int)ReflectedAttributes.GetPositiveUnsignedLong(element, "size", 20)
            : type == "number" ? 20 : 0;
    }

    private void ResolveAtomicBoxModel(Box.Box box, double containerWidth)
    {
        var basis = Block.IntrinsicSizes.PercentageBasis(containerWidth) ?? 0;
        box.Margin = new Edges(
            ResolveLength(box.Style, PropertyId.MarginTop, basis) ?? 0,
            ResolveLength(box.Style, PropertyId.MarginRight, basis) ?? 0,
            ResolveLength(box.Style, PropertyId.MarginBottom, basis) ?? 0,
            ResolveLength(box.Style, PropertyId.MarginLeft, basis) ?? 0);

        box.Padding = Table.TableLayout.UsesCollapsedBorders(box.Style) ? Edges.Zero : ResolvePadding(box.Style, basis);
        box.Border = Table.TableLayout.UsesCollapsedBorders(box.Style) ? Table.TableLayout.CollapsedOuterEdges(box, _viewport, FloatLayout?.Tables) : ResolveBorder(box.Style);
    }

    /// <summary>
    /// Resolves a <c>display:inline</c> box's padding and border, which take
    /// space at its edges and paint around each line fragment, and its
    /// content area from its own font. They stay off <see cref="Box.Box.Padding"/>
    /// and <see cref="Box.Box.Border"/>, which offset a box's content origin:
    /// the content of an inline box shares the line's coordinates.
    /// </summary>
    private static double InlineEdgeSize(InlineBox box, InlineBoxMetrics metrics, Block.FloatShapeAxes axes, bool start, out bool decorated)
    {
        if (!(start ? box.StartsInline : box.EndsInline) && !InlineBoxFragments.Clones(box))
        {
            decorated = false;
            return 0;
        }

        var margin = Side(box.Margin);
        var padding = Side(metrics.Padding);
        var border = Side(metrics.Border);
        decorated = margin != 0 || padding != 0 || border != 0;
        return margin + padding + border;

        double Side(Edges edges) => axes.Vertical
            ? start != axes.InlineReversed ? edges.Top : edges.Bottom
            : start ? edges.Left : edges.Right;
    }

    private InlineBoxMetrics ResolveInlineBoxMetrics(InlineBox box, double containerWidth, ComputedStyle? firstLine)
    {
        var style = firstLine ?? box.Style;
        var basis = Block.IntrinsicSizes.PercentageBasis(containerWidth) ?? 0;
        box.Margin = _lineStates.Peek().VerticalLines
            ? new Edges(ResolveLength(style, PropertyId.MarginTop, basis) ?? 0, 0,
                ResolveLength(style, PropertyId.MarginBottom, basis) ?? 0, 0)
            : new Edges(0, ResolveLength(style, PropertyId.MarginRight, basis) ?? 0,
                0, ResolveLength(style, PropertyId.MarginLeft, basis) ?? 0);
        var fontSize = ResolveFontSize(style);
        var spec = ResolveFontSpec(style);
        var metrics = new InlineBoxMetrics(
            _measurer.Baseline(fontSize, spec),
            _measurer.NormalLineHeight(fontSize, spec),
            ResolvePadding(style, basis),
            ResolveBorder(style));
        if (TryTrimInlineBox(style, fontSize, spec, metrics) is { } trimmed)
        {
            metrics = trimmed;
        }

        box.Metrics = metrics;
        return metrics;
    }

    private Edges ResolvePadding(ComputedStyle? style, double? basis)
        => new(
            ResolveLength(style, PropertyId.PaddingTop, basis) ?? 0,
            ResolveLength(style, PropertyId.PaddingRight, basis) ?? 0,
            ResolveLength(style, PropertyId.PaddingBottom, basis) ?? 0,
            ResolveLength(style, PropertyId.PaddingLeft, basis) ?? 0);

    private Edges ResolveBorder(ComputedStyle? style)
        => new(
            ResolveBorderWidth(style, PropertyId.BorderTopWidth, PropertyId.BorderTopStyle),
            ResolveBorderWidth(style, PropertyId.BorderRightWidth, PropertyId.BorderRightStyle),
            ResolveBorderWidth(style, PropertyId.BorderBottomWidth, PropertyId.BorderBottomStyle),
            ResolveBorderWidth(style, PropertyId.BorderLeftWidth, PropertyId.BorderLeftStyle));

    /// <summary>
    /// css-sizing-3 §5.2: clamp an atomic inline's content width by
    /// <c>max-width</c>, then <c>min-width</c> (min wins), honouring
    /// <c>box-sizing</c>. Intrinsic keywords are not resolved here.
    /// </summary>
    private double ClampAtomicWidth(InlineBox box, double width, double availableWidth, double? percentageHeight = null)
    {
        var basis = Block.IntrinsicSizes.PercentageBasis(availableWidth);
        var maxValue = box.Style?.Get(PropertyId.MaxWidth);
        double? max;
        if (Block.IntrinsicSizes.IsIntrinsicSizeKeyword(maxValue))
        {
            max = ResolveAtomicIntrinsicWidth(box, maxValue, availableWidth, percentageHeight);
        }
        else if (Block.BlockLayout.IsStretchKeyword(maxValue) || maxValue is CssFunctionValue { Name: "stretch" })
        {
            max = Block.BlockLayout.StretchInlineWidthBound(box, maxValue, availableWidth, basis, _viewport);
        }
        else
        {
            max = Block.BlockLayout.ContentBoxSize(
                box, Block.BlockLayout.ResolveMaxLength(box.Style, PropertyId.MaxWidth, basis, _viewport), horizontal: true);
            // While measuring min-content, a range control keeps its track
            // width under a percentage max-width, which resolves against the
            // indefinite containing block.
            if (max is not null && IsRangeInput(box.Element)
                && Block.IntrinsicSizes.ContainsPercentage(maxValue)
                && _lineStates.Count > 0 && _lineStates.Peek().IsMinContentProbe)
            {
                max = null;
            }
        }

        if (max is { } mx && width > mx)
        {
            width = mx;
        }

        var minValue = box.Style?.Get(PropertyId.MinWidth);
        var min = Block.IntrinsicSizes.IsIntrinsicSizeKeyword(minValue)
            ? ResolveAtomicIntrinsicWidth(box, minValue, availableWidth, percentageHeight)
            : Block.BlockLayout.IsStretchKeyword(minValue) || minValue is CssFunctionValue { Name: "stretch" }
                ? Block.BlockLayout.StretchInlineWidthBound(box, minValue, availableWidth, basis, _viewport)
                : Block.BlockLayout.ContentBoxSize(box, ResolveLength(box.Style, PropertyId.MinWidth, basis), horizontal: true);
        return min is { } mn && width < mn ? mn : width;
    }

    private double? ResolveAtomicIntrinsicWidth(InlineBox box, CssValue? value, double availableWidth, double? percentageHeight = null)
    {
        if (!Block.IntrinsicSizes.IsIntrinsicSizeKeyword(value))
        {
            return null;
        }

        var available = Block.IntrinsicSizes.IsProbe(availableWidth)
            ? availableWidth
            : Math.Max(0, availableWidth - box.Margin.Horizontal - box.Border.Horizontal - box.Padding.Horizontal);
        if (IsRangeInput(box.Element))
        {
            // A range control is a replaced element whose intrinsic inline size
            // is its track width, or zero under a cyclic percentage width.
            var cyclicWidth = box.Style?.Get(PropertyId.Width) is CssPercentage or CssCalc or CssCalcSize;
            return value is CssKeyword { Name: "min-content" } && cyclicWidth
                ? 0 : Math.Max(0, InputContentWidth(box));
        }

        var viewport = _viewport ?? new Size(availableWidth, 0);
        var measureBlock = FloatLayout ?? new Block.BlockLayout(_measurer, viewport, _hasFirstLetterRules);
        double Min()
        {
            if (Block.BlockLayout.IsFlexContainer(box.Style))
            {
                return new Starling.Layout.Flex.FlexLayout(measureBlock, viewport).MinContentWidth(box);
            }
            if (HasBlockLevelChild(box))
            {
                measureBlock.LayoutChildren(box, 0, percentageHeight, measure: true);
                return Block.IntrinsicSizes.ContentExtent(box, null, false, FloatLayout);
            }
            Layout(box, 0, measure: true, verticalLines: false, percentageHeightBasis: percentageHeight);
            return Block.IntrinsicSizes.ContentExtent(box, null, false, FloatLayout);
        }
        double Max()
        {
            if (Block.BlockLayout.IsFlexContainer(box.Style))
            {
                return new Starling.Layout.Flex.FlexLayout(measureBlock, viewport).NaturalWidth(box, availableWidth);
            }
            if (HasBlockLevelChild(box))
            {
                measureBlock.LayoutChildren(box, Block.IntrinsicSizes.ProbeWidth, percentageHeight, measure: true);
                return Block.IntrinsicSizes.ContentExtent(box, null, true, FloatLayout);
            }
            Layout(box, Block.IntrinsicSizes.ProbeWidth, measure: true, verticalLines: false, percentageHeightBasis: percentageHeight);
            return Block.IntrinsicSizes.ContentExtent(box, null, true, FloatLayout);
        }

        switch (value)
        {
            case CssKeyword { Name: "min-content" }:
                return Min();
            case CssKeyword { Name: "max-content" }:
                return Max();
            case CssKeyword { Name: "fit-content" }:
                return Math.Min(Max(), Math.Max(Min(), available));
            case CssFunctionValue { Name: "fit-content", Arguments: [var argument] }:
                {
                    var limit = Block.BlockLayout.ResolveLength(argument, Block.IntrinsicSizes.PercentageBasis(availableWidth), _viewport, allowAuto: true);
                    if (limit is not { } stretch)
                    {
                        return null;
                    }
                    return Math.Min(Max(), Math.Max(Min(), stretch));
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// Height counterpart of <see cref="ClampAtomicWidth"/>. The containing
    /// block height of a line is indefinite, so percentages do not apply
    /// (CSS 2.1 §10.7).
    /// </summary>
    private double ClampAtomicHeight(InlineBox box, double height, double? contentHeight = null)
    {
        if (box.Style is not { } style)
        {
            return height;
        }

        var maxValue = style.Get(PropertyId.MaxHeight);
        double? max;
        if (Block.IntrinsicSizes.IsIntrinsicSizeKeyword(maxValue))
        {
            max = contentHeight;
        }
        else if (Block.BlockLayout.IsStretchKeyword(maxValue) || maxValue is CssFunctionValue { Name: "stretch" })
        {
            max = Block.BlockLayout.StretchInlineHeightBound(box, maxValue, _percentageHeightBasis, _percentageHeightBasis, _viewport);
        }
        else if (maxValue is CssKeyword { Name: "none" })
        {
            max = null;
        }
        else
        {
            max = Block.BlockLayout.ContentBoxSize(box, Block.BlockLayout.ResolveHeight(style, PropertyId.MaxHeight, _percentageHeightBasis, _viewport, allowAuto: true), horizontal: false);
        }

        if (max is { } mx && height > mx)
        {
            height = mx;
        }

        var minValue = style.Get(PropertyId.MinHeight);
        var min = Block.IntrinsicSizes.IsIntrinsicSizeKeyword(minValue)
            ? contentHeight
            : Block.BlockLayout.IsStretchKeyword(minValue) || minValue is CssFunctionValue { Name: "stretch" }
                ? Block.BlockLayout.StretchInlineHeightBound(box, minValue, _percentageHeightBasis, _percentageHeightBasis, _viewport)
                : Block.BlockLayout.ContentBoxSize(
                    box, Block.BlockLayout.ResolveHeight(style, PropertyId.MinHeight, _percentageHeightBasis, _viewport, allowAuto: true), horizontal: false);
        return min is { } mn && height < mn ? mn : height;
    }

    private double? ResolveLength(ComputedStyle? style, PropertyId property, double? percentageBasis)
        => Block.BlockLayout.ResolveLength(style, property, percentageBasis, _viewport, allowAuto: true);

    private double ResolveBorderWidth(ComputedStyle? style, PropertyId widthId, PropertyId styleId)
    {
        if (style is null)
        {
            return 0;
        }

        if (style.Get(styleId) is CssKeyword { Name: "none" or "hidden" })
        {
            return 0;
        }

        return style.Get(widthId) is CssLength len ? Block.BlockLayout.ToPx(len, _viewport) : 0;
    }

    private void LayoutImage(ImageBox image, double availableWidth, LineState line)
    {
        ResolveAtomicBoxModel(image, availableWidth);
        // Only a cyclic percentage in the image's inline axis compresses to zero.
        var orthogonal = line.IsMinContentProbe && Block.IntrinsicSizes.VerticalInlineAxis(image);
        var (width, height) = line.VerticalLines
            ? ResolveBlockReplacedSize(image, _percentageHeightBasis ?? availableWidth, availableWidth, _percentageHeightBasis ?? availableWidth)
            : ResolveReplacedSize(image, availableWidth, orthogonal ? null : Block.IntrinsicSizes.PercentageBasis(availableWidth), _percentageHeightBasis, availableWidth);
        SetAtomicSize(image, width, height);
    }

    private void PlaceReplacedOrAtomic(
        Box.Box box,
        double strutLineHeight,
        double pendingStartEdge,
        UnbreakableWords? words,
        List<(TextBox Owner, int Index)> fragments,
        List<InlineEdges> endEdges,
        ref double cursorX,
        ref double cursorY,
        ref double currentLineHeight)
    {
        var line = _lineStates.Peek();
        var axes = line.Floats.Axes;
        var width = box.Frame.Width + (line.VerticalLines ? box.Margin.Vertical : box.Margin.Horizontal);
        AlignedItem? item = line.Floats.Context.Count > 0 || line.PendingFloats.Count > 0
            ? box is ImageBox image
                ? AlignReplaced(image, line)
                : AlignAtomic((InlineBox)box, line)
            : null;
        var expands = line.TryExpandBand(cursorY, line.UsedHeight(currentLineHeight, item), width, ref cursorX);

        // The opening edges of inline ancestors stay with their first item.
        if (cursorX - pendingStartEdge > LineLeft + WrapTolerance && (!expands || cursorX + width > LineRight + WrapTolerance))
        {
            // Inside nowrap, take the opportunity before the group.
            // The contents of the atomic inline have their own wrap policy.
            if (WhiteSpaceMode.Resolve(box.Parent?.Style ?? line.ContainerStyle).Wrap)
            {
                BreakLine(ref cursorY, ref currentLineHeight, strutLineHeight);
                cursorX = LineLeft + pendingStartEdge;
            }
            else if (words is { MayWrapBefore: true } group)
            {
                TryMoveWordsToNextLine(group, width, strutLineHeight, LineLeft, fragments, endEdges,
                    ref cursorX, ref cursorY, ref currentLineHeight);
            }
            line.TryExpandBand(cursorY, line.UsedHeight(currentLineHeight, item), width, ref cursorX);
        }

        if (cursorX - pendingStartEdge <= LineLeft + WrapTolerance)
        {
            FitLine(width, ref cursorX, ref cursorY);
        }

        var margin = box.Margin;
        var inlineStart = line.VerticalLines ? axes.InlineReversed ? margin.Bottom : margin.Top : margin.Left;
        box.Frame = box.Frame with { X = cursorX + inlineStart, Y = cursorY };
        cursorX += width;
    }

    /// <summary>
    /// CSS 2.1 §10.3.2 (used dimensions of a replaced element) + §10.4
    /// (min-/max-width/height clamps). Resolves the box's computed
    /// <c>width</c>/<c>height</c>/<c>min-*</c>/<c>max-*</c> against the
    /// available inline-axis width, preserving the intrinsic aspect ratio
    /// when one axis is <c>auto</c>. Percentage min/max-height resolve against
    /// the containing block's definite height passed to <see cref="Layout(Box.Box, double, bool, bool, double?, Block.FloatSpace?)"/>.
    /// </summary>
    internal (double Width, double Height) ResolveReplacedSize(ImageBox image, double availableWidth, double? basis, double? heightBasis, double stretchWidth)
    {
        var style = image.Style;
        // CSS Containment 2 §3.1. Replace the contained natural dimensions
        // and suppress the natural ratio. A specified ratio still applies.
        var containedWidth = Block.IntrinsicSizes.ContainedWidth(image);
        var containedHeight = Block.IntrinsicSizes.ContainedHeight(image);
        var contained = containedWidth.HasValue || containedHeight.HasValue;
        var iw = containedWidth ?? image.IntrinsicWidth;
        var ih = containedHeight ?? image.IntrinsicHeight;
        // HTML audio controls carry default widget dimensions on both axes;
        // the author aspect-ratio does not replace them.
        var isAudio = image.Element is { Namespace: Dom.Element.HtmlNamespace, LocalName: "audio" };
        var ratio = 0d;
        var cssRatioOverrides = false;
        var hasRatio = !isAudio && Block.IntrinsicSizes.TryGetReplacedRatio(image, contained, out ratio, out cssRatioOverrides);
        // A bare specified ratio uses the box selected by box-sizing, so the
        // replaced sizing table runs in that box's coordinates with padding and
        // border included. `auto` and natural ratios always use the content box.
        var ratioBorderBox = hasRatio && Block.IntrinsicSizes.UsesBorderBox(image);
        var padH = ratioBorderBox ? image.Padding.Horizontal + image.Border.Horizontal : 0;
        var padV = ratioBorderBox ? image.Padding.Vertical + image.Border.Vertical : 0;
        var iwR = iw + padH;
        var ihR = ih + padV;

        // Under box-sizing:border-box these lengths size the border box
        // (css-sizing-3 §5.1), so the caller resolves padding and border first.
        // `stretch` fills the containing block in the inline axis, and
        // stretch(<length-percentage>) fits the margin box to its argument.
        var specWContent = Block.BlockLayout.StretchInlineWidth(image, stretchWidth, basis, _viewport)
            ?? Block.BlockLayout.ContentBoxSize(image, Block.BlockLayout.ResolveLength(style, PropertyId.Width, basis, _viewport, allowAuto: true), horizontal: true);
        // CSS 2.1 §10.5: a percentage height resolves against the containing
        // block's definite height and is auto without one.
        var specHContent = Block.BlockLayout.StretchInlineHeight(image, heightBasis, heightBasis, _viewport)
            ?? Block.BlockLayout.ContentBoxSize(image, Block.BlockLayout.ResolveHeight(style, PropertyId.Height, heightBasis, _viewport, allowAuto: true), horizontal: false);

        // Resolve both bases before transferring the calculated size to an auto axis.
        var naturalWidth = hasRatio && specHContent is { } height0 ? height0 * ratio : iw;
        var naturalHeight = hasRatio && specWContent is { } width0 ? width0 / ratio : ih;
        var standalone = image.Element is Dom.Svg.SvgSvgElement { ParentNode: Document };
        if (specWContent is null && style?.Get(PropertyId.Width) is CssCalcSize widthCalculation)
        {
            var autoWidth = standalone && widthCalculation.SizingBasis is CssKeyword { Name: "auto" } ? availableWidth : naturalWidth;
            specWContent = Block.BlockLayout.ApplySize(image, widthCalculation, autoWidth, basis, horizontal: true);
        }

        if (specHContent is null && style?.Get(PropertyId.Height) is CssCalcSize heightCalculation)
        {
            var autoHeight = standalone && heightCalculation.SizingBasis is CssKeyword { Name: "auto" } ? heightBasis ?? naturalHeight : naturalHeight;
            specHContent = Block.BlockLayout.ApplySize(image, heightCalculation, autoHeight, heightBasis, horizontal: false);
        }

        // SVG 2 §8.3: an unsized standalone axis fills the initial viewport independently of the viewBox ratio.
        if (standalone)
        {
            specWContent ??= availableWidth;
            specHContent ??= heightBasis;
        }

        // A ratio-only replaced box with an automatic height and a definite
        // min-height uses the transferred min-height as its preferred size.
        if (specWContent is null && specHContent is null && !contained
            && image.Natural == NaturalDimensions.RatioOnly
            && style is not null
            && style.Get(PropertyId.Height) is null or CssKeyword { Name: "auto" }
            && style.Get(PropertyId.MinHeight) is not (null or CssKeyword { Name: "auto" })
            && Block.BlockLayout.ContentBoxSize(image,
                Block.BlockLayout.ResolveHeight(style, PropertyId.MinHeight, heightBasis, _viewport, allowAuto: true), horizontal: false) is { } minHeightPreferred && minHeightPreferred > 0)
        {
            specHContent = minHeightPreferred;
        }

        var specWR = specWContent is { } sw0 ? sw0 + padH : (double?)null;
        var specHR = specHContent is { } sh0 ? sh0 + padV : (double?)null;

        // Intrinsic keywords on a replaced element use its natural size, or
        // the transferred size when the opposite axis is definite.
        var intrinsicWidthR = hasRatio
            ? (specHR ?? ihR) * ratio
            : iwR;
        var maxWValue = style?.Get(PropertyId.MaxWidth);
        double? maxW;
        if (Block.IntrinsicSizes.IsIntrinsicSizeKeyword(maxWValue))
        {
            maxW = intrinsicWidthR;
        }
        else if (Block.BlockLayout.IsStretchKeyword(maxWValue) || maxWValue is CssFunctionValue { Name: "stretch" })
        {
            maxW = Block.BlockLayout.StretchInlineWidthBound(image, maxWValue, stretchWidth, basis, _viewport) is { } bound ? bound + padH : null;
        }
        else if (maxWValue is CssKeyword { Name: "none" })
        {
            maxW = null;
        }
        else
        {
            maxW = Block.BlockLayout.ContentBoxSize(image, Block.BlockLayout.ResolveLength(style, PropertyId.MaxWidth, basis, _viewport), horizontal: true) is { } mw
                ? mw + padH : null;
        }

        var minWValue = style?.Get(PropertyId.MinWidth);
        var minW = (Block.IntrinsicSizes.IsIntrinsicSizeKeyword(minWValue)
            ? intrinsicWidthR
            : Block.BlockLayout.IsStretchKeyword(minWValue) || minWValue is CssFunctionValue { Name: "stretch" }
                ? Block.BlockLayout.StretchInlineWidthBound(image, minWValue, stretchWidth, basis, _viewport) is { } minBound ? minBound + padH : (double?)null
                : Block.BlockLayout.ContentBoxSize(image, Block.BlockLayout.ResolveLength(style, PropertyId.MinWidth, basis, _viewport), horizontal: true) is { } minContent ? minContent + padH : (double?)null) ?? 0;

        var widthForIntrinsicHeight = specWR is { } explicitWidth
            ? Math.Max(minW, Math.Min(maxW ?? double.PositiveInfinity, explicitWidth))
            : Math.Max(minW, Math.Min(maxW ?? double.PositiveInfinity, iwR));
        var intrinsicHeightR = hasRatio
            ? widthForIntrinsicHeight / ratio
            : ihR;

        // Percentage min/max-height resolve against the containing block's
        // height; when it is auto they behave as their initial values.
        var maxHValue = style?.Get(PropertyId.MaxHeight);
        double? maxH;
        if (Block.IntrinsicSizes.IsIntrinsicSizeKeyword(maxHValue))
        {
            maxH = intrinsicHeightR;
        }
        else if (Block.BlockLayout.IsStretchKeyword(maxHValue) || maxHValue is CssFunctionValue { Name: "stretch" })
        {
            maxH = Block.BlockLayout.StretchInlineHeightBound(image, maxHValue, heightBasis, heightBasis, _viewport) is { } hBound ? hBound + padV : null;
        }
        else if (maxHValue is CssKeyword { Name: "none" })
        {
            maxH = null;
        }
        else
        {
            maxH = Block.BlockLayout.ContentBoxSize(image, Block.BlockLayout.ResolveHeight(style, PropertyId.MaxHeight, heightBasis, _viewport, allowAuto: true), horizontal: false) is { } mh
                ? mh + padV : null;
        }

        var minHValue = style?.Get(PropertyId.MinHeight);
        var minH = (Block.IntrinsicSizes.IsIntrinsicSizeKeyword(minHValue)
            ? intrinsicHeightR
            : Block.BlockLayout.IsStretchKeyword(minHValue) || minHValue is CssFunctionValue { Name: "stretch" }
                ? Block.BlockLayout.StretchInlineHeightBound(image, minHValue, heightBasis, heightBasis, _viewport) is { } minHBound ? minHBound + padV : (double?)null
                : Block.BlockLayout.ContentBoxSize(image, Block.BlockLayout.ResolveHeight(style, PropertyId.MinHeight, heightBasis, _viewport, allowAuto: true), horizontal: false) is { } minHContent ? minHContent + padV : (double?)null) ?? 0;

        double w, h;
        if (specWR.HasValue && specHR.HasValue)
        {
            w = specWR.Value;
            h = specHR.Value;
        }
        else if (specWR.HasValue)
        {
            // CSS 2.1 §10.4: the auto axis follows the specified axis after
            // that axis meets its own min and max.
            w = Math.Max(minW, Math.Min(maxW ?? double.PositiveInfinity, specWR.Value));
            h = hasRatio ? w / ratio : ihR;
        }
        else if (specHR.HasValue)
        {
            h = Math.Max(minH, Math.Min(maxH ?? double.PositiveInfinity, specHR.Value));
            w = hasRatio ? h * ratio : iwR;
        }
        else if (!contained && hasRatio && (image.Natural == NaturalDimensions.RatioOnly
            || image.Element is Dom.Svg.SvgSvgElement && image.Source?.Natural is { Width: null, Height: null }))
        {
            // CSS 2.2 §10.3.2 sizes the margin box against the available width.
            // An auto-sized inline SVG has no intrinsic width to contribute.
            var edges = image.Margin.Horizontal + image.Border.Horizontal + image.Padding.Horizontal;
            w = !Block.IntrinsicSizes.IsProbe(availableWidth) ? Math.Max(0, availableWidth - edges) + padH
                : image.Element is Dom.Svg.SvgSvgElement ? Block.IntrinsicSizes.ContainsPercentage(style?.Get(PropertyId.Width)) ? 300 : 0
                : iwR;
            h = w / ratio;
        }
        else
        {
            // Both axes auto: natural dimensions supply both axes, unless a
            // specified ratio coerces them using the box selected by
            // box-sizing.
            w = iwR;
            h = image.Natural == NaturalDimensions.Size && !cssRatioOverrides
                ? ihR
                : cssRatioOverrides && hasRatio ? w / ratio : ihR;
        }

        (double Width, double Height) ToContent(double widthR, double heightR)
            => (Math.Max(0, widthR - padH), Math.Max(0, heightR - padV));

        if (hasRatio && !specWR.HasValue && !specHR.HasValue && Block.IntrinsicSizes.IsIntrinsicSizeKeyword(maxWValue))
        {
            maxW = Math.Max(intrinsicWidthR, minH * ratio);
        }

        if (!specWR.HasValue && !specHR.HasValue && hasRatio && w > 0 && h > 0)
        {
            var constrained = ConstrainAutoSize(w, h, minW, maxW ?? double.PositiveInfinity, minH, maxH ?? double.PositiveInfinity);
            return ToContent(constrained.Width, constrained.Height);
        }

        if (maxW.HasValue && w > maxW.Value)
        {
            var scale = maxW.Value / w;
            w = maxW.Value;
            if (!specHR.HasValue && hasRatio)
            {
                h *= scale;
            }
        }
        if (w < minW)
        {
            var scale = w > 0 ? minW / w : 1;
            w = minW;
            if (!specHR.HasValue && hasRatio)
            {
                h *= scale;
            }
        }
        if (maxH.HasValue && h > maxH.Value)
        {
            var scale = maxH.Value / h;
            h = maxH.Value;
            if (!specWR.HasValue && hasRatio)
            {
                w *= scale;
            }
        }
        if (h < minH)
        {
            var scale = h > 0 ? minH / h : 1;
            h = minH;
            if (!specWR.HasValue && hasRatio)
            {
                w *= scale;
            }
        }

        return ToContent(w, h);
    }

    /// <summary>
    /// CSS 2.2 §10.4 table for a replaced box with a ratio whose width and
    /// height are both auto: resolve the min/max violations of the natural
    /// size <paramref name="w"/> x <paramref name="h"/>, keeping the ratio
    /// unless one axis is too small and the other too large.
    /// </summary>
    private static (double Width, double Height) ConstrainAutoSize(double w, double h, double minW, double maxW, double minH, double maxH)
    {
        maxW = Math.Max(minW, maxW);
        maxH = Math.Max(minH, maxH);
        var wide = w > maxW;
        var narrow = w < minW;
        var tall = h > maxH;
        var flat = h < minH;
        if (wide && tall)
        {
            return maxW / w <= maxH / h ? (maxW, Math.Max(minH, maxW * h / w)) : (Math.Max(minW, maxH * w / h), maxH);
        }

        if (narrow && flat)
        {
            return minW / w <= minH / h ? (Math.Min(maxW, minH * w / h), minH) : (minW, Math.Min(maxH, minW * h / w));
        }

        if (narrow && tall)
        {
            return (minW, maxH);
        }

        if (wide && flat)
        {
            return (maxW, minH);
        }

        if (wide)
        {
            return (maxW, Math.Max(maxW * h / w, minH));
        }

        if (narrow)
        {
            return (minW, Math.Min(minW * h / w, maxH));
        }

        if (tall)
        {
            return (Math.Max(maxH * w / h, minW), maxH);
        }

        return flat ? (Math.Min(minH * w / h, maxW), minH) : (w, h);
    }

    /// <summary>
    /// Marks the content of an inline box that holds no text with an empty
    /// fragment from <paramref name="x"/>, <paramref name="width"/> wide, on
    /// the baseline its own font would set there (CSS 2.2 §10.6.1: the
    /// content area comes from the font, not from replaced content inside).
    /// Line alignment moves it like text.
    /// </summary>
    private void PlaceEmptyAnchor(InlineBox box, List<(TextBox Owner, int Index)> fragments, double x, double width, double y, double lineHeight)
    {
        var anchor = NewEmptyAnchor(box, out var baseline);
        box.EmptyAnchor = anchor;
        AddFragment(anchor, fragments, new TextFragment(string.Empty, x, y, width, lineHeight, baseline));
        _lineStates.Peek().AddText(anchor, 0, baseline, ResolveLineHeight(box.Style, ResolveFontSize(box.Style), ResolveFontSpec(box.Style)));
    }

    // A box whose content starts on a later line still occupies its opening
    // line with a zero-width fragment (CSSOM View client rects).
    private void PlaceOpeningAnchor(InlineBox box, List<(TextBox Owner, int Index)> fragments, int index, double x, double y, double lineHeight)
    {
        var anchor = NewEmptyAnchor(box, out var baseline);
        box.EmptyAnchor = anchor;
        anchor.Fragments.Add(new TextFragment(string.Empty, x, y, 0, lineHeight, baseline));
        fragments.Insert(index, (anchor, 0));
    }

    private TextBox NewEmptyAnchor(InlineBox box, out double baseline)
    {
        var fontSize = ResolveFontSize(box.Style);
        var spec = ResolveFontSpec(box.Style);
        var ascent = _measurer.Baseline(fontSize, spec);
        var boxLineHeight = ResolveLineHeight(box.Style, fontSize, spec);
        baseline = _measurer.Baseline(fontSize, spec, boxLineHeight);
        return new TextBox(string.Empty, box.Style)
        {
            ContentAreaAscent = ascent,
            ContentAreaHeight = _measurer.NormalLineHeight(fontSize, spec),
        };
    }

    private static bool HasFragmentAtY(List<(TextBox Owner, int Index)> fragments, int start, double y)
    {
        for (var i = start; i < fragments.Count; i++)
        {
            var (owner, index) = fragments[i];
            if (owner.Fragments[index].Y.Equals(y))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Opens the layout bounds of <paramref name="box"/> (CSS 2.1 §10.8.1):
    /// its line-height around its own baseline.
    /// </summary>
    private void OpenInlineBounds(LineState line, InlineBox box, ComputedStyle? firstLine)
    {
        line.OpenInlineBox(InlineBounds(box.Style), firstLine is not null && line.Lines.Count == 0 ? InlineBounds(firstLine) : null);
    }

    private LineStrut? InlineBounds(ComputedStyle? style)
    {
        if (style?.Get(PropertyId.VerticalAlign) is not (null or CssKeyword { Name: "baseline" }))
        {
            return null;
        }
        var size = ResolveFontSize(style);
        var spec = ResolveFontSpec(style);
        var height = ResolveLineHeight(style, size, spec);
        return new LineStrut(height, _measurer.Baseline(size, spec, height));
    }

    private static void AddFragment(TextBox owner, List<(TextBox Owner, int Index)> fragments, TextFragment fragment)
    {
        owner.Fragments.Add(fragment);
        fragments.Add((owner, owner.Fragments.Count - 1));
    }

    private static void TrimLineEndSpaces(
        List<LineSpan> lines,
        List<(TextBox Owner, int Index)> fragments,
        List<InlineEdges> endEdges,
        List<ImageBox> placedImages,
        List<InlineBox> placedAtomics,
        Block.FloatShapeAxes axes)
    {
        var lastCandidate = fragments.Count - 1;
        while (lastCandidate >= 0)
        {
            var (owner, index) = fragments[lastCandidate];
            if (CanTrim(owner, owner.Fragments[index]))
            {
                break;
            }

            lastCandidate--;
        }
        if (lastCandidate < 0)
        {
            return;
        }

        var contentEnd = new double[lines.Count];
        var previousY = double.NaN;
        var previousLine = 0;
        foreach (var (owner, index) in fragments)
        {
            var fragment = owner.Fragments[index];
            // Empty anchors carry inline box edges, not ink; they do not keep
            // trailing collapsible spaces at the end of the line.
            if (!CanTrim(owner, fragment) && fragment.Text.Length != 0)
            {
                var line = FragmentLine(fragment.Y);
                contentEnd[line] = Math.Max(contentEnd[line], fragment.X + fragment.Width);
            }
        }

        foreach (var image in placedImages)
        {
            SetEnd(image);
        }
        foreach (var atomic in placedAtomics)
        {
            SetEnd(atomic);
        }

        // Remove the trailing spaces and move what follows them on the line
        // left, including empty inline-box anchors and their borders.
        var removed = new double[lines.Count];
        var edgeIndex = 0;
        for (var i = 0; i < fragments.Count; i++)
        {
            var (owner, index) = fragments[i];
            var fragment = owner.Fragments[index];
            var line = FragmentLine(fragment.Y);
            if (fragment.X >= contentEnd[line] && CanTrim(owner, fragment))
            {
                owner.Fragments[index] = fragment with { X = fragment.X - removed[line], Width = 0, Shaped = null };
                removed[line] += fragment.Width;
            }
            else if (removed[line] != 0 && fragment.Text.Length == 0)
            {
                owner.Fragments[index] = fragment with { X = fragment.X - removed[line] };
            }

            while (edgeIndex < endEdges.Count && endEdges[edgeIndex].FragmentCount <= i + 1)
            {
                var edge = endEdges[edgeIndex++];
                if (edge.FragmentCount == i + 1)
                {
                    edge.Box.EndEdgeX -= removed[line];
                }
            }
        }

        static bool CanTrim(TextBox owner, TextFragment fragment)
            => WhiteSpaceMode.IsTrimmableSpace(fragment.Text) && WhiteSpaceMode.Resolve(owner.Style).CollapseSpaces;

        int FragmentLine(double y)
        {
            if (y != previousY)
            {
                previousY = y;
                previousLine = LineAt(lines, y);
            }

            return previousLine;
        }

        void SetEnd(Box.Box box)
        {
            var line = LineAt(lines, box.Frame.Y - BlockStartMargin(box.Margin, axes));
            contentEnd[line] = Math.Max(contentEnd[line], box.Frame.Right);
        }
    }

    // CSS Text 3 §4.1.2: trailing white space that hangs is ink overflow and
    // does not extend the scrollable overflow area.
    private static void MarkHangingWhitespace(
        List<LineSpan> lines,
        List<(TextBox Owner, int Index)> fragments,
        List<ImageBox> placedImages,
        List<InlineBox> placedAtomics)
    {
        var inkEnd = new double[lines.Count];
        Array.Fill(inkEnd, double.NegativeInfinity);
        var previousY = double.NaN;
        var previousLine = 0;
        for (var i = 0; i < fragments.Count; i++)
        {
            var (owner, index) = fragments[i];
            var fragment = owner.Fragments[index];
            if (fragment.Text.Length == 0 || IsAllWhitespaceFragment(fragment.Text))
            {
                continue;
            }
            var line = FragmentLine(fragment.Y);
            inkEnd[line] = Math.Max(inkEnd[line], fragment.X + fragment.Width);
        }
        foreach (var image in placedImages)
        {
            AddEnd(image.Frame);
        }
        foreach (var atomic in placedAtomics)
        {
            AddEnd(atomic.Frame);
        }

        for (var i = 0; i < fragments.Count; i++)
        {
            var (owner, index) = fragments[i];
            var fragment = owner.Fragments[index];
            if (fragment.Width <= 0 || !IsAllWhitespaceFragment(fragment.Text))
            {
                continue;
            }
            var line = FragmentLine(fragment.Y);
            if (fragment.X < inkEnd[line] - 0.001)
            {
                continue;
            }
            var mode = WhiteSpaceMode.Resolve(owner.Style);
            if (mode.BreakSpaces || (mode.PreserveSpaces && !mode.Wrap))
            {
                continue;
            }
            var span = lines[line];
            var hang = fragment.Width;
            if (mode.PreserveSpaces && span.ForcedBreak
                && !HasUnconditionallyHangingWhitespaceAfter(fragments, i, fragment.Y))
            {
                var right = span.Right;
                hang = fragment.X >= right - WrapTolerance ? fragment.Width
                    : Math.Max(0, fragment.X + fragment.Width - right);
            }
            if (hang > 0)
            {
                owner.Fragments[index] = fragment with { HangingWhitespace = hang };
            }
        }

        int FragmentLine(double y)
        {
            if (y != previousY)
            {
                previousY = y;
                previousLine = LineAt(lines, y);
            }

            return previousLine;
        }

        void AddEnd(Rect frame)
        {
            var line = LineAt(lines, frame.Y);
            inkEnd[line] = Math.Max(inkEnd[line], frame.Right);
        }
    }

    private static bool IsAllWhitespaceFragment(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }
        foreach (var c in text)
        {
            if (c is not (' ' or '\t') && !WhiteSpaceMode.IsOtherSpaceSeparator(c))
            {
                return false;
            }
        }
        return true;
    }

    private bool AlignLines(
        Box.Box container,
        List<LineSpan> lineSpans,
        List<(TextBox Owner, int Index)> fragments,
        List<ImageBox> placedImages,
        List<InlineBox> placedAtomics,
        List<InlineEdges> endEdges,
        Block.FloatShapeAxes axes,
        Dictionary<(TextBox, int), RubyColumn>? ruby,
        ComputedStyle? firstLine, List<AlignedItem> aligned)
    {
        var style = container.Style;
        var paragraphAlign = (style?.Get(PropertyId.TextAlignAll) as CssKeyword)?.Name ?? "start";
        paragraphAlign = Block.BlockJustification.LegacyTextPosition(paragraphAlign) ?? paragraphAlign;
        var blockRtl = style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var blockStyle = container is AnonymousBlockBox ? container.Parent?.Style : style;
        var plaintext = blockStyle?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "plaintext" };

        var lastAlign = (style?.Get(PropertyId.TextAlignLast) as CssKeyword)?.Name ?? "auto";
        if (lastAlign == "match-parent")
        {
            var parent = container is AnonymousBlockBox ? container.Parent?.Parent?.Style : container.Parent?.Style;
            var parentAlign = (parent?.Get(PropertyId.TextAlignAll) as CssKeyword)?.Name ?? "start";
            parentAlign = Block.BlockJustification.LegacyTextPosition(parentAlign) ?? parentAlign;
            var parentRtl = parent?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
            lastAlign = parentAlign switch
            {
                "start" or "justify" => parentRtl ? "right" : "left",
                "end" => parentRtl ? "left" : "right",
                _ => parentAlign,
            };
        }
        var bidi = _measurer as IBidiTextMeasurer;
        var reorder = bidi is not null && (plaintext || blockRtl || NeedsBidi(blockStyle, fragments, placedImages, placedAtomics));
        var group = _textGroup?.Contains(container) == true ? _textGroup : null;
        var mode = group?.Mode ?? GroupMode(blockStyle);
        if ((mode == 0 && !reorder && !plaintext && paragraphAlign is "start" or "left" && lastAlign is "auto" && !blockRtl) ||
            (fragments.Count == 0 && placedImages.Count == 0 && placedAtomics.Count == 0))
        {
            return false;
        }

        // Group fragments, images, and atomic inline-blocks by line so
        // per-line alignment shifts apply uniformly to everything on the line.
        var lines = new Dictionary<int, LineContents>();
        for (var i = 0; i < fragments.Count; i++)
        {
            var item = fragments[i];
            var frag = item.Owner.Fragments[item.Index];
            var key = LineAt(lineSpans, frag.Y);
            if (!lines.TryGetValue(key, out var line))
            {
                line = new LineContents();
            }

            line.Texts.Add(item);
            // The next item already includes any space before it in its
            // position. Only advances at the end can affect the visible edge.
            var alignmentEnd = AlignmentEnd(frag, item.Owner.Style ?? style, lineSpans[key],
                HasUnconditionallyHangingWhitespaceAfter(fragments, i, frag.Y));
            line.RightEdge = Math.Max(line.RightEdge, alignmentEnd);
            lines[key] = line;
        }
        foreach (var image in placedImages)
        {
            var key = LineAt(lineSpans, image.Frame.Y - BlockStartMargin(image.Margin, axes));
            if (!lines.TryGetValue(key, out var line))
            {
                line = new LineContents();
            }

            line.Images.Add(image);
            line.RightEdge = Math.Max(line.RightEdge, image.Frame.X + image.Frame.Width);
            lines[key] = line;
        }
        foreach (var atomic in placedAtomics)
        {
            var key = LineAt(lineSpans, atomic.Frame.Y - BlockStartMargin(atomic.Margin, axes));
            if (!lines.TryGetValue(key, out var line))
            {
                line = new LineContents();
            }

            line.Atomics.Add(atomic);
            line.RightEdge = Math.Max(line.RightEdge, atomic.Frame.X + atomic.Frame.Width);
            lines[key] = line;
        }

        foreach (var edge in endEdges)
        {
            if (edge.Start >= edge.FragmentCount || edge.FragmentCount > fragments.Count || edge.Box.Metrics is not { } metrics)
            {
                continue;
            }
            var left = InlineEdgeSize(edge.Box, metrics, axes, start: true, out _);
            var right = InlineEdgeSize(edge.Box, metrics, axes, start: false, out _);
            if (left == 0 && right == 0)
            {
                continue;
            }
            var (firstOwner, firstIndex) = fragments[edge.Start];
            var (lastOwner, lastIndex) = fragments[edge.FragmentCount - 1];
            var first = LineAt(lineSpans, firstOwner.Fragments[firstIndex].Y);
            var last = LineAt(lineSpans, lastOwner.Fragments[lastIndex].Y);
            var end = lines[last];
            if (right != 0)
            {
                // A trailing margin, padding or border is part of the line,
                // even when it follows the final glyph or a collapsed space.
                end.RightEdge = Math.Max(end.RightEdge, edge.Box.EndEdgeX);
            }
            if (reorder)
            {
                lines[first].AddEdge(edge.Box, left, first == last ? right : 0);
                if (first != last)
                {
                    end.AddEdge(edge.Box, 0, right);
                }
            }
        }
        var paragraphs = plaintext ? PlaintextDirections() : null;
        if (reorder)
        {
            ReorderParagraphs(lines, lineSpans, fragments, blockStyle, blockRtl, paragraphs, bidi!);
        }
        if (paragraphs is not null)
        {
            // CSS Text 3 §6.2. A neutral paragraph is ordered LTR by P3,
            // but its line boxes take their alignment from the preceding
            // line, or from the containing block on the first line.
            var previous = blockRtl;
            for (var i = 0; i < paragraphs.Length; i++)
            {
                previous = paragraphs[i] ?? previous;
                paragraphs[i] = previous;
            }
        }
        var paragraph = new ParagraphAlignment(lines, lineSpans, paragraphs, blockRtl, paragraphAlign, lastAlign, reorder, ruby);
        if (group is not null)
        {
            group.Add(container, paragraph, firstLine, fragments, aligned);
            return true;
        }
        AlignParagraph(paragraph, mode == 0 ? default : paragraph.Padding(mode));
        return false;

        // CSS Writing Modes 3 §2.3. A soft break keeps its paragraph's direction,
        // even if the first strong character occurs on a later line.
        bool?[] PlaintextDirections()
        {
            var directions = new bool?[lineSpans.Count];
            var start = 0;
            var depth = 0;
            bool? first = null;
            for (var i = 0; i < lineSpans.Count; i++)
            {
                if (first is null && lines.TryGetValue(i, out var group))
                {
                    foreach (var (owner, index) in group.Texts)
                    {
                        first = ParagraphDirection(owner, index, ref depth);
                        if (first.HasValue)
                        {
                            break;
                        }
                    }
                }
                if (lineSpans[i].ForcedBreak || i + 1 == lineSpans.Count)
                {
                    directions.AsSpan(start, i - start + 1).Fill(first);
                    start = i + 1;
                    depth = 0;
                    first = null;
                }
            }
            return directions;
        }
    }

    private static bool? ParagraphDirection(TextBox owner, int index, ref int isolateDepth)
    {
        for (var box = owner.Parent; box is InlineBox; box = box.Parent)
        {
            if (box.Style?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "isolate" or "isolate-override" or "plaintext" })
            {
                return null;
            }
        }
        // UAX #9 P2 skips the contents of every isolate, including nested
        // initiators split across fragments.
        var text = owner.Fragments[index].Text.AsSpan();
        while (!text.IsEmpty)
        {
            var control = text.IndexOfAnyInRange('\u2066', '\u2069');
            if (isolateDepth == 0 && HtmlDirectionality.FirstStrong(control < 0 ? text : text[..control]) is { } rtl)
            {
                return rtl;
            }
            if (control < 0)
            {
                break;
            }
            isolateDepth = text[control] == '\u2069' ? Math.Max(0, isolateDepth - 1) : isolateDepth + 1;
            text = text[(control + 1)..];
        }
        return null;
    }

    private void AlignParagraph(in ParagraphAlignment paragraph, GroupPadding padding)
    {
        var (lines, lineSpans, paragraphs, blockRtl, paragraphAlign, lastAlign, reorder, ruby) = paragraph;
        foreach (var (index, line) in lines)
        {
            var rtl = paragraphs?[index] ?? blockRtl;
            var align = paragraphAlign switch
            {
                "start" => rtl ? "right" : "left",
                "end" => rtl ? "left" : "right",
                _ => paragraphAlign,
            };
            // The line box ends at the floats beside it (CSS 2.2 §9.5).
            var lineRight = lineSpans[index].Right - padding.Total;
            var lineAlign = align;
            if (lineSpans[index].ForcedBreak || index == lineSpans.Count - 1)
            {
                lineAlign = lastAlign switch
                {
                    "auto" => align == "justify" ? (rtl ? "right" : "left") : align,
                    "start" => rtl ? "right" : "left",
                    "end" => rtl ? "left" : "right",
                    _ => lastAlign,
                };
            }
            if (lineAlign == "justify" && lineRight > line.RightEdge
                && (ruby is null || !JustifyRubyLine(line, ruby, lineRight - line.RightEdge))
                && !JustifyLine(line.Texts, line.Images, line.Atomics, lineSpans[index].Left, line.RightEdge, lineRight - line.RightEdge))
            {
                // CSS Text 3 §6.4.3. A line without opportunities uses the last-line alignment.
                lineAlign = lastAlign switch
                {
                    "justify" => align == "justify" || line.Texts.TrueForAll(static item => item.Owner.Fragments[item.Index].Text.Length == 0)
                        ? "center" : align,
                    "start" or "auto" => rtl ? "right" : "left",
                    "end" => rtl ? "left" : "right",
                    _ => lastAlign,
                };
            }
            var offset = lineAlign switch
            {
                // An overlong line overflows on the inline-end side.
                _ when rtl && lineRight < line.RightEdge => lineRight - line.RightEdge,
                "center" => Math.Max(0, (lineRight - line.RightEdge) / 2d),
                "right" => Math.Max(0, lineRight - line.RightEdge),
                _ => 0,
            };
            offset += padding.Left;
            // Atomic inlines are bidi neutrals. A line of neutrals takes the paragraph direction.
            var reverse = !reorder && rtl && line.Images.Count + line.Atomics.Count > 1 &&
                line.Texts.TrueForAll(item => string.IsNullOrWhiteSpace(item.Owner.Fragments[item.Index].Text));
            var edges = lineSpans[index].Left + line.RightEdge;
            if (offset == 0 && !reverse)
            {
                continue;
            }

            foreach (var item in line.Texts)
            {
                var fragment = item.Owner.Fragments[item.Index];
                item.Owner.Fragments[item.Index] = fragment with { X = (reverse ? edges - fragment.X - fragment.Width : fragment.X) + offset };
            }
            foreach (var image in line.Images)
            {
                image.Frame = image.Frame with { X = (reverse ? edges - image.Frame.Right + image.Margin.Left - image.Margin.Right : image.Frame.X) + offset };
            }
            foreach (var atomic in line.Atomics)
            {
                atomic.Frame = atomic.Frame with { X = (reverse ? edges - atomic.Frame.Right + atomic.Margin.Left - atomic.Margin.Right : atomic.Frame.X) + offset };
            }
        }
    }

    private static double AlignmentEnd(TextFragment fragment, ComputedStyle? style, LineSpan line,
        bool followedByUnconditionalHang)
    {
        var separator = fragment.Text.Length == 1 && WhiteSpaceMode.IsOtherSpaceSeparator(fragment.Text[0]);
        var end = fragment.X + fragment.Width - fragment.HangingEnd;
        if (!separator && !IsWhitespaceText(fragment.Text))
        {
            return end;
        }

        var spaces = WhiteSpaceMode.Resolve(style);
        if (spaces.BreakSpaces || (spaces.PreserveSpaces && !spaces.Wrap))
        {
            return end;
        }

        // CSS Text 3 §8.2: only the overflowing part of a conditionally
        // hanging sequence hangs. A fully hanging fragment has no edge.
        // Preserved spaces followed by an unconditionally hanging glyph are
        // not followed by the forced break and hang unconditionally.
        return spaces.PreserveSpaces && line.ForcedBreak && !followedByUnconditionalHang
            && fragment.X < line.Right - WrapTolerance
            ? Math.Min(end, line.Right)
            : 0;
    }

    // True when another trailing whitespace fragment on the same line hangs
    // unconditionally, such as an ideographic space under white-space:normal.
    private static bool HasUnconditionallyHangingWhitespaceAfter(
        List<(TextBox Owner, int Index)> fragments, int index, double y)
    {
        for (var i = index + 1; i < fragments.Count; i++)
        {
            var (owner, at) = fragments[i];
            var next = owner.Fragments[at];
            if (Math.Abs(next.Y - y) > 0.001)
            {
                break;
            }
            if (next.Text.Length == 0)
            {
                continue;
            }
            if (!IsWhitespaceText(next.Text) && !IsOtherSpaceSeparatorText(next.Text))
            {
                return false;
            }
            var mode = WhiteSpaceMode.Resolve(owner.Style);
            if (mode.CollapseSpaces && WhiteSpaceMode.IsTrimmableSpace(next.Text))
            {
                // Collapsible spaces are removed at the end of the line.
                continue;
            }
            if (mode.CollapseSpaces && !mode.BreakSpaces)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The fragments [<paramref name="Start"/>, <paramref name="End"/>) of
    /// <paramref name="Owner"/>: the layout bounds of their inline boxes span
    /// <paramref name="Height"/> from <paramref name="Top"/>, and their
    /// baseline is <paramref name="BaselineShift"/>, both relative to the
    /// root inline box's baseline.
    /// </summary>
    private readonly record struct InlineText(TextBox Owner, int Start, int End, double Top, double Height, double BaselineShift);

    /// <summary>A line box: its top in the container's content space, its
    /// height, and its left and right edges between the floats beside it.</summary>
    private readonly record struct LineSpan(double Top, double Height, double Left, double Right, double ReservedGrowth = 0, bool ForcedBreak = false)
    {
        public double? ClearFloor { get; init; }
    }

    /// <summary>The state of one <see cref="LayoutLines"/> call: its closed
    /// lines, its float context, and the edges of the current line.</summary>
    private readonly record struct LineStrut(double Height, double Baseline);

    private sealed class LineState(
        List<LineSpan> lines,
        Block.FloatSpace floats,
        double width,
        LineStrut normal,
        LineStrut firstStrut,
        ComputedStyle? containerStyle,
        bool verticalLines,
        BalanceProbe? balance,
        bool hasInlineFloats,
        List<AlignedItem> aligned,
        List<(TextBox Owner, int Index)> fragments,
        List<ImageBox> images,
        List<InlineBox> atomics,
        List<Box.Box> staticBoxes)
    {
        public double NormalHeight => normal.Height;
        public int CollapseBoundary { get; set; }
        private LineStrut Strut => Lines.Count == 0 ? firstStrut : normal;
        private double _bandHeight = firstStrut.Height;

        // The union of the layout bounds of the root inline box and the open
        // inline boxes, relative to the root baseline. Null inside a box whose
        // vertical-align is not baseline.
        private readonly Stack<(double Top, double Bottom)?> _openBounds = new([(-normal.Baseline, normal.Height - normal.Baseline)]);
        private Stack<(double Top, double Bottom)?>? _firstBounds;

        /// <summary>Text whose placement differs from the strut's.</summary>
        public List<InlineText> Texts { get; } = [];
        public Dictionary<(TextBox, int), RubyColumn>? RubySlots { get; set; }
        public (int Line, double End, double TabEnd) RubyClearance { get; set; }

        public void OpenInlineBox(LineStrut? box, LineStrut? first)
        {
            if (first.HasValue || _firstBounds is not null && Lines.Count == 0)
            {
                _firstBounds ??= new([(-firstStrut.Baseline, firstStrut.Height - firstStrut.Baseline)]);
                Push(_firstBounds, first ?? box);
            }
            Push(_openBounds, box);

            static void Push(Stack<(double Top, double Bottom)?> bounds, LineStrut? strut)
                => bounds.Push(strut is { } item && bounds.Peek() is { } outer
                    ? (Math.Min(outer.Top, -item.Baseline), Math.Max(outer.Bottom, item.Height - item.Baseline))
                    : null);
        }

        public void CloseInlineBox()
        {
            if (_firstBounds is { Count: > 1 } && Lines.Count == 0)
            {
                _firstBounds.Pop();
            }
            _openBounds.Pop();
        }

        /// <summary>
        /// Records the fragments of <paramref name="owner"/> from
        /// <paramref name="start"/> on, whose own baseline is
        /// <paramref name="textBaseline"/> below the top of a
        /// <paramref name="textLineHeight"/> line.
        /// </summary>
        public void AddText(TextBox owner, int start, double textBaseline, double textLineHeight, bool includeFallback = false)
        {
            var end = owner.Fragments.Count;
            if (VerticalLines || start == end)
            {
                return;
            }

            var first = owner.FirstLineStyle is not null && (Lines.Count == 0 || owner.Fragments[start].Y == Lines[0].Top);
            var (strutHeight, baseline) = first ? firstStrut : normal;
            var bounds = first
                ? _firstBounds is null ? (-baseline, strutHeight - baseline) : _firstBounds.Peek()
                : _openBounds.Peek();
            if (bounds is { } outer)
            {
                var top = Math.Min(outer.Item1, -textBaseline);
                var bottom = Math.Max(outer.Item2, textLineHeight - textBaseline);
                if (textBaseline != baseline || top != -baseline || bottom != strutHeight - baseline)
                {
                    Texts.Add(new InlineText(owner, start, end, top, bottom - top, 0));
                }
                if (includeFallback)
                {
                    for (var index = start; index < end; index++)
                    {
                        if (owner.Fragments[index].Shaped?.FallbackBounds is { } fallback
                            && (-fallback.Ascent < top || fallback.Descent > bottom))
                        {
                            Texts.Add(new InlineText(owner, index, index + 1, -fallback.Ascent, fallback.Ascent + fallback.Descent, 0));
                        }
                    }
                }
            }
            else if (textLineHeight > strutHeight)
            {
                // Text in a box with another vertical-align keeps its own
                // baseline below the strut's top.
                Texts.Add(new InlineText(owner, start, end, -baseline, textLineHeight, textBaseline - baseline));
            }
        }

        public List<LineSpan> Lines { get; } = lines;

        public Block.FloatSpace Floats { get; } = floats;

        public double Width { get; } = width;

        public bool IsMinContentProbe { get; set; }
        public int ConsecutiveHyphens { get; set; }

        public bool VerticalLines { get; } = verticalLines;

        public double ReplacedAscent(double height) => VerticalLines ? (height - Strut.Height) / 2 + Strut.Baseline : height;

        public ComputedStyle? ContainerStyle { get; } = containerStyle;

        public double Left { get; private set; }

        public double Right { get; private set; } = width;

        public int BalanceGroup { get; set; }

        public double WrapRight => balance is null ? Right
            : Math.Max(Left, Right - (Width - balance.WidthAt(BalanceGroup, Lines.Count)));

        /// <summary>
        /// CSS Break 3 §5.4 <c>box-decoration-break: clone</c>: the start
        /// edges of open cloned boxes that begin the current line, and the end
        /// edges every line of an open cloned box keeps room for.
        /// </summary>
        public double CloneStart { get; private set; }

        public double CloneEnd { get; private set; }

        // The start edges of open cloned boxes, and the part of them placed
        // since the last word, which moves with that word when it wraps.
        private double _openCloneStart;
        private double _pendingCloneStart;

        public void OpenClone(double start, double end)
        {
            _openCloneStart += start;
            _pendingCloneStart += start;
            CloneEnd += end;
        }

        public void CloseClone(double start, double end)
        {
            _openCloneStart -= start;
            _pendingCloneStart = Math.Max(0, _pendingCloneStart - start);
            CloneEnd -= end;
        }

        /// <summary>Content was placed: the open start edges stay on this line.</summary>
        public void PlaceContent() => _pendingCloneStart = 0;

        public bool HasFragments => fragments.Count != 0;

        public void HangAtStart(double amount, ref double cursor)
        {
            if (!VerticalLines && !IsMinContentProbe && !Block.IntrinsicSizes.IsProbe(Width)
                && ContainerStyle?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" })
            {
                RightIndent -= amount;
                Right += amount;
            }
            else
            {
                _leftIndent -= amount;
                Left -= amount;
                cursor -= amount;
            }
        }

        public TextIndent Indent { get; set; }
        private double _leftIndent;
        public double RightIndent { get; private set; }

        /// <summary>A new line starts with the edges of the cloned boxes still open.</summary>
        public void StartLine(bool first, bool forced)
        {
            // An indent is a start margin on the line, not content that can
            // wrap away from the first word or atomic inline.
            var amount = Indent.At(first, forced);
            if (amount != 0 && !VerticalLines && !IsMinContentProbe && !Block.IntrinsicSizes.IsProbe(Width)
                && ContainerStyle?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" })
            {
                RightIndent = amount;
                _leftIndent = 0;
            }
            else
            {
                _leftIndent = amount;
                RightIndent = 0;
            }

            CloneStart = _openCloneStart - _pendingCloneStart;
            VerticalExtent = default;
        }

        /// <summary>Floats that did not fit on the current line. They go
        /// below it (CSS 2.2 §9.5.1).</summary>
        public List<(Box.Box Box, int FragmentCount)> PendingFloats { get; } = [];

        public void FitEdges(double y, double? height = null)
        {
            _bandHeight = Floats.Context.Count > 0 ? height ?? _bandHeight : Strut.Height;
            (Left, Right) = GetEdges(y, _bandHeight);
        }

        private (double Left, double Right) GetEdges(double y, double height)
        {
            var (left, right) = Floats.Context.LineEdgesAt(Floats.Y + y, height, Floats.X, Floats.X + Width);
            return (left - Floats.X + _leftIndent, right - Floats.X - RightIndent);
        }

        public bool TryExpandBand(double top, double height, double additionalWidth, ref double cursorX, bool allowOverflow = false)
        {
            if (Floats.Context.Count == 0 || height <= _bandHeight)
            {
                return true;
            }

            var (left, right) = GetEdges(top, height);
            var used = cursorX - Left;
            if (!allowOverflow && cursorX > Left + CloneStart && used + additionalWidth + CloneEnd > right - left + WrapTolerance)
            {
                return false;
            }

            var dx = left - Left;
            _bandHeight = height;
            (Left, Right) = (left, right);
            ShiftContent(top, dx, ref cursorX);
            return true;
        }

        public void ShiftContent(double top, double dx, ref double cursorX)
        {
            if (dx == 0)
            {
                return;
            }

            cursorX += dx;
            foreach (var (owner, index) in fragments)
            {
                var fragment = owner.Fragments[index];
                if (fragment.Y == top)
                {
                    owner.Fragments[index] = fragment with { X = fragment.X + dx };
                }
            }

            foreach (var image in images)
            {
                if (image.Frame.Y == top)
                {
                    image.Frame = image.Frame with { X = image.Frame.X + dx };
                }
            }

            foreach (var atomic in atomics)
            {
                if (atomic.Frame.Y == top)
                {
                    atomic.Frame = atomic.Frame with { X = atomic.Frame.X + dx };
                }
            }

            foreach (var box in staticBoxes)
            {
                if (box.StaticY == top && Block.BlockLayout.IsInlineLevelOutOfFlow(box))
                {
                    box.StaticX += dx;
                }
            }
        }

        public LineVerticalExtent VerticalExtent { get; set; }

        public void AddAlignedItem(AlignedItem item)
        {
            aligned.Add(item);
            var extent = VerticalExtent;
            extent.Include(item, Strut.Baseline);
            VerticalExtent = extent;
        }

        public bool HasFloats => hasInlineFloats || Floats.Context.Count > 0;

        public double UsedHeight(double height, AlignedItem? additional = null)
        {
            if (!HasFloats)
            {
                return height;
            }

            var extent = VerticalExtent;
            extent.IncludeStrut(height);
            if (additional is { } item)
            {
                extent.Include(item, Strut.Baseline);
            }

            return extent.Resolve().Height;
        }

        /// <summary>True when floats narrow the current line.</summary>
        public bool Narrowed => Left > _leftIndent || Right < Width - RightIndent;

        public double? NextFitOffset(double y, double firstY)
            => Floats.Context.NextLineOffset(Floats.Y + y, _bandHeight, Floats.Y + firstY);

        public void PlacePendingFloats(double top, int before = int.MaxValue)
        {
            var count = 0;
            while (count < PendingFloats.Count && PendingFloats[count].FragmentCount <= before)
            {
                Block.BlockLayout.PlaceFloat(PendingFloats[count].Box, Floats, Width, top);
                count++;
            }

            PendingFloats.RemoveRange(0, count);
        }
    }

    private double LineLeft => _lineStates.Peek() is var line ? line.Left + line.CloneStart : 0;

    private const double WrapTolerance = 0.05;

    private double PhysicalLineRight => _lineStates.Peek() is var line ? line.Right - line.CloneEnd : 0;

    private double LineRight => _lineStates.Peek() is var line ? line.WrapRight - line.CloneEnd : 0;

    /// <summary>
    /// CSS 2.2 §9.5: moves an empty line down past floats until content
    /// <paramref name="width"/> wide fits beside them or no float narrows
    /// it. The pen keeps its offset from the line's left edge.
    /// </summary>
    private void FitLine(double width, ref double cursorX, ref double cursorY)
    {
        var line = _lineStates.Peek();
        width += cursorX - line.Left + line.CloneEnd;
        var firstY = cursorY;
        while (line.Narrowed && width > line.Right - line.Left + 0.01
            && line.NextFitOffset(cursorY, firstY) is { } next
            && next - line.Floats.Y > cursorY)
        {
            var offset = cursorX - line.Left;
            cursorY = next - line.Floats.Y;
            line.FitEdges(cursorY);
            cursorX = line.Left + offset;
        }
    }

    /// <summary>
    /// CSS 2.2 §9.5.1: places a float met in the line at the current line's
    /// top when it fits beside the content already there, which a left float
    /// pushes right; otherwise it goes below the line.
    /// </summary>
    private void PlaceFloat(
        Box.Box box,
        ref double cursorX,
        double cursorY,
        double currentLineHeight,
        List<(TextBox Owner, int Index)> fragments,
        List<InlineRun> runs,
        int nextRun,
        bool inUnbrokenText)
    {
        if (FloatLayout is null)
        {
            return;
        }

        var line = _lineStates.Peek();
        if (line.VerticalLines)
        {
            FloatLayout.LayoutVerticalFloatBox(box, line.Width, _percentageHeightBasis ?? line.Width, measure: false);
        }
        else
        {
            FloatLayout.LayoutFloatBox(box, line.Width, _percentageHeightBasis);
        }
        var used = cursorX - line.Left;
        var lastSpace = 0d;
        // A space that ends the line hangs, so it takes no room from the float.
        if (fragments.Count > 0 && fragments[^1] is var (lastOwner, lastIndex)
            && lastOwner.Fragments[lastIndex] is { } last && last.Y == cursorY
            && string.IsNullOrWhiteSpace(last.Text) && !WhiteSpaceMode.Resolve(lastOwner.Style).BreakSpaces
            && Math.Abs(last.X + last.Width - cursorX) < 0.01)
        {
            lastSpace = last.Width;
            used -= lastSpace;
        }

        var spare = line.Right - line.Left - used - Block.BlockLayout.FloatInlineFootprint(box, line.VerticalLines);
        var mustDefer = line.PendingFloats.Count > 0 || (used > 0.0001 && spare < -0.01);
        if (!mustDefer && used > 0.0001 && inUnbrokenText && !WhiteSpaceMode.Resolve(box.Parent?.Style ?? line.ContainerStyle).Wrap)
        {
            mustDefer = FollowingUnbrokenAdvance(runs, nextRun, line.ContainerStyle, spare, lastSpace) > spare + WrapTolerance;
        }

        if (mustDefer)
        {
            line.PendingFloats.Add((box, fragments.Count));
            return;
        }

        var oldLeft = line.Left;
        Block.BlockLayout.PlaceFloat(box, line.Floats, line.Width, cursorY);
        line.FitEdges(cursorY, line.UsedHeight(currentLineHeight));
        line.ShiftContent(cursorY, line.Left - oldLeft, ref cursorX);
    }

    private static bool HasFollowingInlineContent(List<InlineRun> runs, int start, ComputedStyle? style)
    {
        // The starting run opens the positioned subtree. Only later in-flow siblings count.
        var depth = 1;
        for (var i = start + 1; i < runs.Count; i++)
        {
            if (runs[i] is OutOfFlowRun positioned)
            {
                if (positioned.Begin)
                {
                    depth++;
                }
                else if (depth > 0)
                {
                    depth--;
                }
            }
            else if (depth == 0)
            {
                switch (runs[i])
                {
                    case LineBreakRun:
                        return false;
                    case AtomicRun or ImageRun:
                    case TextRun text when HasLineContent(text, style):
                        return true;
                }
            }
        }

        return false;
    }

    private static readonly SearchValues<char> BidiFormatting = SearchValues.Create("\u061c\u200e\u200f\u202a\u202b\u202c\u202d\u202e\u2066\u2067\u2068\u2069");

    // CSS Text 3 §4.1.1 collapses spaces before layout. Padding, margins
    // and bidi controls cannot separate them. A replaced or atomic box can.
    private static bool HasCollapsingSpace(List<(TextBox Owner, int Index)> fragments, double y, int boundary)
    {
        for (var i = fragments.Count - 1; i >= boundary; i--)
        {
            var (owner, index) = fragments[i];
            var fragment = owner.Fragments[index];
            if (fragment.Y != y)
            {
                break;
            }
            if (!fragment.Text.AsSpan().ContainsAnyExcept(BidiFormatting))
            {
                continue;
            }
            return IsWhitespaceText(fragment.Text) && WhiteSpaceMode.Resolve(owner.Style).CollapseSpaces;
        }
        return false;
    }

    private static double? CollapsedSpaceWidthBefore(List<(TextBox Owner, int Index)> fragments, double x, double y)
    {
        for (var i = fragments.Count - 1; i >= 0; i--)
        {
            var (owner, index) = fragments[i];
            var last = owner.Fragments[index];
            if (last.Y != y || Math.Abs(last.X + last.Width - x) >= 0.01)
            {
                return null;
            }
            if (last.Text.Length != 0 || last.Width != 0)
            {
                return IsWhitespaceText(last.Text) && WhiteSpaceMode.Resolve(owner.Style).CollapseSpaces ? last.Width : null;
            }
        }
        return null;
    }

    private double FollowingUnbrokenAdvance(List<InlineRun> runs, int first, ComputedStyle? containerStyle, double spare, double space)
    {
        var width = 0d;
        for (var i = first; i < runs.Count; i++)
        {
            if (runs[i] is FloatRun || (runs[i] is InlineBoxEdgeRun { Box: var edge } && !IsWordBreakOpportunity(edge)))
            {
                continue;
            }

            if (runs[i] is not TextRun run)
            {
                break;
            }

            var style = run.Style ?? containerStyle;
            var ws = WhiteSpaceMode.Resolve(style);
            if (ws.Wrap)
            {
                break;
            }

            var fontSize = ResolveFontSize(style);
            var spec = ResolveFontSpec(style);
            var segments = SegmentTokens(run, style, ws, ResolveSpacing(style, PropertyId.LetterSpacing, fontSize),
                fontSize, spec, LineBreakRules.CharacterWrappingFor(style), containerStyle);
            if (segments.Length == 0)
            {
                continue;
            }

            var wordSpacing = ResolveSpacing(style, PropertyId.WordSpacing, fontSize);
            foreach (var token in segments[0])
            {
                if (token.IsSpace)
                {
                    var advance = token.Advance + (token.IsTab ? 0 : wordSpacing * token.SpaceCount);
                    space = ws.CollapseSpaces ? (space > 0 ? space : advance) : space + advance;
                }
                else
                {
                    width += space + token.Advance;
                    if (width > spare + WrapTolerance)
                    {
                        return width;
                    }

                    space = 0;
                }
            }

            if (segments.Length > 1)
            {
                break;
            }
        }

        return width;
    }

    /// <summary>What an inline-level box's <c>vertical-align</c> aligns it to.</summary>
    private enum LineAnchor
    {
        /// <summary>A position relative to the root inline box's baseline.</summary>
        Baseline,

        /// <summary><c>top</c>: the line box's top.</summary>
        Top,

        /// <summary><c>bottom</c>: the line box's bottom.</summary>
        Bottom,
    }

    /// <summary>An atomic or replaced inline on line <paramref name="Line"/>.
    /// <paramref name="Height"/> is its margin-box height. For
    /// <see cref="LineAnchor.Baseline"/>, <paramref name="Offset"/> is its
    /// margin-box top less the root inline box's baseline. Its frame's Y is
    /// its margin-box top plus <paramref name="MarginTop"/>.</summary>
    private readonly record struct AlignedItem(Box.Box Box, int Line, double Height, LineAnchor Anchor, double Offset, double MarginTop);

    /// <summary>Closes the current line and starts the next one.</summary>
    private void BreakLine(ref double cursorY, ref double currentLineHeight, double nextLineHeight, bool forced = false,
        int floatsBefore = int.MaxValue, bool hyphenated = false)
    {
        var line = _lineStates.Peek();
        line.ConsecutiveHyphens = hyphenated ? line.ConsecutiveHyphens + 1 : 0;
        var growth = line.UsedHeight(currentLineHeight) - currentLineHeight;
        line.Lines.Add(new LineSpan(cursorY, currentLineHeight, line.Left, line.Right, growth, forced));
        if (forced)
        {
            line.BalanceGroup++;
        }
        cursorY += currentLineHeight + growth;
        currentLineHeight = nextLineHeight;
        line.PlacePendingFloats(cursorY, floatsBefore);
        line.StartLine(first: false, forced);
        line.FitEdges(cursorY, nextLineHeight);
    }

    /// <summary>The index of the line that holds content at <paramref name="y"/>.</summary>
    private static int LineAt(IReadOnlyList<LineSpan> lines, double y)
    {
        int low = 0, high = lines.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (lines[mid].Top <= y + 0.0001)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    /// <summary>
    /// CSS 2.1 §10.8 / css-inline-3 §4: places each atomic and replaced inline
    /// by its <c>vertical-align</c>, grows each line box to hold them, moves the
    /// line's text down by the space added above it and moves later lines down.
    /// Updates <paramref name="lines"/> to the final line boxes and returns the
    /// total growth. The first line can have a different strut.
    /// </summary>
    private static double AlignLinesVertically(
        List<LineSpan> lines,
        List<AlignedItem> items,
        List<InlineText> texts,
        List<(TextBox Owner, int Index)> fragments,
        List<Box.Box> staticBoxes,
        LineStrut normal,
        LineStrut firstStrut,
        List<double>? lineBaselines,
        bool quirks = false)
    {
        lineBaselines?.Clear();
        if (items.Count == 0 && texts.Count == 0)
        {
            if (lineBaselines is not null)
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    lineBaselines.Add(lines[i].Top + (i == 0 ? firstStrut.Baseline : normal.Baseline));
                }
            }

            return 0;
        }

        var oldLines = lines.ToArray();
        var shifts = new double[lines.Count];

        // A line with text off the strut's baseline or bounds spans the strut
        // and the layout bounds of each inline box on it, not the tallest
        // line-height met while it filled.
        var textExtents = texts.Count == 0 ? null : new LineVerticalExtent?[lines.Count];
        foreach (var text in texts)
        {
            for (var f = text.Start; f < text.End; f++)
            {
                var fragment = text.Owner.Fragments[f];
                if (fragment.Shaped is null && fragment.Width == 0 && WhiteSpaceMode.IsTrimmableSpace(fragment.Text))
                {
                    continue;
                }
                var i = LineAt(oldLines, fragment.Y);
                var (strutHeight, baseline) = i == 0 ? firstStrut : normal;
                var extent = textExtents![i] ?? new LineVerticalExtent(strutHeight);
                extent.Include(LineAnchor.Baseline, text.Top, text.Height, baseline);
                textExtents[i] = extent;
            }
        }
        double growth = 0;
        var next = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var old = oldLines[i];
            var baseline = i == 0 ? firstStrut.Baseline : normal.Baseline;
            var top = old.Top + growth;
            var first = next;
            while (next < items.Count && items[next].Line == i)
            {
                next++;
            }

            var textExtent = textExtents?[i];
            if (first == next && textExtent is null)
            {
                lines[i] = old with { Top = top };
                lineBaselines?.Add(top + baseline);
                continue;
            }

            // The root inline box and the text span [0, old.Height] with the
            // baseline at `baseline`; baseline-relative items extend that span.
            // Quirks mode sizes a line of only replaced/atomic content by
            // those boxes alone, without the root strut's descent.
            var extent = textExtent ?? (quirks && texts.Count == 0
                ? LineVerticalExtent.WithoutStrut()
                : new LineVerticalExtent(old.Height));
            for (var j = first; j < next; j++)
            {
                extent.Include(items[j], baseline);
            }

            var (height, shift) = extent.Resolve();
            for (var j = first; j < next; j++)
            {
                var item = items[j];
                var itemTop = item.Anchor switch
                {
                    LineAnchor.Top => 0,
                    LineAnchor.Bottom => height - item.Height,
                    _ => shift + baseline + item.Offset,
                };
                item.Box.Frame = item.Box.Frame with { Y = top + itemTop + item.MarginTop };
            }

            shifts[i] = shift;
            lines[i] = old with { Top = top, Height = height };
            lineBaselines?.Add(top + shift + baseline);
            growth += height - old.Height - old.ReservedGrowth;
        }

        // Paint draws a text fragment from its top, so the text moves down
        // with its baseline rather than keeping the line top. Where text
        // aligns, fragments keep the line top and span the line so that the
        // fragments of a line still share one Y.
        foreach (var (owner, index) in fragments)
        {
            var fragment = owner.Fragments[index];
            var i = LineAt(oldLines, fragment.Y);
            var y = fragment.Y - oldLines[i].Top + lines[i].Top;
            owner.Fragments[index] = textExtents?[i] is null
                ? fragment with { Y = y + shifts[i] }
                : fragment with { Y = y, Height = lines[i].Top + lines[i].Height - y, Baseline = fragment.Baseline + shifts[i] };
        }

        foreach (var text in texts)
        {
            for (var f = text.Start; f < text.End; f++)
            {
                var fragment = text.Owner.Fragments[f];
                var i = LineAt(lines, fragment.Y);
                var lineBaseline = lines[i].Top + shifts[i] + (i == 0 ? firstStrut.Baseline : normal.Baseline);
                text.Owner.Fragments[f] = fragment with { Baseline = lineBaseline + text.BaselineShift - fragment.Y };
            }
        }

        foreach (var box in staticBoxes)
        {
            var i = LineAt(oldLines, box.StaticY);
            box.StaticY += lines[i].Top - oldLines[i].Top;
        }

        return growth;
    }

    private struct LineVerticalExtent(double height)
    {
        private double _minTop = 0;
        private double _maxBottom = height;
        private double _topAligned = 0;
        private double _bottomAligned = 0;

        public static LineVerticalExtent WithoutStrut()
        {
            var extent = new LineVerticalExtent(0);
            extent._minTop = double.PositiveInfinity;
            extent._maxBottom = double.NegativeInfinity;
            return extent;
        }

        public void IncludeStrut(double height) => _maxBottom = Math.Max(_maxBottom, height);

        public void Include(AlignedItem item, double baseline) => Include(item.Anchor, item.Offset, item.Height, baseline);

        public void Include(LineAnchor anchor, double offset, double height, double baseline)
        {
            switch (anchor)
            {
                case LineAnchor.Top:
                    _topAligned = Math.Max(_topAligned, height);
                    break;
                case LineAnchor.Bottom:
                    _bottomAligned = Math.Max(_bottomAligned, height);
                    break;
                default:
                    _minTop = Math.Min(_minTop, baseline + offset);
                    _maxBottom = Math.Max(_maxBottom, baseline + offset + height);
                    break;
            }
        }

        public readonly (double Height, double Shift) Resolve()
        {
            if (!double.IsFinite(_minTop) || !double.IsFinite(_maxBottom))
            {
                return (Math.Max(_topAligned, _bottomAligned), 0);
            }

            // Bottom alignment can extend the line upward and top alignment
            // can extend it downward.
            var span = _maxBottom - _minTop;
            var raise = Math.Max(0, _bottomAligned - span);
            return (Math.Max(span + raise, _topAligned), raise - _minTop);
        }
    }

    private AlignedItem AlignReplaced(ImageBox image, LineState line)
    {
        var margin = image.Margin;
        var height = image.Frame.Height + (line.VerticalLines ? margin.Horizontal : margin.Vertical);
        return Align(image, line.ContainerStyle, line.Lines.Count, height, line.ReplacedAscent(height),
            BlockStartMargin(margin, line.Floats.Axes));
    }

    private static double BlockStartMargin(Edges margin, Block.FloatShapeAxes axes)
        => axes.Vertical ? axes.BlockReversed ? margin.Right : margin.Left : margin.Top;

    private AlignedItem AlignAtomic(InlineBox box, LineState current)
    {
        var containerStyle = current.ContainerStyle;
        var line = current.Lines.Count;
        if (current.VerticalLines)
        {
            var height = box.Frame.Height + box.Margin.Horizontal;
            return Align(box, containerStyle, line, height, current.ReplacedAscent(height), BlockStartMargin(box.Margin, current.Floats.Axes));
        }

        var marginHeight = box.Frame.Height + box.Margin.Vertical;

        // CSS 2.1 §10.8.1: an inline-block's baseline is that of its last line
        // box, or its bottom margin edge when it has none or its overflow is
        // not visible. A layout-contained box has no baseline (css-contain-2
        // §3.3).
        var ascent = marginHeight;
        var contentTop = box.Border.Top + box.Padding.Top;
        if (HasControlTextLine(box))
        {
            var contentHeight = box.Frame.Height - box.Border.Vertical - box.Padding.Vertical;
            return Align(box, containerStyle, line, marginHeight, box.Margin.Top + contentTop + ControlTextLine(box, contentHeight).Baseline, box.Margin.Top);
        }

        // An orthogonal inline-block has no parallel line box.
        if (box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: not "horizontal-tb" })
        {
            return Align(box, containerStyle, line, marginHeight, marginHeight, box.Margin.Top);
        }

        var textarea = IsTextarea(box.Element);
        if (box.Style?.Get(PropertyId.BaselineSource) is CssKeyword { Name: "first" or "last" } source
            && (!textarea || source.Name == "first")
            && !Block.IntrinsicSizes.HasLayoutContainment(box)
            && box.TextBaseline(source.Name == "last", horizontalAxis: false) is { } selected)
        {
            // CSS Align 3 §9.1 clamps a scroll container's baseline to its border.
            if (textarea || box.Style.Get(PropertyId.OverflowY) is CssKeyword { Name: not ("visible" or "clip") })
            {
                selected = Math.Clamp(selected, 0, box.Frame.Height);
            }
            return Align(box, containerStyle, line, marginHeight, box.Margin.Top + selected, box.Margin.Top);
        }

        if (textarea)
        {
            return Align(box, containerStyle, line, marginHeight, marginHeight, box.Margin.Top);
        }

        // Chrome puts a checkbox's or radio's border-box bottom on the
        // baseline, so its bottom margin hangs below it.
        if (box.Element is { Namespace: Element.HtmlNamespace, LocalName: "input" } input
            && input.GetAttribute("type")?.Trim() is { } type
            && (type.Equals("checkbox", StringComparison.OrdinalIgnoreCase) || type.Equals("radio", StringComparison.OrdinalIgnoreCase)))
        {
            return Align(box, containerStyle, line, marginHeight, box.Margin.Top + box.Frame.Height, box.Margin.Top);
        }

        var flexOrGrid = Block.BlockLayout.IsFlexContainer(box.Style) || Block.BlockLayout.IsGridContainer(box.Style);
        if (!Block.IntrinsicSizes.HasLayoutContainment(box) && flexOrGrid)
        {
            // css-flexbox-1 §8.5, css-grid-2 §11.8: the first item's first
            // baseline, or its bottom border edge when it has none.
            foreach (var item in box.Children)
            {
                if (item is TextBox || Block.BlockLayout.IsOutOfFlow(item.Style))
                {
                    continue;
                }

                var itemTop = contentTop + item.Frame.Y;
                ascent = box.Margin.Top + (TryFindBaseline(item, itemTop + item.Border.Top + item.Padding.Top, last: false, out var itemBaseline)
                    ? itemBaseline
                    : itemTop + item.Frame.Height);
                break;
            }
        }
        else if (!Block.IntrinsicSizes.HasLayoutContainment(box)
            && !ClipsOverflow(box.Style)
            && TryFindBaseline(box, contentTop, last: true, out var baseline))
        {
            ascent = box.Margin.Top + baseline;
        }

        return Align(box, containerStyle, line, marginHeight, ascent, box.Margin.Top);
    }

    /// <summary>
    /// Resolves <c>vertical-align</c> (CSS 2.1 §10.8.1, css-inline-3 §4) for a
    /// box whose margin box is <paramref name="height"/> tall with its baseline
    /// <paramref name="ascent"/> below its top. Keywords that refer to the
    /// parent's font use the parent inline box's style.
    /// </summary>
    private AlignedItem Align(Box.Box box, ComputedStyle? containerStyle, int line, double height, double ascent, double marginTop)
    {
        var parentStyle = box.Parent is InlineBox { Style: { } inlineStyle } ? inlineStyle : containerStyle;
        var parentSize = ResolveFontSize(parentStyle);
        var parentSpec = ResolveFontSpec(parentStyle);
        var value = box.Style?.Get(PropertyId.VerticalAlign);
        double raise = value switch
        {
            CssLength length => ToPxRelative(length, ResolveFontSize(box.Style)),
            CssPercentage pct => pct.Value / 100d * ResolveLineHeight(box.Style, ResolveFontSize(box.Style), ResolveFontSpec(box.Style)),
            CssKeyword { Name: "super" } => parentSize / 3 + 1,
            CssKeyword { Name: "sub" } => -(parentSize / 5 + 1),
            _ => 0,
        };

        var parentAscent = _measurer.Baseline(parentSize, parentSpec);
        return (value as CssKeyword)?.Name switch
        {
            "top" => new AlignedItem(box, line, height, LineAnchor.Top, 0, marginTop),
            "bottom" => new AlignedItem(box, line, height, LineAnchor.Bottom, 0, marginTop),
            "text-top" => new AlignedItem(box, line, height, LineAnchor.Baseline, -parentAscent, marginTop),
            "text-bottom" => new AlignedItem(box, line, height, LineAnchor.Baseline,
                _measurer.NormalLineHeight(parentSize, parentSpec) - parentAscent - height, marginTop),
            // The midpoint sits half the parent's x-height above the baseline.
            "middle" => new AlignedItem(box, line, height, LineAnchor.Baseline, -_measurer.XHeight(parentSize, parentSpec) / 2 - height / 2, marginTop),
            _ => new AlignedItem(box, line, height, LineAnchor.Baseline, -ascent - raise, marginTop),
        };
    }

    /// <summary>
    /// The baseline of the first or last in-flow text fragment under
    /// <paramref name="box"/>, measured from the top of the box whose content
    /// starts <paramref name="contentTop"/> below it.
    /// </summary>
    private static bool TryFindBaseline(Box.Box box, double contentTop, bool last, out double baseline)
    {
        if (box is InlineBox { EmptyAnchor.Fragments: { Count: > 0 } anchors } && RubyRole(box) == "ruby")
        {
            var anchor = last ? anchors[^1] : anchors[0];
            baseline = contentTop + anchor.Y + anchor.Baseline;
            return true;
        }

        for (var n = 0; n < box.Children.Count; n++)
        {
            var child = box.Children[last ? box.Children.Count - 1 - n : n];
            if (child is TextBox tb)
            {
                if (tb.Fragments.Count > 0)
                {
                    var fragment = tb.Fragments[last ? tb.Fragments.Count - 1 : 0];
                    baseline = contentTop + child.Frame.Y + fragment.Y + fragment.Baseline;
                    return true;
                }

                continue;
            }

            if (Block.BlockLayout.IsOutOfFlow(child.Style) || child is MarkerBox { Position: MarkerPosition.Outside })
            {
                continue;
            }

            // Fragments under a non-atomic inline box share its formatting
            // context's coordinates.
            var childTop = child is InlineBox inline && InlineBoxFragments.IsFlowDisplay(inline)
                ? contentTop
                : contentTop + child.Frame.Y + child.Border.Top + child.Padding.Top;
            if (TryFindBaseline(child, childTop, last, out baseline))
            {
                return true;
            }
        }

        baseline = 0;
        return false;
    }

    // Chrome's marker geometry (LayoutNG list_marker.cc): the padding between
    // an outside marker and the content edge, and a symbol's size from the
    // marker font's rounded ascent.
    private const double MarkerPadding = 7;

    private (double Ascent, double Offset, double Bullet) SymbolMetrics(double fontSize, FontSpec spec)
    {
        var ascent = Math.Round(_measurer.Baseline(fontSize, spec), MidpointRounding.AwayFromZero);
        var offset = Math.Floor(ascent * 2 / 3);
        return (ascent, offset, Math.Floor((offset + 1) / 2));
    }

    /// <summary>
    /// The content size and margins of an inside shape or image marker, an
    /// atomic inline whose bottom margin edge sits on the baseline. A
    /// symbol's box starts 1px before the line, draws 1px in and is followed
    /// by a 1em gap; an image is followed by the marker padding.
    /// </summary>
    private (double Width, double Height, Edges Margin) InsideMarkerGeometry(MarkerBox marker)
    {
        var fontSize = ResolveFontSize(marker.Style);
        var spec = ResolveFontSpec(marker.Style);
        // Image symbols share a marker with its text. Only list-style-image gets a separate gap.
        var gap = marker.Parent is MarkerBox ? Edges.Zero : new Edges(0, MarkerPadding, 0, 0);
        switch (marker.Content)
        {
            case MarkerContent.Symbol:
                {
                    var (ascent, offset, bullet) = SymbolMetrics(fontSize, spec);
                    var below = ascent - Math.Floor(3 * (ascent - offset) / 2) - bullet;
                    return (bullet, bullet, new Edges(0, 1 + fontSize, below, 0));
                }

            case MarkerContent.Image image:
                return (image.Width, image.Height, gap);
            case MarkerContent.Generated generated:
                return (generated.Width, generated.Height, gap);
            case MarkerContent.Gradient gradient:
                return (gradient.Size, gradient.Size, gap);
            default:
                return (0, 0, Edges.Zero);
        }
    }

    /// <summary>
    /// Places outside <paramref name="marker"/> before the content edge of
    /// <paramref name="item"/> on the baseline of its first line. The marker's
    /// parent box has its content box at (<paramref name="parentX"/>,
    /// <paramref name="parentY"/>) in the item's content box. Returns the
    /// content height the marker needs when the item has no line of its
    /// own, else 0.
    /// </summary>
    internal double PlaceOutsideMarker(Box.Box item, MarkerBox marker, double parentX, double parentY, double contentWidth)
    {
        var fontSize = ResolveFontSize(marker.Style);
        var spec = ResolveFontSpec(marker.Style);
        var ascent = _measurer.Baseline(fontSize, spec);
        var hasLine = TryFindBaseline(item, 0, last: false, out var baseline);
        double minHeight = 0;
        if (!hasLine)
        {
            var lineHeight = ResolveLineHeight(marker.Style, fontSize, spec);
            baseline = _measurer.Baseline(fontSize, spec, lineHeight);
            minHeight = lineHeight;
        }

        Rect frame;
        switch (marker.Content)
        {
            case MarkerContent.Symbol:
                {
                    var (roundedAscent, offset, bullet) = SymbolMetrics(fontSize, spec);
                    var top = baseline - roundedAscent + Math.Floor(3 * (roundedAscent - offset) / 2);
                    frame = new Rect(-(offset + MarkerPadding), top, bullet, bullet);
                    break;
                }

            case MarkerContent.Text text:
                {
                    var shaped = _measurer.Shape(text.Value, fontSize, spec);
                    var width = _measurer.MeasureWidth(text.Value, fontSize, spec);
                    var height = _measurer.NormalLineHeight(fontSize, spec);
                    var label = marker.Label!;
                    label.Fragments.Clear();
                    label.Fragments.Add(new TextFragment(text.Value, 0, 0, width, height, ascent, shaped));
                    frame = new Rect(-width, baseline - ascent, width, height);
                    break;
                }

            case MarkerContent.Sequence:
                {
                    var height = _measurer.NormalLineHeight(fontSize, spec);
                    var above = ascent;
                    foreach (var child in marker.Children)
                    {
                        if (child is MarkerBox imagePart)
                        {
                            above = Math.Max(above, InsideMarkerGeometry(imagePart).Height);
                        }
                    }
                    var width = 0d;
                    foreach (var child in marker.Children)
                    {
                        if (child is TextBox label)
                        {
                            var shaped = _measurer.Shape(label.Text, fontSize, spec);
                            var advance = _measurer.MeasureWidth(label.Text, fontSize, spec);
                            label.Fragments.Clear();
                            label.Fragments.Add(new TextFragment(label.Text, width, above - ascent, advance, height, ascent, shaped));
                            width += advance;
                        }
                        else if (child is MarkerBox imagePart)
                        {
                            var (w, h, _) = InsideMarkerGeometry(imagePart);
                            imagePart.Frame = new Rect(width, above - h, w, h);
                            width += w;
                        }
                    }
                    frame = new Rect(-width, baseline - above, width, above + height - ascent);
                    break;
                }

            case MarkerContent.Image image:
                frame = new Rect(-(image.Width + MarkerPadding), baseline - image.Height, image.Width, image.Height);
                break;
            case MarkerContent.Generated generated:
                frame = new Rect(-(generated.Width + MarkerPadding), baseline - generated.Height, generated.Width, generated.Height);
                break;
            case MarkerContent.Gradient gradient:
                frame = new Rect(-(gradient.Size + MarkerPadding), baseline - gradient.Size, gradient.Size, gradient.Size);
                break;
            default:
                frame = default;
                break;
        }

        // CSS Lists 3 §3.5 fixes the marker to the principal box's border.
        // Child frames use the content origin, including an anonymous holder.
        var x = item.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }
            ? contentWidth + item.Padding.Right + item.Border.Right - frame.Right
            : frame.X - item.Padding.Left - item.Border.Left;
        marker.Margin = Edges.Zero;
        marker.Padding = Edges.Zero;
        marker.Border = Edges.Zero;
        marker.Frame = frame with { X = x - parentX, Y = frame.Y - parentY };
        return minHeight;
    }

    private static bool ClipsOverflow(ComputedStyle? style)
        => style?.Get(PropertyId.OverflowX) is CssKeyword { Name: not ("visible" or "clip") }
            || style?.Get(PropertyId.OverflowY) is CssKeyword { Name: not ("visible" or "clip") };

    // ---- text-overflow, block-ellipsis and line-clamp -----------------------

    private const string EllipsisText = "\u2026";

    /// <summary>
    /// Post-finalization line surgery (CSS UI 4 §7 / CSS Overflow 4 §4.2, §5).
    /// Two behaviours share the machinery:
    /// <list type="bullet">
    ///   <item><c>text-overflow: ellipsis</c> on a block whose
    ///   <c>overflow-x</c> is not <c>visible</c> and whose white-space
    ///   prevents wrapping: every line whose inline content overflows the
    ///   content box is truncated at the content edge and a single U+2026
    ///   glyph that fits inside the box is appended.</item>
    ///   <item><c>line-clamp</c> / <c>-webkit-line-clamp</c>: the line budget
    ///   comes from the enclosing line-clamp container's context (or the
    ///   block's own value when the inline formatting context is laid out
    ///   directly). Lines after the clamp point are dropped and the block
    ///   overflow ellipsis is placed on the clamped line.</item>
    /// </list>
    /// Cold path: the common case exits on two style reads. Bidi/RTL ellipsis
    /// placement is out of scope — lines are truncated at their right edge.
    /// </summary>
    private double ApplyEllipsisAndClamp(
        ComputedStyle blockStyle,
        LineClampSpec? clampSpec,
        LineClampContext? clampContext,
        Box.Box owner,
        double availableWidth,
        double contentHeight,
        List<LineSpan> lines,
        List<(TextBox Owner, int Index)> fragments,
        List<ImageBox> placedImages,
        List<InlineBox> placedAtomics,
        bool measure,
        bool displaceOverlongWord,
        out bool clamped)
    {
        clamped = false;
        var spec = clampContext?.Spec ?? clampSpec;
        var limit = clampContext?.Remaining ?? clampSpec?.Lines;
        var hasClamp = spec is not null && limit is > 0;
        var ellipsisActive = !hasClamp && ResolveEllipsisActive(blockStyle);
        if (!hasClamp && !ellipsisActive)
        {
            return contentHeight;
        }

        // Distinct text tops, one per line, ascending. Every fragment on a
        // line carries the same Y, so exact-equality grouping is sound.
        var lineTops = new List<double>();
        foreach (var (fragmentOwner, index) in fragments)
        {
            var fragment = fragmentOwner.Fragments[index];
            // Zero-width anchors preserve client rects but do not create lines.
            if (hasClamp && fragment.Text.Length == 0 && fragment.Width == 0)
            {
                continue;
            }
            var y = fragment.Y;
            if (!lineTops.Contains(y))
            {
                lineTops.Add(y);
            }
        }
        lineTops.Sort();

        var dropped = new HashSet<(TextBox Owner, int Index)>();
        var clampCut = double.PositiveInfinity;
        var forcedLineTop = double.NaN;

        if (hasClamp && spec is not null && limit is { } maxLines)
        {
            if (lineTops.Count > maxLines)
            {
                clamped = true;
                // Lines stack contiguously, so the top of line N+1's box is
                // the bottom of line N — the clamped content height. Its text
                // may sit lower than the box top.
                clampCut = lines[LineAt(lines, lineTops[maxLines])].Top;
                forcedLineTop = lineTops[maxLines - 1];
                if (clampContext is not null)
                {
                    clampContext.Remaining = 0;
                    clampContext.Exhausted = true;
                }

                foreach (var fragRef in fragments)
                {
                    if (fragRef.Owner.Fragments[fragRef.Index].Y >= clampCut)
                    {
                        dropped.Add(fragRef);
                    }
                }
                // Replaced / atomic inline boxes on clamped-away lines: zero
                // the frame so paint and overflow geometry exclude them.
                foreach (var image in placedImages)
                {
                    if (image.Frame.Y >= clampCut - 0.0001)
                    {
                        image.Frame = new Rect(image.Frame.X, clampCut, 0, 0);
                    }
                }
                foreach (var atomic in placedAtomics)
                {
                    if (atomic.Frame.Y >= clampCut - 0.0001)
                    {
                        atomic.Frame = new Rect(atomic.Frame.X, clampCut, 0, 0);
                    }
                }
                contentHeight = clampCut;
            }
            else if (lineTops.Count == maxLines)
            {
                if (clampContext is not null)
                {
                    clampContext.Remaining = 0;
                    // A clamp point after the last line of an inline
                    // formatting context exists only when more in-flow content
                    // follows in the line-clamp container's formatting context.
                    if (HasFollowingInFlowContent(owner, clampContext.Container))
                    {
                        clamped = true;
                        forcedLineTop = lineTops[maxLines - 1];
                        clampContext.Exhausted = true;
                    }
                }
            }
            else if (clampContext is not null)
            {
                clampContext.Remaining = maxLines - lineTops.Count;
            }
        }

        // Ellipsizing must never affect intrinsic sizing (CSS UI 4 §7.1.1):
        // a min-content probe at width 0 would otherwise drop every fragment
        // and report the ellipsis advance as the text's minimum width. The
        // clamp's height capping above IS real content height, so measure
        // passes keep it; only the fragment surgery is paint-affecting.
        if (measure)
        {
            return contentHeight;
        }

        const double overflowTolerance = 0.05;
        var ellipsisText = spec?.EllipsisText ?? EllipsisText;
        for (var i = 0; i < lineTops.Count; i++)
        {
            var top = lineTops[i];
            if (top >= clampCut)
            {
                continue; // line dropped by the clamp
            }

            var force = top.Equals(forcedLineTop); // the clamp's last visible line
            if (force)
            {
                if (spec is null || spec.RendersEllipsis)
                {
                    EllipsizeLine(blockStyle, top, availableWidth, fragments, dropped,
                        force && displaceOverlongWord, ellipsisText, spec is not null);
                }
                continue;
            }
            if (!ellipsisActive)
            {
                continue;
            }
            // Ellipsize only lines that actually overflow the content box.
            double rightmost = 0;
            foreach (var (fragmentOwner, index) in fragments)
            {
                if (dropped.Contains((fragmentOwner, index)))
                {
                    continue;
                }

                var frag = fragmentOwner.Fragments[index];
                if (frag.Y != top)
                {
                    continue;
                }

                rightmost = Math.Max(rightmost, frag.X + frag.Width);
            }
            if (rightmost <= availableWidth + overflowTolerance)
            {
                continue;
            }

            EllipsizeLine(blockStyle, top, availableWidth, fragments, dropped, false, EllipsisText, false);
        }

        RemoveDroppedFragments(fragments, dropped);
        return contentHeight;
    }

    /// <summary>
    /// Truncate one finished line so its content plus a single U+2026 glyph
    /// fits inside the content box, then append that glyph as a regular
    /// fragment (so paint draws it like any other text). The ellipsis is
    /// measured with the block's own font per CSS UI 4 §7.1.1; it is attached
    /// to the truncated run's TextBox so it paints with that run's color.
    /// </summary>
    private void EllipsizeLine(
        ComputedStyle blockStyle,
        double lineTop,
        double availableWidth,
        List<(TextBox Owner, int Index)> fragments,
        HashSet<(TextBox Owner, int Index)> dropped,
        bool displaceOverlongWord,
        string ellipsisText,
        bool blockEllipsis)
    {
        // The line's surviving fragments in X order. The master list is
        // append-ordered (X-ascending within a line); sort defensively.
        var line = new List<(TextBox Owner, int Index)>();
        foreach (var fragRef in fragments)
        {
            if (dropped.Contains(fragRef))
            {
                continue;
            }

            if (fragRef.Owner.Fragments[fragRef.Index].Y.Equals(lineTop))
            {
                line.Add(fragRef);
            }
        }
        if (line.Count == 0)
        {
            return;
        }

        line.Sort(static (a, b) =>
            a.Owner.Fragments[a.Index].X.CompareTo(b.Owner.Fragments[b.Index].X));

        var blockFontSize = ResolveFontSize(blockStyle);
        var blockSpec = ResolveFontSpec(blockStyle);
        var ellipsisShaped = _measurer.Shape(ellipsisText, blockFontSize, blockSpec);
        var ellipsisWidth = ellipsisShaped.Advance;

        // Content must end by `limit` so the ellipsis itself stays inside the
        // box. If the box is narrower than the glyph the ellipsis is placed at
        // the line origin and overflow clipping crops it (CSS UI 4 §7.1.1).
        var limit = Math.Max(0, availableWidth - ellipsisWidth);
        const double tolerance = 0.05;

        double end = 0;
        var endSet = false;
        var attachAt = -1; // index in `line` of the last kept fragment

        for (var i = 0; i < line.Count; i++)
        {
            var (owner, index) = line[i];
            var frag = owner.Fragments[index];
            if (frag.X + frag.Width <= limit + tolerance)
            {
                end = frag.X + frag.Width;
                endSet = true;
                attachAt = i;
                continue;
            }

            if (blockEllipsis && attachAt >= 0)
            {
                // CSS Overflow 4 §4.2: displace content back to the last soft
                // wrap opportunity that fits the whole block overflow ellipsis.
                // Fragments are tokens (words and spaces), so dropping the
                // boundary token leaves that opportunity before the ellipsis.
                for (var j = i; j < line.Count; j++)
                {
                    dropped.Add(line[j]);
                }

                break;
            }

            // Boundary fragment: keep the longest prefix whose advance fits
            // between the fragment start and the limit; drop the remainder and
            // every later fragment on the line.
            var room = limit - frag.X;
            var keptChars = 0;
            // A word that already overflowed its unclamped line is kept
            // together when identifying the prefix that will be balanced.
            if (room > tolerance && (!displaceOverlongWord || frag.Width <= availableWidth + tolerance))
            {
                var runStyle = owner.Style ?? blockStyle;
                var runFontSize = ResolveFontSize(runStyle);
                var runSpec = ResolveFontSpec(runStyle);
                double acc = 0;
                while (keptChars < frag.Text.Length)
                {
                    var w = _measurer.MeasureWidth(frag.Text[keptChars].ToString(), runFontSize, runSpec);
                    if (acc + w > room + tolerance)
                    {
                        break;
                    }

                    acc += w;
                    keptChars++;
                }
                if (keptChars > 0)
                {
                    var slice = frag.Text[..keptChars];
                    var shaped = _measurer.Shape(slice, runFontSize, runSpec);
                    // Re-shaping the slice can come out a hair wider than the
                    // per-char sum (kerning); back off until it fits.
                    while (keptChars > 1 && shaped.Advance > room + tolerance)
                    {
                        keptChars--;
                        slice = frag.Text[..keptChars];
                        shaped = _measurer.Shape(slice, runFontSize, runSpec);
                    }
                    owner.Fragments[index] = frag with { Text = slice, Width = shaped.Advance, Shaped = shaped };
                    end = frag.X + shaped.Advance;
                    endSet = true;
                    attachAt = i;
                }
            }
            if (keptChars == 0)
            {
                dropped.Add(line[i]);
            }

            for (var j = i + 1; j < line.Count; j++)
            {
                dropped.Add(line[j]);
            }

            break;
        }

        // Trim kept trailing whitespace so the ellipsis hugs the text.
        while (attachAt >= 0)
        {
            var (owner, index) = line[attachAt];
            if (!IsWhitespaceText(owner.Fragments[index].Text))
            {
                break;
            }

            dropped.Add(line[attachAt]);
            attachAt--;
            while (attachAt >= 0 && dropped.Contains(line[attachAt]))
            {
                attachAt--;
            }

            if (attachAt >= 0)
            {
                var prev = line[attachAt].Owner.Fragments[line[attachAt].Index];
                end = prev.X + prev.Width;
            }
            else
            {
                endSet = false;
            }
        }

        // Append the U+2026 fragment after the kept content (or at the line
        // origin when nothing survived).
        var anchor = attachAt >= 0 ? line[attachAt] : line[0];
        var anchorFrag = anchor.Owner.Fragments[anchor.Index];
        var x = endSet ? end : anchorFrag.X;
        AddFragment(anchor.Owner, fragments, new TextFragment(
            ellipsisText, x, lineTop, ellipsisWidth, anchorFrag.Height, anchorFrag.Baseline, ellipsisShaped) { GeneratedEllipsis = true });
    }

    /// <summary>True when in-flow block-level content follows <paramref name="current"/>
    /// inside the line-clamp container, so the last line of this inline
    /// formatting context precedes a clamp point.</summary>
    private static bool HasFollowingInFlowContent(Box.Box current, Box.Box container)
    {
        var node = current;
        while (!ReferenceEquals(node, container) && node.Parent is { } parent)
        {
            var siblings = parent.Children;
            var index = siblings.IndexOf(node);
            for (var i = index + 1; i < siblings.Count; i++)
            {
                var sibling = siblings[i];
                if (sibling.VisuallySuppressed || Block.BlockLayout.IsOutOfFlow(sibling.Style)
                    || Block.BlockLayout.IsFloat(sibling.Style))
                {
                    continue;
                }

                return true;
            }

            node = parent;
        }

        return false;
    }

    private static bool IsWhitespaceText(string text)
    {
        foreach (var c in text)
        {
            if (c is not (' ' or '\t'))
            {
                return false;
            }
        }
        return text.Length > 0;
    }

    private static bool IsOtherSpaceSeparatorText(string text)
    {
        foreach (var c in text)
        {
            if (!WhiteSpaceMode.IsOtherSpaceSeparator(c))
            {
                return false;
            }
        }
        return text.Length > 0;
    }

    /// <summary>
    /// Physically remove dropped fragments from their owners and re-index the
    /// master list (surgery invalidated its (Owner, Index) pairs) so
    /// <see cref="AlignLines"/> sees a coherent view.
    /// </summary>
    private static void RemoveDroppedFragments(
        List<(TextBox Owner, int Index)> fragments,
        HashSet<(TextBox Owner, int Index)> dropped)
    {
        if (dropped.Count == 0)
        {
            return;
        }

        // Distinct owners in first-appearance order.
        var owners = new List<TextBox>();
        var seen = new HashSet<TextBox>();
        foreach (var (owner, _) in fragments)
        {
            if (seen.Add(owner))
            {
                owners.Add(owner);
            }
        }

        // Per-owner descending-index removal keeps earlier indices stable.
        var perOwner = new Dictionary<TextBox, List<int>>();
        foreach (var (owner, index) in dropped)
        {
            if (!perOwner.TryGetValue(owner, out var list))
            {
                list = [];
                perOwner[owner] = list;
            }
            list.Add(index);
        }
        foreach (var (owner, indices) in perOwner)
        {
            indices.Sort();
            for (var i = indices.Count - 1; i >= 0; i--)
            {
                var index = indices[i];
                owner.Fragments.RemoveAt(index);
                if (index < owner.FirstLineFragments)
                {
                    owner.FirstLineFragments--;
                }

                if (owner.FirstLetter is { } letter && index < letter.End)
                {
                    owner.FirstLetter = (index < letter.Start ? letter.Start - 1 : letter.Start, letter.End - 1, letter.Style);
                }
            }
        }

        fragments.Clear();
        foreach (var owner in owners)
        {
            for (var i = 0; i < owner.Fragments.Count; i++)
            {
                fragments.Add((owner, i));
            }
        }
    }

    /// <summary>
    /// The classic ellipsis combo (CSS UI 4 §7): <c>text-overflow:ellipsis</c>
    /// + <c>overflow-x</c> not <c>visible</c> + white-space that prevents
    /// wrapping. Only the single-keyword form is recognized (the two-value /
    /// &lt;string&gt; forms are not supported).
    /// </summary>
    private static bool ResolveEllipsisActive(ComputedStyle style)
    {
        if (style.Get(PropertyId.TextOverflow) is not CssKeyword { Name: "ellipsis" })
        {
            return false;
        }

        if (style.Get(PropertyId.OverflowX) is not CssKeyword overflowX
            || overflowX.Name == "visible")
        {
            return false;
        }

        return !WhiteSpaceMode.Resolve(style).Wrap;
    }

    /// <summary>True when <paramref name="run"/> holds text other than
    /// collapsible white space: a non-white-space character, a preserved
    /// space, or a preserved segment break.</summary>
    private static bool HasLineContent(TextRun run, ComputedStyle? containerStyle)
        => HasLineContent(run.Text.AsSpan(), run.Style ?? containerStyle);

    private static bool HasLineContent(ReadOnlySpan<char> text, ComputedStyle? style)
    {
        var ws = WhiteSpaceMode.Resolve(style);
        if (ws.PreserveSpaces)
        {
            return text.Length > 0;
        }

        return ws.PreserveNewlines
            ? text.ContainsAnyExcept(CollapsibleSpaces)
            : text.ContainsAnyExcept(CollapsibleWhiteSpace);
    }

    private static readonly SearchValues<char> CollapsibleWhiteSpace = SearchValues.Create(" \t\n\r");
    private static readonly SearchValues<char> CollapsibleSpaces = SearchValues.Create(" \t");

    private abstract record InlineRun;
    private sealed record TextRun(string Text, ComputedStyle? Style, TextBox Owner, bool IsFirstLetter, int SourceOffset = 0) : InlineRun
    {
        public RunTokens? Joined { get; set; }
        public int Continuation { get; set; }
        public Hanging Hanging { get; set; }
        public double EndEdge { get; set; }
        public double? WidthAfterSoftHyphen { get; set; }
    }
    private sealed record ImageRun(ImageBox Box) : InlineRun;
    private sealed record AtomicRun(InlineBox Box) : InlineRun;
    private sealed record LineBreakRun(InlineBox? Box) : InlineRun
    {
        public static readonly LineBreakRun Instance = new((InlineBox?)null);
    }

    /// <summary>Marks where an absolutely positioned box sits in the line.
    /// It adds nothing to the line (CSS 2.1 §9.4.2), and positioned layout
    /// lays out its content.</summary>
    private sealed record OutOfFlowRun(Box.Box Box, bool Begin) : InlineRun;

    /// <summary>The start or end edge of a <c>display:inline</c> box, where its
    /// inline-axis padding and border take space on the line.</summary>
    private sealed record InlineBoxEdgeRun(InlineBox Box, bool Begin, ComputedStyle? FirstLine = null) : InlineRun;

    /// <summary>A float in the inline content, placed where it is met in the
    /// line (CSS 2.2 §9.5.1).</summary>
    private sealed record FloatRun(Box.Box Box) : InlineRun;

    private static void Flatten(Box.Box box, List<InlineRun> runs, bool inAnnotation = false)
    {
        if (HasRubyAnnotations(box))
        {
            runs.Add(new RubyRun(box));
            return;
        }

        inAnnotation |= RubyRole(box) is "ruby-text" or "ruby-text-container";
        for (var childIndex = 0; childIndex < box.Children.Count; childIndex++)
        {
            var child = box.Children[childIndex];
            // Block layout places an outside marker.
            if (child is MarkerBox { Position: MarkerPosition.Outside })
            {
                continue;
            }

            // A text box shares its parent's style, so only the parent can be
            // out of flow.
            var outOfFlow = child is not TextBox && Block.BlockLayout.IsOutOfFlow(child.Style);
            if (!outOfFlow && child is not TextBox && Block.BlockLayout.IsFloat(child.Style))
            {
                runs.Add(new FloatRun(child));
                continue;
            }

            // Positioned layout lays out the content. Text placed here would
            // leave stale fragments on boxes that a later layout reuses.
            if (outOfFlow)
            {
                runs.Add(new OutOfFlowRun(child, Begin: true));
                runs.Add(new OutOfFlowRun(child, Begin: false));
                continue;
            }
            if (IsRubyInternal(child) && RubyRole(box) is not ("ruby" or "block ruby") && !IsRubyInternal(box))
            {
                runs.Add(AnonymousRuby(box, ref childIndex));
                continue;
            }

            switch (child)
            {
                case TextBox tb:
                    tb.Fragments.Clear();
                    tb.FirstLetter = null;
                    tb.FirstLineFragments = 0;
                    tb.FirstLineStyle = null;
                    var text = tb.Text;
                    if ((inAnnotation || IsIntraRubySpace(box, childIndex, text)) && text.AsSpan().ContainsAny('\r', '\n'))
                    {
                        text = NormalizeWhitespace(text);
                    }
                    runs.Add(new TextRun(text, tb.Style, tb, IsFirstLetter: false));
                    break;
                case ImageBox img:
                    runs.Add(new ImageRun(img));
                    break;
                case InlineBox ib when IsLineBreak(ib):
                    if (!inAnnotation)
                    {
                        runs.Add(new LineBreakRun(ib));
                    }
                    break;
                case InlineBox ib when IsAtomicInline(ib):
                    runs.Add(new AtomicRun(ib));
                    break;
                case InlineBox ib when InlineBoxFragments.IsFlowDisplay(ib):
                    runs.Add(new InlineBoxEdgeRun(ib, Begin: true));
                    Flatten(ib, runs, inAnnotation);
                    runs.Add(new InlineBoxEdgeRun(ib, Begin: false));
                    break;
                case InlineBox ib:
                    Flatten(ib, runs, inAnnotation);
                    break;
                default:
                    // Block-in-inline would land here; in v1 we just walk it as a sub-tree.
                    Flatten(child, runs, inAnnotation);
                    break;
            }
        }
    }

    /// <summary>
    /// An "atomic inline" is a box that participates in the inline formatting
    /// context as a single unit — it occupies one indivisible slot in a line
    /// and carries its own box model. Per [CSS 2.1 §9.2.4] this includes
    /// <c>display:inline-block</c>, <c>inline-table</c>, replaced inlines,
    /// and (legacy) <c>inline-flex</c>/<c>inline-grid</c>. We only handle
    /// <c>inline-block</c> in v1; replaced inlines go through <see cref="ImageRun"/>.
    /// </summary>
    /// <summary>An <c>&lt;br&gt;</c> element: a forced line break in the inline flow.</summary>
    private static bool IsLineBreak(InlineBox box)
        => string.Equals(box.Element?.LocalName, "br", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>&lt;wbr&gt;</c> is a line break opportunity (HTML §4.5.30).</summary>
    private static bool IsWordBreakOpportunity(InlineBox box)
        => string.Equals(box.Element?.LocalName, "wbr", StringComparison.OrdinalIgnoreCase);

    private static bool IsAtomicInline(InlineBox box)
    {
        if (box.Style is null)
        {
            return false;
        }

        return box.Style.Get(PropertyId.Display) is CssKeyword k
            && (box.IsFormWidget || CssDisplay.IsInlineListRoot(k.Name)
                || k.Name.Equals("inline-block", StringComparison.OrdinalIgnoreCase)
                || k.Name.Equals("inline-flex", StringComparison.OrdinalIgnoreCase)
                || k.Name.Equals("inline-grid", StringComparison.OrdinalIgnoreCase)
                || k.Name.Equals("inline-grid-lanes", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True if any direct child is block-level (BlockContainer or
    /// AnonymousBlock — the latter being the wrapper around inline runs that
    /// share scope with real block children).
    /// </summary>
    internal static bool HasBlockLevelChild(Box.Box box)
    {
        foreach (var child in box.Children)
        {
            if (child.Kind is BoxKind.BlockContainer or BoxKind.AnonymousBlock && !Block.BlockLayout.IsInlineLevelOutOfFlow(child))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True if any child is something the text-only
    /// <see cref="LayoutAtomicContent"/> path cannot place, which reads only
    /// direct text children: a replaced inline (<c>&lt;img&gt;</c>) or any
    /// inline element, including a plain <c>&lt;span&gt;</c> whose text
    /// shares the atomic inline's formatting context.
    /// </summary>
    private static bool HasNonTextInlineChild(Box.Box box)
    {
        foreach (var child in box.Children)
        {
            if (child is ImageBox or InlineBox)
            {
                return true;
            }
        }
        return false;
    }

    // Text controls lay out on one line, so each line break or tab shows as one space.
    private static string PreserveControlWhitespace(string text)
        => text.AsSpan().IndexOfAny('\n', '\r', '\t') < 0
            ? text
            : MapWhiteSpace(text, text.Length, WhiteSpaceMap.Control);

    private static string DiscardWhitespace(string text)
    {
        var count = text.AsSpan().CountAny(CollapsibleWhiteSpace);
        return count == 0 ? text : MapWhiteSpace(text, text.Length - count, WhiteSpaceMap.Discard);
    }

    private static string NormalizeWhitespace(string text)
    {
        if (!text.AsSpan().ContainsAny('\t', '\n', '\r') && !text.Contains("  ", StringComparison.Ordinal))
        {
            return text;
        }

        var length = text.Length;
        var previousSpace = false;
        foreach (var c in text)
        {
            var space = CollapsibleWhiteSpace.Contains(c);
            if (space && previousSpace)
            {
                length--;
            }
            previousSpace = space;
        }

        return MapWhiteSpace(text, length, WhiteSpaceMap.Collapse);
    }

    private enum WhiteSpaceMap { Collapse, Discard, HardBreaks, Control }

    private static string MapWhiteSpace(string text, int length, WhiteSpaceMap mode)
        => string.Create(length, (text, mode), static (result, state) =>
        {
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.MapWhiteSpace(state.text, result, (int)state.mode) == result.Length)
            {
                return;
            }
#endif
            var next = 0;
            var previousSpace = false;
            foreach (var c in state.text)
            {
                if (state.mode == WhiteSpaceMap.HardBreaks)
                {
                    result[next++] = c is '\u2028' or '\u2029' ? '\n' : c;
                    continue;
                }
                var space = CollapsibleWhiteSpace.Contains(c);
                if (!space || state.mode == WhiteSpaceMap.Control || state.mode == WhiteSpaceMap.Collapse && !previousSpace)
                {
                    result[next++] = space ? ' ' : c;
                }
                previousSpace = space;
            }
        });

    private double ResolveFontSize(ComputedStyle? style)
    {
        if (style is null)
        {
            return 16;
        }

        return style.Get(PropertyId.FontSize) switch
        {
            CssLength len => Block.BlockLayout.ToPx(len, _viewport),
            CssNumber n => n.Value,
            _ => 16,
        };
    }

    private double ResolveLineHeight(ComputedStyle? style, double fontSize, FontSpec spec)
    {
        if (style is null)
        {
            return _measurer.NormalLineHeight(fontSize, spec);
        }

        return style.Get(PropertyId.LineHeight) switch
        {
            CssNumber n => n.Value * fontSize,
            CssLength len => Block.BlockLayout.ToPx(len, _viewport),
            CssPercentage pct => fontSize * pct.Value / 100d,
            CssKeyword k when k.Name == "normal" => _measurer.NormalLineHeight(fontSize, spec),
            _ => _measurer.NormalLineHeight(fontSize, spec),
        };
    }

    private static FontSpec ResolveFontSpec(ComputedStyle? style) => FontSpec.FromStyle(style);
}
