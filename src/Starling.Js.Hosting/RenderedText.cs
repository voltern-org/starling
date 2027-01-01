// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Bindings;
using Starling.Dom;

namespace Starling.Js.Hosting;

/// <summary>The <c>innerText</c> and <c>outerText</c> getters of HTML §3.2.7.
/// A null host means nothing is rendered.</summary>
public static class RenderedText
{
    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    /// <summary>The rendered text of <paramref name="element"/>'s children, or its
    /// descendant text content when the element is not being rendered.</summary>
    public static string Get(ILayoutHost? host, Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (host is null || !element.IsConnected)
        {
            return element.TextContent;
        }

        var walker = new Walker(host);
        if (walker.IsInSkippedContents(element))
        {
            return string.Empty;
        }

        if (!walker.IsBeingRendered(element))
        {
            return element.TextContent;
        }

        walker.Children(element, walker.Style(element));
        return walker.Finish();
    }

    /// <summary>The rendered text of the part of the page <paramref name="range"/> selects, as
    /// <c>Selection.toString()</c> and copy give it: the <c>innerText</c> algorithm over the nodes the range
    /// intersects, with its boundary text nodes cut at its offsets, skipping <c>user-select: none</c>
    /// content. Without a host, or when nothing around the range is rendered, it is the range's text.</summary>
    public static string Get(ILayoutHost? host, DomRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (range.Collapsed)
        {
            return string.Empty;
        }

        var common = range.CommonAncestorContainer;
        var element = common as Element ?? common.ParentElement;
        if (host is null || element is null || !element.IsConnected)
        {
            return range.Stringify();
        }

        var walker = new Walker(host) { Range = range };
        if (!walker.IsBeingRendered(element))
        {
            return range.Stringify();
        }

        walker.Children(element, walker.Style(element));
        return walker.Finish();
    }

    private enum WhiteSpace
    {
        Collapse,
        PreserveBreaks,
        Preserve,
    }

    private readonly record struct BoxStyle(
        string Display,
        bool Visible,
        WhiteSpace WhiteSpace,
        string TextTransform,
        bool Blockified,
        bool SkipsContents)
    {
        public bool IsFlexOrGrid => Display is "flex" or "inline-flex" or "grid" or "inline-grid" or "grid-lanes" or "inline-grid-lanes";

        public bool IsTableInternal => Display is "table" or "inline-table" or "table-row-group" or "table-header-group"
            or "table-footer-group" or "table-row" or "table-column" or "table-column-group";
    }

    private sealed class Walker(ILayoutHost host)
    {
        private readonly Dictionary<Element, BoxStyle> _styles = [];
        private readonly List<(string? Text, int Breaks)> _items = [];
        private readonly StringBuilder _text = new();
        private readonly Stack<(bool LineStart, bool PendingSpace)> _contexts = new();
        private bool _lineStart = true;
        private bool _pendingSpace;

        // The range whose part of the page the walk reads, or null for a whole element.
        public DomRange? Range { get; init; }

        // The UA sheet hides options or shows them inline to fake a closed select. HTML
        // §3.2.7 step 3 gives option and optgroup block boxes, so those values are not used here.
        public BoxStyle Style(Element element)
        {
            if (_styles.TryGetValue(element, out var style))
            {
                return style;
            }

            var display = host.GetComputedProperty(element, "display");
            if (display.Length == 0)
            {
                display = "inline";
            }

            if (display is "none" or "inline" && element.Namespace == Element.HtmlNamespace && element.LocalName is "option" or "optgroup")
            {
                display = "block";
            }

            var visibility = host.GetComputedProperty(element, "visibility");
            var floated = host.GetComputedProperty(element, "float") is not ("" or "none");
            var position = host.GetComputedProperty(element, "position");
            var skipsContents = host.GetComputedProperty(element, "content-visibility") == "hidden"
                && ContentVisibility.Applies(element, display);
            style = new BoxStyle(
                display,
                visibility is "" or "visible",
                ParseWhiteSpace(element),
                host.GetComputedProperty(element, "text-transform"),
                floated || position is "absolute" or "fixed",
                skipsContents);
            _styles[element] = style;
            return style;
        }

        public bool IsInSkippedContents(Element element)
        {
            for (var ancestor = Parent(element); ancestor is not null; ancestor = Parent(ancestor))
            {
                if (Style(ancestor).SkipsContents)
                {
                    return true;
                }
            }

            return false;
        }

        private WhiteSpace ParseWhiteSpace(Element element)
        {
            var collapse = Range is null ? host.GetComputedProperty(element, "white-space-collapse") : string.Empty;
            return (collapse.Length == 0 ? host.GetComputedProperty(element, "white-space") : collapse) switch
            {
                "preserve" or "pre" or "pre-wrap" or "break-spaces" => WhiteSpace.Preserve,
                "preserve-breaks" or "pre-line" => WhiteSpace.PreserveBreaks,
                _ => WhiteSpace.Collapse,
            };
        }

