// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using System.Runtime.CompilerServices;
using System.Text;

namespace Starling.Dom.Editing;

/// <summary>The caret stops inside a root element, read from the DOM alone. Collapsible white
/// space follows CSS Text 3 §4.1 for <c>white-space: normal</c>, except inside <c>pre</c>-like
/// elements and plaintext-only hosts. Block and line boundaries come from element names, since
/// the DOM has no computed style. A map is built once per root and DOM mutation version.</summary>
internal sealed class CaretMap
{
    private static readonly ConditionalWeakTable<Element, CaretMap> Cache = new();

    private readonly List<Segment> _segments;
    private readonly Dictionary<Text, (int First, int Last)> _textSegments;

    private CaretMap(Element root, int version, List<Segment> segments, Dictionary<Text, (int First, int Last)> textSegments)
    {
        Root = root;
        Version = version;
        _segments = segments;
        _textSegments = textSegments;
    }

    public Element Root { get; }

    private int Version { get; }

    /// <summary>The map of <paramref name="root"/> for the current DOM.</summary>
    public static CaretMap For(Element root)
    {
        var version = root.OwnerDocument?.MutationVersion ?? -1;
        if (Cache.TryGetValue(root, out var cached) && cached.Version == version && version >= 0)
        {
            return cached;
        }

        var map = Builder.Build(root, version);
        Cache.AddOrUpdate(root, map);
        return map;
    }

    /// <summary>The first caret position.</summary>
    public DomPoint Start => Point(Normalize(new Stop(0, StartPos(0))));

    /// <summary>The last caret position.</summary>
    public DomPoint End => Point(Normalize(new Stop(_segments.Count - 1, EndPos(_segments.Count - 1))));

