// SPDX-License-Identifier: Apache-2.0

using Starling.Dom;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

/// <summary>The Range member that needs the HTML parser, which
/// <c>Starling.Dom</c> cannot reference.</summary>
public static class RangeFragmentParsing
{
    extension(DomRange range)
    {
        /// <summary>HTML §8.5.7 createContextualFragment: parses
        /// <paramref name="markup"/> as a fragment in the context of the start
        /// node of the range. The fragment belongs to the node document of
        /// the range and is not inserted. An XML document also gets the HTML
        /// fragment parser.</summary>
        public DocumentFragment CreateContextualFragment(string markup)
        {
            ArgumentNullException.ThrowIfNull(markup);
            var node = range.StartContainer;
            var element = node switch
            {
                Element e => e,
                Text or Comment => node.ParentElement,
                _ => null,
            };
            var document = node as Document ?? node.OwnerDocument
                ?? throw new InvalidOperationException("A boundary node of a range has a node document.");
            if (element is null
                || (document.IsHtml && element.LocalName == "html" && element.Namespace == Element.HtmlNamespace))
            {
                element = document.CreateElement("body", Element.HtmlNamespace);
            }

            return HtmlTreeBuilder.ParseFragment(markup, element, document, scriptingEnabled: false, allowDeclarativeShadowRoots: false, allowContentPatching: true);
        }
    }
}
