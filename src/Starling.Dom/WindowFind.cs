// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Dom.Editing;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>The search options of <see cref="WindowFind"/>.</summary>
public readonly record struct WindowFindOptions(bool CaseSensitive, bool Backwards, bool WrapAround);

/// <summary>The nonstandard <c>window.find()</c>. No specification defines it, so nothing here is a
/// conformance requirement. It searches the text of the document from the selection, selects the match and
/// returns whether one was found, as Chrome and Firefox do. As in Firefox, selecting the match counts as a
/// selection that the user starts: the selection is emptied and <c>selectstart</c> fires at the node where
/// the match starts. A listener may call <c>find()</c> again. Nothing here limits that nesting: the script
/// engine refuses to enter a listener past its call depth or its stack, with a <c>RangeError</c>, as for any
/// other call from native code.</summary>
public static class WindowFind
{
    /// <summary>Selects the next occurrence of <paramref name="text"/> in <paramref name="document"/>. Returns
    /// false when <paramref name="text"/> is empty or does not occur. A match that a <c>selectstart</c> listener
    /// cancels is not selected, and the result is still true.</summary>
    public static bool Find(Document document, string text, WindowFindOptions options, Action<EventTarget, Event> dispatch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (text.Length == 0 || (document.Body ?? document.DocumentElement) is not { } root)
        {
            return false;
        }

        var selection = document.Selection;
        var content = SearchText.Of(root);
        if (content.Match(text, selection.Range, options) is not var (start, end))
        {
            return false;
        }

        // A live range, so that it follows the changes a selectstart listener makes to the document.
        var match = new DomRange(document);
        match.SetStart(start.Node, start.Offset);
        match.SetEnd(end.Node, end.Offset);
        selection.RemoveAllRanges();
        if (!selection.FireSelectStart(match.StartContainer, dispatch))
        {
            return true;
        }

        selection.RemoveAllRanges();
        selection.AddRange(match);
        return true;
    }

    // The text nodes under a root that render, joined into one string. A line feed separates the text of
    // different blocks and of the two sides of a line break, so that no match crosses them.
    private sealed class SearchText
    {
        private readonly List<(Text Node, int Start)> _chunks = [];
        private readonly StringBuilder _text = new();

        public static SearchText Of(Element root)
        {
            var content = new SearchText();
            content.Collect(root);
            return content;
        }

        // Walks without recursion, so the depth of the tree costs no stack.
        private void Collect(Element root)
        {
            var node = root.FirstChild;
            while (node is not null)
            {
                switch (node)
                {
                    case Text { Length: > 0 } text:
                        _chunks.Add((text, _text.Length));
                        _text.Append(text.Data);
                        break;
                    case Element { LocalName: "br", Namespace: Element.HtmlNamespace }:
                        _text.Append('\n');
                        break;
                    case Element element when EditingElements.IsRendered(element) && !HoldsAValue(element):
                        var block = EditingElements.IsBlock(element);
                        if (block)
                        {
                            _text.Append('\n');
                        }

                        if (element.FirstChild is { } first)
                        {
                            node = first;
                            continue;
                        }

                        if (block)
                        {
                            _text.Append('\n');
                        }

                        break;
                }

                // The walk entered every ancestor below the root, so each one that ends here ends its block.
                while (node.NextSibling is null)
                {
                    if (node.ParentNode is not Element parent || ReferenceEquals(parent, root))
                    {
                        return;
                    }

                    if (EditingElements.IsBlock(parent))
                    {
                        _text.Append('\n');
                    }

                    node = parent;
                }

                node = node.NextSibling;
            }
        }

        // The child text of these controls is a default value or option labels, not text of the page.
        private static bool HoldsAValue(Element element)
            => element.Namespace == Element.HtmlNamespace && element.LocalName is "textarea" or "select";

        public (DomPoint Start, DomPoint End)? Match(string needle, DomRange? from, WindowFindOptions options)
        {
            var haystack = _text.ToString();
            var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            int index;
            if (options.Backwards)
            {
                var before = from is null ? haystack.Length : IndexOf(new DomPoint(from.StartContainer, from.StartOffset));
                index = haystack.AsSpan(0, before).LastIndexOf(needle, comparison);
                if (index < 0 && options.WrapAround)
                {
                    index = haystack.LastIndexOf(needle, comparison);
                }
            }
            else
            {
                var after = from is null ? 0 : IndexOf(new DomPoint(from.EndContainer, from.EndOffset));
                index = haystack.IndexOf(needle, after, comparison);
                if (index < 0 && options.WrapAround)
                {
                    index = haystack.IndexOf(needle, comparison);
                }
            }

            return index >= 0 && PointAt(index, atEnd: false) is { } start && PointAt(index + needle.Length, atEnd: true) is { } end
                ? (start, end)
                : null;
        }

        // The index in the joined string of the first text at or after a boundary point.
        private int IndexOf(DomPoint point)
        {
            foreach (var (node, start) in _chunks)
            {
                if (ReferenceEquals(node, point.Node))
                {
                    return start + Math.Min(point.Offset, node.Length);
                }

                if (DomPoint.Compare(new DomPoint(node, 0), point) >= 0)
                {
                    return start;
                }
            }

            return _text.Length;
        }

        // The boundary point of an index of the joined string: in the text node that holds the character after
        // it, or before it for the end of a match. Null when that character is a separator.
        private DomPoint? PointAt(int index, bool atEnd)
        {
            var character = atEnd ? index - 1 : index;
            foreach (var (node, start) in _chunks)
            {
                if (character >= start && character < start + node.Length)
                {
                    return new DomPoint(node, index - start);
                }
            }

            return null;
        }
    }
}