        public bool IsBeingRendered(Element element)
        {
            Node child = element;
            for (var current = element; current is not null; current = Parent(current))
            {
                if (Style(current).Display == "none")
                {
                    return false;
                }

                if (!ReferenceEquals(current, element) && !RendersChild(current, child))
                {
                    return false;
                }

                child = current;
            }

            return true;
        }

        private static Element? Parent(Element element) => element.ParentNode switch
        {
            ShadowRoot shadow => shadow.Host,
            var parent => parent as Element,
        };

        // Whether the box of parent contains a box for child at all, for the
        // elements whose children CSS display alone does not settle.
        private static bool RendersChild(Element parent, Node child)
        {
            // A light child of a shadow host renders only through a slot. Text children
            // are treated as unassigned.
            if (parent.ShadowRoot is not null && ReferenceEquals(child.ParentNode, parent)
                && (child is not Element light || ReferenceEquals(FlatTree.InheritanceParent(light), parent)))
            {
                return false;
            }

            if (parent.Namespace == SvgNamespace)
            {
                return parent.LocalName == "foreignObject" || child switch
                {
                    Text => parent.LocalName is "text" or "tspan" or "textPath",
                    Element { Namespace: SvgNamespace } svgChild => SvgRendersChildren(parent) && svgChild.LocalName != "defs",
                    _ => false,
                };
            }

            if (parent.Namespace != Element.HtmlNamespace)
            {
                return true;
            }

            return parent.LocalName switch
            {
                "canvas" or "video" or "audio" or "iframe" or "object" or "embed" or "img" or "input" or "textarea"
                    or "meter" or "progress" or "noscript" or "template" or "br" => false,
                // A customizable select renders the elements the parser keeps inside it.
                "select" => child is Element,
                "optgroup" => child is Element and not Element { Namespace: Element.HtmlNamespace, LocalName: "optgroup" },
                "details" => parent.HasAttribute("open") || ReferenceEquals(child, FirstSummary(parent)),
                _ => true,
            };
        }

        private static bool SvgRendersChildren(Element element) =>
            element.LocalName is "svg" or "g" or "a" or "switch" or "text" or "tspan" or "textPath";

        private static Element? FirstSummary(Element details)
        {
            foreach (var child in details.ChildNodes)
            {
                if (child is Element { Namespace: Element.HtmlNamespace, LocalName: "summary" } summary)
                {
                    return summary;
                }
            }

            return null;
        }

        public void Children(Element parent, BoxStyle parentStyle)
        {
            if (parentStyle.SkipsContents)
            {
                return;
            }

            foreach (var child in parent.ChildNodes)
            {
                if (!RendersChild(parent, child) || (Range is { } range && !range.IntersectsNode(child)))
                {
                    continue;
                }

                switch (child)
                {
                    case Text text:
                        TextNode(parent, text, parentStyle);
                        break;
                    case Element element:
                        ElementNode(element, parentStyle);
                        break;
                }
            }
        }

        private void TextNode(Element parent, Text text, BoxStyle style)
        {
            if (!style.Visible || text.Data.Length == 0)
            {
                return;
            }

            if (style.IsTableInternal && text.Data.AsSpan().IndexOfAnyExcept(" \t\n\r\f") < 0)
            {
                return;
            }

            // A text run in a flex or grid container is wrapped in an anonymous block item.
            if (style.IsFlexOrGrid)
            {
                LineBoundary();
            }

            var data = Range is null ? host.GetPseudoTransformedText(text) : null;
            data ??= Transform(parent, text, style);
            for (var i = 0; i < data.Length; i++)
            {
                var c = data[i];
                if (c is '\r' or '\n')
                {
                    if (c == '\r' && i + 1 < data.Length && data[i + 1] == '\n')
                    {
                        i++;
                    }

                    if (style.WhiteSpace == WhiteSpace.Collapse)
                    {
                        CollapsibleSpace();
                    }
                    else
                    {
                        LineBoundary();
                        Append("\n");
                    }
                }
                else if (c is ' ' or '\t' && style.WhiteSpace != WhiteSpace.Preserve)
                {
                    CollapsibleSpace();
                }
                else
                {
                    Content(c);
                }
            }

            if (style.IsFlexOrGrid)
            {
                LineBoundary();
            }
        }

        // The part of the text node's data that the range selects.
        private string Selected(Text text)
        {
            if (Range is not { } range)
            {
                return text.Data;
            }

            var start = ReferenceEquals(range.StartContainer, text) ? range.StartOffset : 0;
            var end = ReferenceEquals(range.EndContainer, text) ? range.EndOffset : text.Data.Length;
            return start < end ? text.Data[start..end] : string.Empty;
        }

