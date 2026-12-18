// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

public static class ElementTreeMembers
{
    extension(Element element)
    {
        public DocumentFragment? TemplateContent => (element as HtmlTemplateElement)?.Content;
        public AttrNode? GetAttributeNode(string name) => element.Attributes.GetNamedItem(name);
        public AttrNode? GetAttributeNodeNS(string? ns, string localName) => element.Attributes.GetNamedItemNS(ns, localName);
        public AttrNode? SetAttributeNode(AttrNode attr) => element.Attributes.SetNamedItem(attr);
        public AttrNode? SetAttributeNodeNS(AttrNode attr) => element.Attributes.SetNamedItemNS(attr);

        public AttrNode RemoveAttributeNode(AttrNode attr)
        {
            if (attr.OwnerElement != element)
            {
                throw DomException.Create("NotFoundError", "The node was not found.");
            }

            element.Attributes.RemoveNamedItemNS(attr.Namespace, attr.LocalName);
            return attr;
        }

        public bool TryAdjacentInsertionPoint(string position, out Node? parent, out Node? before)
        {
            switch (position)
            {
                case var p when p.Equals("beforebegin", StringComparison.OrdinalIgnoreCase):
                    (parent, before) = (element.ParentNode, element);
                    return true;
                case var p when p.Equals("afterbegin", StringComparison.OrdinalIgnoreCase):
                    (parent, before) = (element, element.FirstChild);
                    return true;
                case var p when p.Equals("beforeend", StringComparison.OrdinalIgnoreCase):
                    (parent, before) = (element, null);
                    return true;
                case var p when p.Equals("afterend", StringComparison.OrdinalIgnoreCase):
                    (parent, before) = (element.ParentNode, element.NextSibling);
                    return true;
                default:
                    (parent, before) = (null, null);
                    return false;
            }
        }

        public Element? InsertAdjacentElement(string position, Element child)
        {
            if (!element.TryAdjacentInsertionPoint(position, out var parent, out var before))
            {
                throw DomException.Create("SyntaxError", "Invalid adjacent insertion position.");
            }

            return (Element?)parent?.PreInsert(child, before);
        }

        public void InsertAdjacentText(string position, string data)
        {
            if (!element.TryAdjacentInsertionPoint(position, out var parent, out var before))
            {
                throw DomException.Create("SyntaxError", "Invalid adjacent insertion position.");
            }

            parent?.PreInsert((element.OwnerDocument ?? new Document()).CreateTextNode(data), before);
        }
    }
}
