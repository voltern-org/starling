// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

public static class DocumentFactories
{
    extension(Document document)
    {
        public Element CreateNamedElement(string localName)
        {
            if (!IsValidName(localName))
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
            ValidateQualifiedName(ns, name);
            return document.CreateElementNS(ns, name);
        }

        public AttrNode CreateNamedAttribute(string name)
        {
            if (name.Length == 0)
            {
                throw DomException.Create("InvalidCharacterError", "The attribute name must not be empty.");
            }

            return document.CreateAttribute(document.IsHtml ? name.ToLowerInvariant() : name);
        }

        public AttrNode CreateQualifiedAttribute(string? ns, string name)
        {
            ValidateQualifiedName(ns, name);
            return document.CreateAttributeNS(ns, name);
        }

        public CData CreateCDATASection(string data)
        {
            if (data.Contains("]]>", StringComparison.Ordinal))
            {
                throw DomException.Create("InvalidCharacterError", "CDATA section data must not contain ']]>'");
            }

            return document.CreateCDataSection(data);
        }

        public Node AdoptNode(Node node)
        {
            if (node is ShadowRoot)
            {
                throw DomException.Create("HierarchyRequestError", "A shadow root cannot be adopted.");
            }

            // The node may come from a document of another realm or without one.
            using var oldDocumentReactions = new CustomElementReactionScope(node);
            using var reactions = new CustomElementReactionScope(document);
            node.RemoveFromParent();
            if (node is not Document)
            {
                node.SetOwnerDocumentRecursive(document);
            }

            return node;
        }
    }

    extension(Node node)
    {
        public Node CloneNode(bool deep) => deep ? NodeClone.Deep(node) : NodeClone.Shallow(node);
    }

    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";
    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";
    private static bool IsNameStart(char c) => c >= 0x80 || char.IsAsciiLetter(c) || c == '_' || c == ':';
    private static bool IsNameChar(char c) =>
        IsNameStart(c) || char.IsAsciiDigit(c) || c is '-' or '.' or '}' or '<';
    private static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name) || !IsNameStart(name[0]))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            if (!IsNameChar(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidQName(string qname, out string? prefix)
    {
        prefix = null;
        if (string.IsNullOrEmpty(qname))
        {
            return false;
        }

        var colon = qname.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return IsValidName(qname);
        }
        // An empty prefix (":local") or empty local part ("prefix:") is invalid.
        if (colon == 0 || colon == qname.Length - 1)
        {
            return false;
        }
        // A prefix can start with a digit; the local name cannot.
        var prefixPart = qname.AsSpan(0, colon);
        var localPart = qname.AsSpan(colon + 1);
        foreach (var c in prefixPart)
        {
            if (!IsNameChar(c))
            {
                return false;
            }
        }

        if (!IsNameStart(localPart[0]))
        {
            return false;
        }

        for (var i = 1; i < localPart.Length; i++)
        {
            if (!IsNameChar(localPart[i]))
            {
                return false;
            }
        }

        prefix = prefixPart.ToString();
        return true;
    }

    private static void ValidateQualifiedName(string? ns, string qname)
    {
        if (!IsValidQName(qname, out var prefix))
        {
            throw DomException.Create("InvalidCharacterError", $"'{qname}' is not a valid qualified name");
        }

        var nsOrNull = string.IsNullOrEmpty(ns) ? null : ns;
        if (prefix is not null && nsOrNull is null)
        {
            throw DomException.Create("NamespaceError", "a prefix requires a non-null namespace");
        }

        if (prefix == "xml" && nsOrNull != XmlNamespace)
        {
            throw DomException.Create("NamespaceError", "the 'xml' prefix requires the XML namespace");
        }

        var isXmlns = qname == "xmlns" || prefix == "xmlns";
        if (isXmlns != (nsOrNull == XmlnsNamespace))
        {
            throw DomException.Create("NamespaceError", "the xmlns name/namespace must match");
        }
    }
}