        private void ElementNode(Element element, BoxStyle parentStyle)
        {
            var style = Style(element);
            if (style.Display == "none" || style.SkipsContents
                || (Range is not null && host.GetComputedProperty(element, "user-select") == "none"))
            {
                return;
            }

            var isHtml = element.Namespace == Element.HtmlNamespace;
            if (isHtml && element.LocalName == "br")
            {
                LineBoundary();
                if (style.Visible)
                {
                    Append("\n");
                }

                return;
            }

            if (style.Display == "contents")
            {
                Children(element, style);
                return;
            }

            var display = style.Display;
            var blockLevel = style.Blockified || parentStyle.IsFlexOrGrid
                || display is "block" or "list-item" or "flex" or "grid" or "table" or "flow-root" or "table-caption";
            var tablePart = display is "table-cell" or "table-row";
            var atomic = !blockLevel && !tablePart
                && (display is "inline-block" or "inline-flex" or "inline-grid" or "inline-grid-lanes" or "inline-table" or "inline-flow-root"
                    || (isHtml && element.LocalName is "img" or "input" or "textarea" or "canvas" or "video" or "audio"
                        or "iframe" or "object" or "embed" or "meter" or "progress" or "select" or "button")
                    || (element.Namespace == SvgNamespace && element.LocalName == "svg"));
            var breaks = isHtml && element.LocalName == "p" ? 2 : blockLevel ? 1 : 0;

            if (blockLevel || tablePart)
            {
                LineBoundary();
            }
            else if (atomic)
            {
                EnterAtomic();
            }

            if (breaks > 0 && style.Visible)
            {
                RequiredBreak(breaks);
            }

            Children(element, style);

            if (blockLevel || tablePart)
            {
                LineBoundary();
            }
            else if (atomic)
            {
                LeaveAtomic();
            }

            if (style.Visible)
            {
                if (display == "table-cell" && !IsLastCell(element))
                {
                    Append("\t");
                }
                else if (display == "table-row" && !IsLastRow(element))
                {
                    Append("\n");
                }

                if (breaks > 0)
                {
                    RequiredBreak(breaks);
                }
            }
        }