    /// <summary>The caret stop for a boundary point, snapped onto the nearest stop.</summary>
    public Stop Locate(DomPoint point)
    {
        if (point.Node is Text text)
        {
            if (_textSegments.TryGetValue(text, out var range))
            {
                return Normalize(LocateInText(text, point.Offset, range));
            }

            point = point.Offset >= text.Length && text.Length > 0 ? DomPoint.After(text) : DomPoint.Before(text);
        }

        if (!Root.Contains(point.Node))
        {
            return Normalize(DomPoint.Compare(point, new DomPoint(Root, 0)) <= 0
                ? new Stop(0, StartPos(0))
                : new Stop(_segments.Count - 1, EndPos(_segments.Count - 1)));
        }

        // The first segment whose start is at or after the point.
        int lo = 0, hi = _segments.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (DomPoint.Compare(StartPoint(mid), point) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var k = lo;
        if (k == 0)
        {
            return Normalize(new Stop(0, StartPos(0)));
        }

        if (DomPoint.Compare(EndPoint(k - 1), point) > 0)
        {
            // Inside an atomic element.
            return Normalize(new Stop(k - 1, StartPos(k - 1)));
        }

        if (k < _segments.Count && _segments[k].BreakBefore && ReferenceEquals(BlockOf(point), _segments[k].Block))
        {
            return Normalize(new Stop(k, StartPos(k)));
        }

        return Normalize(new Stop(k - 1, EndPos(k - 1)));
    }

    /// <summary>The boundary point of a stop.</summary>
    public DomPoint Point(Stop stop)
    {
        var segment = _segments[stop.Segment];
        return segment.Kind switch
        {
            SegmentKind.Text => new DomPoint(segment.Node, stop.Position),
            SegmentKind.Empty => segment.Node is Element { LocalName: "br" } br ? DomPoint.Before(br) : new DomPoint(segment.Node, 0),
            _ => stop.Position == 0 ? DomPoint.Before(segment.Node) : DomPoint.After(segment.Node),
        };
    }

    /// <summary>The boundary point of a stop that starts content: where the stop ends one text node and the
    /// next text follows with only collapsed white space between, the point lies in the following node.</summary>
    public DomPoint PointBeforeContent(Stop stop)
    {
        var next = stop.Segment + 1;
        return _segments[stop.Segment].Kind == SegmentKind.Text && stop.Position == _segments[stop.Segment].End
            && next < _segments.Count && _segments[next] is { Kind: SegmentKind.Text, BreakBefore: false } following
            ? new DomPoint(following.Node, following.Start)
            : Point(stop);
    }

    /// <summary>The boundary point for <paramref name="point"/> snapped onto a caret stop.</summary>
    public DomPoint Snap(DomPoint point) => Point(Locate(point));

    /// <summary>The stop one unit after <paramref name="stop"/>, or null at the end. A unit is a
    /// grapheme cluster, an atomic inline, a line break or a block boundary.</summary>
    public Stop? Next(Stop stop, out Unit unit)
    {
        var segment = _segments[stop.Segment];
        switch (segment.Kind)
        {
            case SegmentKind.Text when stop.Position < segment.End:
                {
                    var text = ((Text)segment.Node).Data;
                    var end = Math.Min(GraphemeBreaks.Following(text, stop.Position), segment.End);
                    unit = new Unit(UnitKind.Text, segment.Node, stop.Position, end);
                    return Normalize(new Stop(stop.Segment, end));
                }
            case SegmentKind.Atom or SegmentKind.Break when stop.Position == 0:
                unit = new Unit(segment.Kind == SegmentKind.Atom ? UnitKind.Atom : UnitKind.Break, segment.Node, 0, 1);
                return Normalize(new Stop(stop.Segment, 1));
        }

        var next = stop.Segment + 1;
        if (next >= _segments.Count)
        {
            unit = default;
            return null;
        }

        var following = _segments[next];
        if (following.BreakBefore)
        {
            unit = new Unit(UnitKind.BlockBoundary, following.Block, 0, 0);
            return Normalize(new Stop(next, StartPos(next)));
        }

        return Next(new Stop(next, StartPos(next)), out unit);
    }

    /// <summary>The stop one unit before <paramref name="stop"/>, or null at the start.</summary>
    public Stop? Previous(Stop stop, out Unit unit)
    {
        var segment = _segments[stop.Segment];
        switch (segment.Kind)
        {
            case SegmentKind.Text when stop.Position > segment.Start:
                {
                    var start = PreviousBoundary(((Text)segment.Node).Data, segment.Start, stop.Position);
                    unit = new Unit(UnitKind.Text, segment.Node, start, stop.Position);
                    return Normalize(new Stop(stop.Segment, start));
                }
            case SegmentKind.Atom or SegmentKind.Break when stop.Position == 1:
                unit = new Unit(segment.Kind == SegmentKind.Atom ? UnitKind.Atom : UnitKind.Break, segment.Node, 0, 1);
                return Normalize(new Stop(stop.Segment, 0));
        }

        var previous = stop.Segment - 1;
        if (previous < 0)
        {
            unit = default;
            return null;
        }

        if (segment.BreakBefore)
        {
            unit = new Unit(UnitKind.BlockBoundary, segment.Block, 0, 0);
            return Normalize(new Stop(previous, EndPos(previous)));
        }

        return Previous(new Stop(previous, EndPos(previous)), out unit);
    }

    /// <summary>The first or last stop of the line run holding <paramref name="stop"/>: the stops
    /// between line breaks and block boundaries.</summary>
    public Stop ParagraphBoundary(Stop stop, bool forward)
    {
        var current = stop;
        while (true)
        {
            var next = forward ? Next(current, out var unit) : Previous(current, out unit);
            if (next is null || unit.Kind is UnitKind.Break or UnitKind.BlockBoundary)
            {
                return current;
            }

            current = next.Value;
        }
    }

    /// <summary>A word move from <paramref name="stop"/> by UAX #29 word boundaries, with line
    /// runs as paragraphs: forward to the end of the next word, backward to the start of the
    /// previous word, as text controls move. At a run's edge the move continues in the
    /// neighbouring run.</summary>
    public Stop WordBoundary(Stop stop, bool forward)
    {
        var run = LineRun.Of(this, ParagraphBoundary(stop, forward: false));
        var at = run.Stops.IndexOf(stop);
        if (at < 0)
        {
            return stop;
        }

        var target = forward ? WordBoundaries.NextWordEnd(run.Text, at) : WordBoundaries.PreviousWordStart(run.Text, at);
        if (target != at)
        {
            return run.Stops[target];
        }

        var edge = run.Stops[forward ? ^1 : 0];
        if ((forward ? Next(edge, out _) : Previous(edge, out _)) is not { } beyond)
        {
            return edge;
        }

        var neighbour = LineRun.Of(this, ParagraphBoundary(beyond, forward: false));
        var from = forward ? 0 : neighbour.Stops.Count - 1;
        return neighbour.Stops[forward ? WordBoundaries.NextWordEnd(neighbour.Text, from) : WordBoundaries.PreviousWordStart(neighbour.Text, from)];
    }

    /// <summary>The word, or run of white space or punctuation, that a double-click at <paramref name="stop"/>
    /// selects, within its line run.</summary>
    public (Stop Start, Stop End) WordAround(Stop stop)
    {
        var run = LineRun.Of(this, ParagraphBoundary(stop, forward: false));
        var at = run.Stops.IndexOf(stop);
        if (at < 0)
        {
            return (stop, stop);
        }

        var (start, end) = WordBoundaries.SegmentAt(run.Text, at);
        return (run.Stops[start], run.Stops[end]);
    }

    /// <summary>A sentence move from <paramref name="stop"/> by UAX #29 sentence boundaries,
    /// with line runs as paragraphs. Forward goes to the next sentence end, before its
    /// trailing white space, and backward to the previous sentence start; both cross into the
    /// next or previous run at a run's edge. With <paramref name="toBoundary"/> the move stays
    /// in the sentence: forward to its end, backward to its start.</summary>
    public Stop SentenceBoundary(Stop stop, bool forward, bool toBoundary)
    {
        var run = SentenceRun.Of(LineRun.Of(this, ParagraphBoundary(stop, forward: false)));
        var at = run.Stops.IndexOf(stop);
        if (at < 0)
        {
            return stop;
        }

        if (run.Find(at, forward, inclusive: toBoundary) is { } found)
        {
            return run.Stops[found];
        }

        if (toBoundary)
        {
            return stop;
        }

        var edge = run.Stops[forward ? ^1 : 0];
        if ((forward ? Next(edge, out _) : Previous(edge, out _)) is not { } beyond)
        {
            return edge;
        }

        var neighbour = SentenceRun.Of(LineRun.Of(this, ParagraphBoundary(beyond, forward: false)));
        var from = forward ? 0 : neighbour.Stops.Count - 1;
        return neighbour.Find(from, forward, inclusive: false) is { } target ? neighbour.Stops[target] : neighbour.Stops[from];
    }

    // The visible text of one line run with the stop at each of its offsets. An atomic inline
    // stands for one object replacement character.
    private sealed record LineRun(string Text, List<Stop> Stops)
    {
        public static LineRun Of(CaretMap map, Stop start)
        {
            var text = new StringBuilder();
            var stops = new List<Stop> { start };
            var current = start;
            while (map.Next(current, out var unit) is { } next && unit.Kind is UnitKind.Text or UnitKind.Atom)
            {
                if (unit.Kind == UnitKind.Text)
                {
                    text.Append(((Text)unit.Node).Data, unit.Start, unit.End - unit.Start);
                    for (var i = unit.Start + 1; i < unit.End; i++)
                    {
                        stops.Add(current);
                    }
                }
                else
                {
                    text.Append('￼');
                }

                stops.Add(next);
                current = next;
            }

            return new LineRun(text.ToString(), stops);
        }
    }

    // A line run with its UAX #29 sentence boundaries.
    private sealed record SentenceRun(string Text, List<Stop> Stops, List<int> Boundaries)
    {
        public static SentenceRun Of(LineRun line)
        {
            var boundaries = new List<int>();
            Starling.Common.Text.SentenceBreaks.Find(line.Text, boundaries);
            return new SentenceRun(line.Text, line.Stops, boundaries);
        }

        // The offset of the first sentence end after (or at, when inclusive) offset, or of the
        // last sentence start before (or at) it.
        public int? Find(int offset, bool forward, bool inclusive)
        {
            if (forward)
            {
                for (var i = 1; i < Boundaries.Count; i++)
                {
                    var end = Boundaries[i];
                    while (end > Boundaries[i - 1] + 1 && char.IsWhiteSpace(Text[end - 1]))
                    {
                        end--;
                    }

                    if (end > offset || (inclusive && end == offset))
                    {
                        return end;
                    }
                }

                return null;
            }

            for (var i = Boundaries.Count - 1; i >= 0; i--)
            {
                var start = Boundaries[i];
                if (start == Text.Length && Text.Length > 0)
                {
                    continue;
                }

                if (start < offset || (inclusive && start == offset))
                {
                    return start;
                }
            }

            return null;
        }
    }

    /// <summary>The first and last stops of the map.</summary>
    public Stop First => Normalize(new Stop(0, StartPos(0)));

    /// <inheritdoc cref="First"/>
    public Stop Last => Normalize(new Stop(_segments.Count - 1, EndPos(_segments.Count - 1)));

    /// <summary>True when the map holds no visible content, only an empty block.</summary>
    public bool IsEmpty => _segments.Count == 1 && _segments[0].Kind == SegmentKind.Empty;

    /// <summary>The block that holds <paramref name="stop"/>.</summary>
    public Element BlockAt(Stop stop) => _segments[stop.Segment].Block;

    /// <summary>The visible text between two stops, with line and block breaks as line feeds.</summary>
    public string TextBetween(Stop from, Stop to)
    {
        var builder = new StringBuilder();
        var current = from;
        while (current != to && Next(current, out var unit) is { } next)
        {
            switch (unit.Kind)
            {
                case UnitKind.Text:
                    builder.Append(((Text)unit.Node).Data, unit.Start, unit.End - unit.Start);
                    break;
                case UnitKind.Break or UnitKind.BlockBoundary:
                    builder.Append('\n');
                    break;
            }

            current = next;
        }

        return builder.ToString();
    }

    private static int PreviousBoundary(string text, int start, int position)
        => Math.Max(start, GraphemeBreaks.Preceding(text, position));

    private Stop LocateInText(Text text, int offset, (int First, int Last) range)
    {
        for (var i = range.First; i <= range.Last; i++)
        {
            var segment = _segments[i];
            if (offset < segment.Start)
            {
                return i == range.First ? new Stop(i, segment.Start) : new Stop(i - 1, _segments[i - 1].End);
            }

            if (offset <= segment.End)
            {
                return new Stop(i, SnapToCluster(text.Data, segment.Start, offset));
            }
        }

        return new Stop(range.Last, _segments[range.Last].End);
    }

    private static int SnapToCluster(string text, int start, int offset)
        => offset <= start || GraphemeBreaks.IsBoundary(text, offset) ? offset : Math.Max(start, GraphemeBreaks.Preceding(text, offset));

    private Stop Normalize(Stop stop)
    {
        var i = stop.Segment;
        var segment = _segments[i];
        if (stop.Position == StartPos(i) && i > 0 && !segment.BreakBefore && _segments[i - 1].Kind == SegmentKind.Text)
        {
            return new Stop(i - 1, _segments[i - 1].End);
        }

        if (stop.Position == EndPos(i) && segment.Kind != SegmentKind.Text && i + 1 < _segments.Count
            && !_segments[i + 1].BreakBefore && _segments[i + 1].Kind == SegmentKind.Text)
        {
            return new Stop(i + 1, _segments[i + 1].Start);
        }

        return stop;
    }

    private int StartPos(int index) => _segments[index].Kind == SegmentKind.Text ? _segments[index].Start : 0;

    private int EndPos(int index) => _segments[index].Kind switch
    {
        SegmentKind.Text => _segments[index].End,
        SegmentKind.Empty => 0,
        _ => 1,
    };

    private DomPoint StartPoint(int index) => Point(new Stop(index, StartPos(index)));

    private DomPoint EndPoint(int index) => Point(new Stop(index, EndPos(index)));

    private Element BlockOf(DomPoint point)
    {
        for (Node? node = point.Node; node is not null; node = node.ParentNode)
        {
            if (ReferenceEquals(node, Root))
            {
                return Root;
            }

            if (node is Element element && EditingElements.IsBlock(element))
            {
                return element;
            }
        }

        return Root;
    }

    /// <summary>A caret stop: a segment and a text offset, or 0 and 1 for before and after an
    /// atomic inline or line break.</summary>
    internal readonly record struct Stop(int Segment, int Position);

    /// <summary>The unit a caret step passes over.</summary>
    internal readonly record struct Unit(UnitKind Kind, Node Node, int Start, int End);

    internal enum UnitKind
    {
        Text,
        Atom,
        Break,
        BlockBoundary,
    }

    private enum SegmentKind
    {
        Text,
        Atom,
        Break,
        Empty,
    }

    // Node is the text node for Text, the element for Atom and Break, and the placeholder br
    // or the block itself for Empty. Start and End bound the visible characters of a Text
    // segment. BreakBefore is set when a block boundary lies between this segment and the
    // previous one.
    private readonly record struct Segment(SegmentKind Kind, Node Node, int Start, int End, Element Block, bool BreakBefore);

    private sealed class Builder
    {
        private readonly Element _root;
        private readonly List<Segment> _segments = [];
        private readonly Dictionary<Text, (int First, int Last)> _texts = new(ReferenceEqualityComparer.Instance);
        private bool _boundary;
        private bool _lineStart = true;
        private bool _afterSpace;

        private Builder(Element root) => _root = root;

        public static CaretMap Build(Element root, int version)
        {
            var builder = new Builder(root);
            var preserve = EditingElements.PreservesWhiteSpace(root);
            builder.Walk(root, root, preserve);
            builder.EndLine();
            if (builder._segments.Count == 0)
            {
                builder._segments.Add(new Segment(SegmentKind.Empty, root, 0, 0, root, false));
            }

            return new CaretMap(root, version, builder._segments, builder._texts);
        }

        private void Walk(Node parent, Element block, bool preserve)
        {
            for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
            {
                switch (child)
                {
                    case Text text:
                        AddText(text, block, preserve);
                        break;
                    case Element element when !EditingElements.IsRendered(element):
                        break;
                    case Element { LocalName: "br" } br when br.Namespace == Element.HtmlNamespace:
                        TrimTrailingSpace();
                        Add(new Segment(SegmentKind.Break, br, 0, 1, block, false));
                        _lineStart = true;
                        _afterSpace = false;
                        break;
                    case Element element when EditingElements.IsAtomic(element) || HtmlElementAttributes.ContentEditable(element) == "false":
                        {
                            var isBlock = EditingElements.IsBlock(element);
                            if (isBlock)
                            {
                                CrossBlockBoundary();
                            }

                            Add(new Segment(SegmentKind.Atom, element, 0, 1, block, false));
                            _lineStart = false;
                            _afterSpace = false;
                            if (isBlock)
                            {
                                CrossBlockBoundary();
                            }

                            break;
                        }

                    case Element element when EditingElements.IsBlock(element):
                        {
                            CrossBlockBoundary();
                            Walk(element, element, preserve || EditingElements.PreservesWhiteSpace(element));
                            CrossBlockBoundary();
                            break;
                        }

                    case Element element:
                        Walk(element, block, preserve || EditingElements.PreservesWhiteSpace(element));
                        break;
                }
            }
        }

        private void AddText(Text text, Element block, bool preserve)
        {
            var data = text.Data;
            var runStart = -1;
            for (var i = 0; i < data.Length; i++)
            {
                var visible = true;
                if (!preserve && IsCollapsible(data[i]))
                {
                    if (_lineStart || _afterSpace)
                    {
                        visible = false;
                    }
                    else
                    {
                        _afterSpace = true;
                    }
                }
                else
                {
                    _lineStart = false;
                    _afterSpace = false;
                    if (preserve && data[i] == '\n')
                    {
                        _lineStart = true;
                    }
                }

                if (visible && runStart < 0)
                {
                    runStart = i;
                }
                else if (!visible && runStart >= 0)
                {
                    AddTextSegment(text, runStart, i, block);
                    runStart = -1;
                }
            }

            if (runStart >= 0)
            {
                AddTextSegment(text, runStart, data.Length, block);
            }
        }

        private void AddTextSegment(Text text, int start, int end, Element block)
        {
            Add(new Segment(SegmentKind.Text, text, start, end, block, false));
            var index = _segments.Count - 1;
            _texts[text] = _texts.TryGetValue(text, out var range) ? (range.First, index) : (index, index);
        }

        private void Add(Segment segment)
        {
            if (_boundary && _segments.Count > 0)
            {
                segment = segment with { BreakBefore = true };
            }

            _boundary = false;
            _segments.Add(segment);
        }

        private void CrossBlockBoundary()
        {
            EndLine();
            _boundary = true;
            _lineStart = true;
            _afterSpace = false;
        }

        // A line break that ends a block draws no line of its own, unless it is the only
        // content of the block: then it holds the block's one empty line.
        private void EndLine()
        {
            TrimTrailingSpace();
            if (_segments.Count > 0 && _segments[^1] is { Kind: SegmentKind.Break } br)
            {
                var hasContentBefore = _segments.Count > 1 && !br.BreakBefore
                    && ReferenceEquals(_segments[^2].Block, br.Block);
                if (hasContentBefore)
                {
                    RemoveLast();
                }
                else
                {
                    _segments[^1] = br with { Kind = SegmentKind.Empty, Start = 0, End = 0 };
                }
            }
        }

        // CSS Text 3 §4.1.2: a collapsible space at the end of a line is removed.
        private void TrimTrailingSpace()
        {
            if (_afterSpace && _segments.Count > 0 && _segments[^1] is { Kind: SegmentKind.Text } last)
            {
                if (last.End - 1 > last.Start)
                {
                    _segments[^1] = last with { End = last.End - 1 };
                }
                else
                {
                    RemoveLast();
                }
            }

            _afterSpace = false;
        }

        private void RemoveLast()
        {
            var last = _segments[^1];
            _segments.RemoveAt(_segments.Count - 1);
            if (last.BreakBefore)
            {
                _boundary = true;
            }

            if (last.Kind == SegmentKind.Text && last.Node is Text text && _texts.TryGetValue(text, out var range))
            {
                if (range.First == range.Last)
                {
                    _texts.Remove(text);
                }
                else
                {
                    _texts[text] = (range.First, range.Last - 1);
                }
            }
        }

        private static bool IsCollapsible(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';
    }
}
