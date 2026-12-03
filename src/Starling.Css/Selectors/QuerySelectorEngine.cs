// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Css.Selectors;

/// <summary>DOM selector queries use the same parser and matcher as the cascade.
/// Invalid selectors raise a <see cref="DomException"/> named SyntaxError.</summary>
public static class QuerySelectorEngine
{
    extension(Node root)
    {
        public Element? QuerySelector(string selector) => root.QuerySelectorAll(selector).FirstOrDefault();

        public IEnumerable<Element> QuerySelectorAll(string selector)
        {
            var list = Parse(selector);
            var ctx = ContextFor(root);
            foreach (var e in root.DescendantElements())
            {
                if (SelectorMatcher.Matches(list, e, ctx))
                {
                    yield return e;
                }
            }
        }
    }

    extension(Element element)
    {
        public bool Matches(string selector)
            => SelectorMatcher.Matches(Parse(selector), element, ContextFor(element));

        /// <summary>
        /// Nearest inclusive ancestor of <paramref name="element"/> matching
        /// <paramref name="selector"/>, or <c>null</c> (<c>Element.closest</c>).
        /// </summary>
        public Element? Closest(string selector)
        {
            var list = Parse(selector);
            var ctx = ContextFor(element);
            for (Node? n = element; n is not null; n = n.ParentNode)
            {
                if (n is Element e && SelectorMatcher.Matches(list, e, ctx))
                {
                    return e;
                }
            }

            return null;
        }
    }

    private static SelectorMatchContext ContextFor(Node root)
        => root is Element scope
            ? new SelectorMatchContext { ScopeElement = scope }
            : SelectorMatchContext.Default;

    private static SelectorList Parse(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            throw DomException.Create("SyntaxError", "The selector is empty.");
        }

        SelectorList list;
        try
        {
            list = SelectorParser.ParseSelectorList(raw);
        }
        catch (FormatException ex)
        {
            throw DomException.Create("SyntaxError", $"'{raw}' is not a valid selector: {ex.Message}");
        }

        if (list.Selectors.Count == 0)
        {
            throw DomException.Create("SyntaxError", $"'{raw}' is not a valid selector.");
        }

        return list;
    }
}
