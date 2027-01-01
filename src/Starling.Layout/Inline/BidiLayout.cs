// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private readonly record struct InlineEdges(InlineBox Box, int Start, int FragmentCount);

    private sealed class VisualEdges(double left, double right)
    {
        public double Left { get; } = left;
        public double Right { get; } = right;
        public int First { get; set; } = -1;
        public int Last { get; set; } = -1;
    }

    private sealed class LineContents
    {
        public List<(TextBox Owner, int Index)> Texts { get; } = [];
        public List<ImageBox> Images { get; } = [];
        public List<InlineBox> Atomics { get; } = [];
        public double RightEdge { get; set; }
        public double Cursor { get; set; }
        public Dictionary<InlineBox, VisualEdges>? Edges { get; private set; }

        public void AddEdge(InlineBox box, double left, double right)
        {
            Edges ??= [];
            Edges[box] = new VisualEdges(left, right);
        }
    }

    private static bool NeedsBidi(ComputedStyle? block, List<(TextBox Owner, int Index)> fragments,
        List<ImageBox> images, List<InlineBox> atomics)
    {
        if (block?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "bidi-override" or "isolate-override" })
        {
            return true;
        }
        TextBox? previous = null;
        foreach (var (owner, index) in fragments)
        {
            if (!ReferenceEquals(previous, owner) && HasEmbedding(owner))
            {
                return true;
            }
            previous = owner;
            var text = owner.Fragments[index].Text.AsSpan();
            // Skip ordinary LTR runs. Include all supplementary scripts,
            // directional controls, and the Hebrew and Arabic presentation forms.
            if (text.ContainsAnyInRange('\u0590', '\u08ff') || text.ContainsAnyInRange('\u200f', '\u2069')
                || text.ContainsAnyInRange('\ud800', '\udbff') || text.ContainsAnyInRange('\ufb1d', '\ufeff'))
            {
                return true;
            }
        }
        return images.Exists(static image => HasEmbedding(image)) || atomics.Exists(static box => HasEmbedding(box));

        static bool HasEmbedding(Box.Box owner)
        {
            for (var parent = owner.Parent; parent is InlineBox; parent = parent.Parent)
            {
                if (parent.Style?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: not "normal" })
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static void ReorderParagraphs(Dictionary<int, LineContents> lines, List<LineSpan> spans,
        List<(TextBox Owner, int Index)> fragments, ComputedStyle? blockStyle, bool blockRtl,
        bool?[]? plaintext, IBidiTextMeasurer fallback)
    {
        var blockOverride = blockStyle?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "bidi-override" or "isolate-override" };
        var splits = new BidiSplits();
        BidiParagraph? paragraph = null;
        for (var index = 0; index < spans.Count; index++)
        {
            if (lines.TryGetValue(index, out var line))
            {
                var rtl = plaintext is null ? blockRtl : plaintext[index] == true;
                paragraph ??= new BidiParagraph(rtl, blockOverride);
                paragraph.AddLine(line);
            }
            if ((spans[index].ForcedBreak || index + 1 == spans.Count) && paragraph is not null)
            {
                paragraph.Place(fallback, splits);
                paragraph = null;
            }
        }
        splits.Apply(fragments, lines);
    }

    // A single word can contain runs that land on opposite sides of another
    // word. Keep its pieces in source order for selection and DOM offsets.
    // Reindex once after all paragraphs have used the original indices.
    private sealed class BidiSplits
    {
        private readonly Dictionary<TextBox, Dictionary<int, List<TextFragment>>> _byBox = [];

        public List<TextFragment> Add(TextBox text, int index)
        {
            if (!_byBox.TryGetValue(text, out var pieces))
            {
                pieces = [];
                _byBox.Add(text, pieces);
            }
            var current = new List<TextFragment>();
            pieces.Add(index, current);
            return current;
        }

        public void Apply(List<(TextBox Owner, int Index)> fragments, Dictionary<int, LineContents> lines)
        {
            if (_byBox.Count == 0)
            {
                return;
            }
            var mappings = new Dictionary<TextBox, int[]>();
            foreach (var (box, pieces) in _byBox)
            {
                var original = box.Fragments.ToArray();
                var starts = new int[original.Length + 1];
                box.Fragments.Clear();
                for (var i = 0; i < original.Length; i++)
                {
                    if (pieces.TryGetValue(i, out var split))
                    {
                        box.Fragments.AddRange(split);
                    }
                    else
                    {
                        box.Fragments.Add(original[i]);
                    }
                    starts[i + 1] = box.Fragments.Count;
                }
                box.FirstLineFragments = starts[Math.Min(box.FirstLineFragments, original.Length)];
                if (box.FirstLetter is { } first)
                {
                    box.FirstLetter = (starts[Math.Min(first.Start, original.Length)], starts[Math.Min(first.End, original.Length)], first.Style);
                }
                mappings.Add(box, starts);
            }
            Reindex(fragments);
            foreach (var line in lines.Values)
            {
                Reindex(line.Texts);
            }

            void Reindex(List<(TextBox Owner, int Index)> items)
            {
                var original = items.ToArray();
                items.Clear();
                foreach (var (owner, index) in original)
                {
                    if (mappings.TryGetValue(owner, out var starts))
                    {
                        for (var j = starts[index]; j < starts[index + 1]; j++)
                        {
                            items.Add((owner, j));
                        }
                    }
                    else
                    {
                        items.Add((owner, index));
                    }
                }
            }
        }
    }

    // CSS Writing Modes 3 §2.4. Keep the logical fragments and their source
    // text intact. Only their visual positions and glyph directions change.
    private sealed class BidiParagraph(bool rtl, bool blockOverride)
    {
        private const int LineEnd = 1 << 21;
        private const int RetainedSpace = 1 << 22;
        private readonly List<int> _scalars = [];
        private readonly List<int> _owners = [];
        private readonly List<Part> _parts = [];
        private readonly List<InlineBox> _open = [];
        private readonly List<InlineBox> _path = [];

        private readonly record struct Part(LineContents Line, Box.Box Box, int Index, double X, double Width,
            int Start = 0, int Stop = 0, List<TextFragment>? Pieces = null, int Piece = 0);

        public void AddLine(LineContents line)
        {
            var first = _parts.Count;
            foreach (var (owner, index) in line.Texts)
            {
                var fragment = owner.Fragments[index];
                _parts.Add(new(line, owner, index, fragment.X, fragment.Width));
            }
            foreach (var image in line.Images)
            {
                AddObject(line, image);
            }
            foreach (var atomic in line.Atomics)
            {
                AddObject(line, atomic);
            }
            if (_parts.Count == first)
            {
                return;
            }
            if (first == 0 && blockOverride)
            {
                Add(rtl ? 0x202e : 0x202d);
            }
            // Text fragments already follow DOM order, including coincident
            // zero-width controls. Only merge when the line contains objects.
            if (line.Images.Count != 0 || line.Atomics.Count != 0)
            {
                CollectionsMarshal.AsSpan(_parts)[first..].Sort(static (a, b) => a.X.CompareTo(b.X));
            }
            var last = _parts[^1];
            line.Cursor = _parts[first].X - (rtl ? Math.Max(0, last.X + last.Width - line.RightEdge) : 0);
            if (line.Edges is { } edges)
            {
                for (var box = _parts[first].Box.Parent; box is InlineBox inline; box = box.Parent)
                {
                    if (edges.TryGetValue(inline, out var edge))
                    {
                        line.Cursor -= edge.Left;
                    }
                }
            }
            for (var i = first; i < _parts.Count; i++)
            {
                var part = _parts[i];
                if (part.Box is not TextBox anchor || anchor.Fragments[part.Index].Text.Length != 0)
                {
                    ChangeEmbedding(part.Box.Parent);
                }
                var ellipsis = part.Box is TextBox ellipsisOwner && ellipsisOwner.Fragments[part.Index].GeneratedEllipsis;
                if (ellipsis)
                {
                    // The generated ellipsis sits at the line's end edge, so an
                    // inline box's bidi override must not reorder or move it.
                    ChangeEmbedding(null);
                }
                var start = _scalars.Count;
                if (part.Box is TextBox text && text.Fragments[part.Index].Form != VerticalForm.Combined)
                {
                    line.RightEdge -= text.Fragments[part.Index].LeadingAutospace;
                    foreach (var rune in text.Fragments[part.Index].Text.EnumerateRunes())
                    {
                        // Controls affect embedding but never position ink.
                        var control = ShapedRun.IsBidiControl(rune.Value);
                        var keep = rune.Value == ' ' && WhiteSpaceMode.Resolve(text.Style).BreakSpaces;
                        Add(keep ? rune.Value | RetainedSpace : rune.Value, control ? -1 : i);
                    }
                }
                else
                {
                    // CSS Writing Modes 3 §2.4 gives embedded or overridden
                    // inline replaced elements a strong direction.
                    var strong = part.Box is ImageBox && part.Box.Style?.Get(PropertyId.Display) is CssKeyword { Name: "inline" }
                        && part.Box.Style.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: "embed" or "bidi-override" };
                    Add(!strong ? 0xfffc : part.Box.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" } ? 0x200f : 0x200e, i);
                }
                if (ellipsis)
                {
                    ChangeEmbedding(part.Box.Parent);
                }
                var advance = part.Width;
                if (i + 1 < _parts.Count && line.Edges is null)
                {
                    var next = _parts[i + 1];
                    var gap = next.Box is TextBox following ? following.Fragments[next.Index].LeadingAutospace : 0;
                    advance = next.X - part.X - gap;
                }
                _parts[i] = part with { Start = start, Stop = _scalars.Count, Width = advance };
            }
            if (_scalars.Count != 0)
            {
                _scalars[^1] |= LineEnd;
            }
        }

        private void AddObject(LineContents line, Box.Box box) =>
            _parts.Add(new(line, box, -1, box.Frame.X - box.Margin.Left, box.Frame.Width + box.Margin.Left + box.Margin.Right));

        private void Add(int scalar, int owner = -1)
        {
            _scalars.Add(scalar);
            _owners.Add(owner);
        }

        // Open and close a scope only where its inline box starts or ends.
        // A soft wrap and a change of text node both keep the scope active.
        private void ChangeEmbedding(Box.Box? parent)
        {
            _path.Clear();
            for (; parent is InlineBox inline; parent = parent.Parent)
            {
                if (inline.Style?.Get(PropertyId.UnicodeBidi) is CssKeyword { Name: not "normal" })
                {
                    _path.Add(inline);
                }
            }
            var common = 0;
            while (common < _path.Count && common < _open.Count && ReferenceEquals(_path[^(common + 1)], _open[common]))
            {
                common++;
            }
            while (_open.Count > common)
            {
                var mode = (_open[^1].Style!.Get(PropertyId.UnicodeBidi) as CssKeyword)?.Name;
                if (mode is "embed" or "bidi-override" or "isolate-override")
                {
                    Add(0x202c);
                }
                if (mode is "isolate" or "plaintext" or "isolate-override")
                {
                    Add(0x2069);
                }
                _open.RemoveAt(_open.Count - 1);
            }
            for (var i = _path.Count - common - 1; i >= 0; i--)
            {
                var inline = _path[i];
                _open.Add(inline);
                var right = inline.Style!.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
                switch ((inline.Style.Get(PropertyId.UnicodeBidi) as CssKeyword)?.Name)
                {
                    case "embed":
                        Add(right ? 0x202b : 0x202a);
                        break;
                    case "isolate":
                        Add(right ? 0x2067 : 0x2066);
                        break;
                    case "plaintext":
                        Add(0x2068);
                        break;
                    case "isolate-override":
                        Add(0x2068);
                        goto case "bidi-override";
                    case "bidi-override":
                        Add(right ? 0x202e : 0x202d);
                        break;
                }
            }
        }

        public void Place(IBidiTextMeasurer fallback, BidiSplits splits)
        {
            if (_scalars.Count == 0)
            {
                return;
            }
            _scalars[^1] &= ~LineEnd;
            ChangeEmbedding(null);
            if (blockOverride)
            {
                Add(0x202c);
            }
            var scalars = CollectionsMarshal.AsSpan(_scalars);
            var count = scalars.Length;
            var levels = new int[count];
            var order = new int[count];
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.BidiLevels(scalars, levels, order, new int[checked(3 * count)], rtl ? 1 : 0) is null)
#endif
            {
                fallback.ResolveBidi(scalars, rtl, levels, order);
            }
            SplitRuns(levels, splits);
            var visual = new int[_parts.Count];
            var ranks = new int[_parts.Count];
            var length = VisualOrder(CollectionsMarshal.AsSpan(_owners), order, visual, ranks);
            for (var i = 0; i < length; i++)
            {
                var part = _parts[visual[i]];
                if (part.Line.Edges is not { } edges)
                {
                    continue;
                }
                for (var box = part.Box.Parent; box is InlineBox inline; box = box.Parent)
                {
                    if (edges.TryGetValue(inline, out var edge))
                    {
                        if (edge.First < 0)
                        {
                            edge.First = i;
                        }
                        edge.Last = i;
                    }
                }
            }
            var endEdge = false;
            for (var i = 0; i < length; i++)
            {
                var part = _parts[visual[i]];
                var x = part.Line.Cursor;
                var advance = part.Width;
                // CSS Break 3 §5.4. The first and last visual slices carry
                // the physical decorations, even when the text is reversed.
                if (part.Line.Edges is { } edges)
                {
                    for (var box = part.Box.Parent; box is InlineBox inline; box = box.Parent)
                    {
                        if (edges.TryGetValue(inline, out var edge))
                        {
                            x += edge.First == i ? edge.Left : 0;
                            advance += edge.Last == i ? edge.Right : 0;
                        }
                    }
                }
                if (part.Box is TextBox text)
                {
                    // CSS Text 4 §8.4.2. The fit test uses logical neighbors.
                    // Recompute the actual spacing between the visual neighbors.
                    var gap = 0d;
                    if (i > 0 && !endEdge && x == part.Line.Cursor && _parts[visual[i - 1]] is { Box: TextBox previous } prior
                        && prior.Line == part.Line && prior.Start < prior.Stop && part.Start < part.Stop)
                    {
                        var left = prior.Pieces?[prior.Piece] ?? previous.Fragments[prior.Index];
                        var right = part.Pieces?[part.Piece] ?? text.Fragments[part.Index];
                        var style = part.Index < text.FirstLineFragments ? text.FirstLineStyle ?? text.Style : text.Style;
                        gap = ScriptSpacing(previous, left.Text, text, right.Text, style,
                            leftRtl: (levels[prior.Start] & 1) != 0, rightRtl: (levels[part.Start] & 1) != 0);
                        x += gap;
                        part.Line.RightEdge += gap;
                    }
                    if (part.Pieces is { } pieces)
                    {
                        pieces[part.Piece] = pieces[part.Piece] with { X = x, VisualOrder = i + 1, LeadingAutospace = gap };
                    }
                    else
                    {
                        text.Fragments[part.Index] = text.Fragments[part.Index] with { X = x, VisualOrder = i + 1, LeadingAutospace = gap };
                    }
                }
                else
                {
                    part.Box.Frame = part.Box.Frame with { X = x + part.Box.Margin.Left };
                }
                endEdge = advance != part.Width;
                part.Line.Cursor = x + advance;
            }
        }

        private static int VisualOrder(ReadOnlySpan<int> owners, ReadOnlySpan<int> order, Span<int> visual, Span<int> ranks)
        {
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.BidiFragments(owners, order, visual, ranks) is { } count)
            {
                return count;
            }