        private bool IsLastCell(Element cell)
        {
            for (var next = cell.NextSibling; next is not null; next = next.NextSibling)
            {
                if (next is Element sibling && Style(sibling).Display == "table-cell")
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsLastRow(Element row)
        {
            var table = row.ParentElement;
            if (table is not null && Style(table).Display is "table-row-group" or "table-header-group" or "table-footer-group")
            {
                table = table.ParentElement;
            }

            if (table is null || Style(table).Display is not ("table" or "inline-table"))
            {
                return NextRow(row.NextSibling) is null;
            }

            var seen = false;
            foreach (var child in table.ChildNodes)
            {
                if (child is not Element element)
                {
                    continue;
                }

                var display = Style(element).Display;
                if (display == "table-row")
                {
                    if (seen)
                    {
                        return false;
                    }

                    seen = ReferenceEquals(element, row);
                }
                else if (display is "table-row-group" or "table-header-group" or "table-footer-group")
                {
                    for (var candidate = NextRow(element.FirstChild); candidate is not null; candidate = NextRow(candidate.NextSibling))
                    {
                        if (seen)
                        {
                            return false;
                        }

                        seen = ReferenceEquals(candidate, row);
                    }
                }
            }

            return true;
        }

        private Element? NextRow(Node? from)
        {
            for (var node = from; node is not null; node = node.NextSibling)
            {
                if (node is Element element && Style(element).Display == "table-row")
                {
                    return element;
                }
            }

            return null;
        }

        private string Transform(Element parent, Text text, BoxStyle style)
        {
            var transform = style.TextTransform;
            var segments = style.WhiteSpace == WhiteSpace.Collapse && text.Data.AsSpan().ContainsAny('\r', '\n');
            if (transform is "none" or "" && !segments)
            {
                return Selected(text);
            }

            var mode = TransformMode.None;
            foreach (var part in transform.AsSpan().Split(' '))
            {
                mode |= CharacterTransform.Keyword(transform.AsSpan(part));
            }
            if (segments)
            {
                mode |= TransformMode.SegmentBreaks;
                if (text.Data[0] is ' ' or '\t' or '\r' or '\n')
                {
                    mode |= AdjacentContext(text, before: true, segment: true);
                }
                if (text.Data[^1] is ' ' or '\t' or '\r' or '\n')
                {
                    mode |= AdjacentContext(text, before: false, segment: true);
                }
            }
            if ((mode & TransformMode.FullWidth) != 0 && style.WhiteSpace != WhiteSpace.Preserve)
            {
                mode |= TransformMode.CollapseSpaces;
                if (style.WhiteSpace == WhiteSpace.PreserveBreaks)
                {
                    mode |= TransformMode.PreserveBreaks;
                }
            }
            if ((mode & TransformMode.Case) != 0)
            {
                mode |= CharacterTransform.Language(parent);
                if ((mode & TransformMode.Case) == TransformMode.Capitalize || text.Data.Contains('Σ') || text.Data.Contains('ή'))
                {
                    mode |= AdjacentContext(text, before: true);
                    if (text.Data.Contains('Σ') || text.Data.Contains('ή'))
                    {
                        mode |= AdjacentContext(text, before: false);
                    }
                }
            }

            if (Range is not { } range)
            {
                return CharacterTransform.Apply(text.Data, mode);
            }

            var start = ReferenceEquals(range.StartContainer, text) ? range.StartOffset : 0;
            var end = ReferenceEquals(range.EndContainer, text) ? range.EndOffset : text.Data.Length;
            if (start >= end)
            {
                return string.Empty;
            }
            if (start == 0 && end == text.Data.Length)
            {
                return CharacterTransform.Apply(text.Data, mode);
            }

            // Select in source coordinates after transforming the whole node.
            // A selection of one letter from a longer identifier does not
            // qualify that identifier for math-auto.
            var offsets = new List<int>(text.Data.Length);
            var rendered = CharacterTransform.Apply(text.Data, mode, offsets);
            var from = 0;
            while (from < offsets.Count && offsets[from] < start)
            {
                from++;
            }
            var to = from;
            while (to < offsets.Count && offsets[to] < end)
            {
                to++;
            }
            return rendered[from..to];
        }

        private TransformMode AdjacentContext(Text text, bool before, bool segment = false)
        {
            Node? current = text;
            while (current is not null)
            {
                var next = before ? current.PreviousSibling : current.NextSibling;
                if (next is null)
                {
                    if (current.ParentElement is not { } parent || Style(parent).Display is not ("inline" or "contents"))
                    {
                        break;
                    }
                    current = parent;
                    continue;
                }
                current = next;
                while (current is Element element)
                {
                    var style = Style(element);
                    if (style.Display == "none" || style.Blockified)
                    {
                        break;
                    }
                    if (style.Display is not ("inline" or "contents") || element.LocalName == "br")
                    {
                        return TransformMode.None;
                    }
                    var child = before ? element.LastChild : element.FirstChild;
                    if (child is null)
                    {
                        break;
                    }
                    current = child;
                }
                if (current is Text { Data.Length: > 0 } adjacent)
                {
                    return segment ? CharacterTransform.SegmentContext(adjacent.Data, before)
                        : CharacterTransform.Context(adjacent.Data, before);
                }
            }
            return TransformMode.None;
        }

        private void CollapsibleSpace()
        {
            if (!_lineStart)
            {
                _pendingSpace = true;
            }
        }

        private void Content(char c)
        {
            FlushSpace();
            _lineStart = false;
            _text.Append(c);
        }

        private void FlushSpace()
        {
            if (_pendingSpace)
            {
                _text.Append(' ');
                _pendingSpace = false;
            }
        }

        // A collapsible space at the end of a line is removed, and so is one at the start.
        private void LineBoundary()
        {
            _pendingSpace = false;
            _lineStart = true;
        }

        private void Append(string literal)
        {
            _text.Append(literal);
        }

        // An atomic inline is content on the outer line; its contents start a line of their own.
        private void EnterAtomic()
        {
            FlushSpace();
            _contexts.Push((false, false));
            _lineStart = true;
        }

        private void LeaveAtomic()
        {
            (_lineStart, _pendingSpace) = _contexts.Pop();
        }

        private void RequiredBreak(int count)
        {
            FlushText();
            _items.Add((null, count));
        }

        private void FlushText()
        {
            if (_text.Length > 0)
            {
                _items.Add((_text.ToString(), 0));
                _text.Clear();
            }
        }

        public string Finish()
        {
            FlushText();
            var start = 0;
            var end = _items.Count;
            while (start < end && _items[start].Text is null)
            {
                start++;
            }

            while (end > start && _items[end - 1].Text is null)
            {
                end--;
            }

            var result = new StringBuilder();
            var breaks = 0;
            for (var i = start; i < end; i++)
            {
                var (text, count) = _items[i];
                if (text is null)
                {
                    breaks = Math.Max(breaks, count);
                    continue;
                }

                result.Append('\n', breaks);
                breaks = 0;
                result.Append(text);
            }

            return result.ToString();
        }
    }
}
