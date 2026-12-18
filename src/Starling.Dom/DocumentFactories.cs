// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

public static class DocumentFactories
{
    extension(Document document)
    {
        public Element CreateNamedElement(string localName)
        {
            if (!IsValidElementName(localName))
            {
                throw DomException.Create("InvalidCharacterError", $"'{localName}' is not a valid element name");
            }

            if (document.IsHtml)
            {
                return document.CreateElement(localName);
            }

            // DOM §4.5 createElement step 4: an XHTML document also creates HTML elements.
            var ns = document.ContentType == "application/xhtml+xml" ? Element.HtmlNamespace : null;
            return document.CreateUnprefixedElement(ns, localName);
        }

        public Element CreateQualifiedElement(string? ns, string name)
        {
            ValidateQualifiedName(ns, name, NodeKind.Element);
            return document.CreateElementNS(ns, name);
        }

        public AttrNode CreateNamedAttribute(string name)
        {
            ValidateAttributeName(name);
            return document.CreateAttribute(document.IsHtml ? Starling.Common.Text.AsciiCase.Lowercase(name) : name);
        }

        public AttrNode CreateQualifiedAttribute(string? ns, string name)
        {
            ValidateQualifiedName(ns, name, NodeKind.Attribute);
            return document.CreateAttributeNS(ns, name);
        }

        public CData CreateCDATASection(string data)
        {
            if (document.IsHtml)
            {
                throw DomException.Create("NotSupportedError", "HTML documents cannot create CDATA sections.");
            }

            if (data.Contains("]]>", StringComparison.Ordinal))
            {
                throw DomException.Create("InvalidCharacterError", "CDATA section data must not contain ']]>'");
            }

            return document.CreateCDataSection(data);
        }

        public Node AdoptNode(Node node)
        {
            if (node is Document)
            {
                throw DomException.Create("NotSupportedError", "A document cannot be adopted.");
            }

            if (node is ShadowRoot)
            {
                throw DomException.Create("HierarchyRequestError", "A shadow root cannot be adopted.");
            }

            // The node may come from a document of another realm or without one.
            using var oldDocumentReactions = new CustomElementReactionScope(node);
            using var reactions = new CustomElementReactionScope(document);
            node.RemoveFromParent();
            node.SetOwnerDocumentRecursive(document);

            return node;
        }
    }

    extension(Node node)
    {
        public Node CloneNode(bool deep) => deep ? NodeClone.Deep(node) : NodeClone.Shallow(node);
    }

    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";
    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";
    private static readonly System.Buffers.SearchValues<char> InvalidPrefix = System.Buffers.SearchValues.Create("\t\n\f\r />\0");
    private static readonly System.Buffers.SearchValues<char> InvalidAttribute = System.Buffers.SearchValues.Create("\t\n\f\r /=>\0");

    internal static void ValidateAttributeName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name.ContainsAny(InvalidAttribute))
        {
            throw DomException.Create("InvalidCharacterError", $"'{name}' is not a valid attribute name.");
        }
    }

    private static bool IsValidElementName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
        {
            return false;
        }

        if (char.IsAsciiLetter(name[0]))
        {
            return !name.ContainsAny(InvalidPrefix);
        }

        if (char.IsAscii(name[0]) && name[0] is not (':' or '_'))
        {
            return false;
        }

        foreach (var c in name[1..])
        {
            if (char.IsAscii(c) && !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or ':' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    internal static void ValidateQualifiedName(string? ns, string qname, NodeKind context)
    {
        var colon = qname.IndexOf(':', StringComparison.Ordinal);
        var prefix = colon < 0 ? default : qname.AsSpan(0, colon);
        if (colon == 0 || prefix.ContainsAny(InvalidPrefix))
        {
            throw DomException.Create("InvalidCharacterError", "Invalid namespace prefix.");
        }

        var local = qname.AsSpan(colon + 1);
        if (context == NodeKind.Attribute)
        {
            ValidateAttributeName(local);
        }
        else if (!IsValidElementName(local))
        {
            throw DomException.Create("InvalidCharacterError", $"'{qname}' is not a valid qualified name");
        }

        var nsOrNull = string.IsNullOrEmpty(ns) ? null : ns;
        if (colon >= 0 && nsOrNull is null)
        {
            throw DomException.Create("NamespaceError", "a prefix requires a non-null namespace");
        }

        if (prefix is "xml" && nsOrNull != XmlNamespace)
        {
            throw DomException.Create("NamespaceError", "the 'xml' prefix requires the XML namespace");
        }

        var isXmlns = qname == "xmlns" || prefix is "xmlns";
        if (isXmlns != (nsOrNull == XmlnsNamespace))
        {
            throw DomException.Create("NamespaceError", "the xmlns name/namespace must match");
        }
    }
}