#endif
            ranks.Fill(-1);
            var length = 0;
            foreach (var at in order)
            {
                if (at < 0)
                {
                    break;
                }
                var id = owners[at];
                if (id >= 0 && ranks[id] == -1)
                {
                    ranks[id] = length;
                    visual[length++] = id;
                }
            }
            return length;
        }

        private void SplitRuns(ReadOnlySpan<int> levels, BidiSplits splits)
        {
            var originalCount = _parts.Count;
            for (var id = 0; id < originalCount; id++)
            {
                var part = _parts[id];
                if (part.Box is not TextBox text)
                {
                    continue;
                }
                var fragment = text.Fragments[part.Index];
                if (fragment.Form != VerticalForm.Sideways || fragment.Shaped is not { Glyphs.Length: > 0 } shape || string.IsNullOrWhiteSpace(fragment.Text))
                {
                    continue;
                }
                var start = part.Start;
                var level = -1;
                var utf16 = 0;
                var charStart = 0;
                var width = 0d;
                List<TextFragment>? pieces = null;
                for (var i = start; i <= part.Stop; i++)
                {
                    var next = i == part.Stop ? -1 : _owners[i] < 0 || levels[i] < 0 ? level : levels[i];
                    if (next != level && level >= 0)
                    {
                        var odd = (level & 1) != 0;
                        var following = odd && start > 0 && _scalars[start - 1] == ' ' && levels[start - 1] == level;
                        var preceding = odd && i < _scalars.Count && _scalars[i] == ' ' && levels[i] == level;
                        if (pieces is null && i == part.Stop)
                        {
                            var resolved = shape.WithBidiDirection(odd, null, preceding, following);
                            if (!ReferenceEquals(resolved, shape))
                            {
                                var delta = resolved.Advance - shape.Advance;
                                text.Fragments[part.Index] = fragment with { Shaped = resolved, Width = fragment.Width + delta };
                                _parts[id] = part with { Width = part.Width + delta };
                                part.Line.RightEdge += delta;
                            }
                            break;
                        }
                        pieces ??= splits.Add(text, part.Index);
                        var value = fragment.Text[charStart..utf16];
                        var pieceShape = shape.WithBidiDirection(odd, value, preceding, following);
                        var piece = fragment with { Text = value, Shaped = pieceShape, Width = pieceShape.Advance };
                        var advance = piece.Width + (i == part.Stop ? part.Width - shape.Advance : 0);
                        var slice = part with { Start = start, Stop = i, Pieces = pieces, Piece = pieces.Count, Width = advance };
                        if (pieces.Count == 0)
                        {
                            _parts[id] = slice;
                        }
                        else
                        {
                            CollectionsMarshal.AsSpan(_owners)[start..i].Fill(_parts.Count);
                            _parts.Add(slice);
                        }
                        pieces.Add(piece);
                        width += piece.Width;
                        charStart = utf16;
                        start = i;
                    }
                    level = next;
                    if (i < part.Stop)
                    {
                        utf16 += (_scalars[i] & 0x1f_ffff) >= 0x10000 ? 2 : 1;
                    }
                }
                if (pieces is not null)
                {
                    part.Line.RightEdge += width - shape.Advance;
                }
            }
        }
    }
}
