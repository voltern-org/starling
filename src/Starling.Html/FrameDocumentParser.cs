// SPDX-License-Identifier: Apache-2.0
using System.Xml;
using Starling.Dom;
using Starling.Dom.Svg;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

public static class FrameDocumentParser
{
    /// <summary>Parses the value of an iframe's <c>srcdoc</c> attribute as its document,
    /// restricted by <paramref name="sandboxingFlags"/>.</summary>
    public static Document ParseIframeSrcdoc(string srcdoc, SandboxingFlagSet sandboxingFlags)
    {
        var document = HtmlTreeBuilder.ParseIframeSrcdoc(srcdoc, scriptingEnabled: !sandboxingFlags.Has(SandboxingFlag.Scripts));
        document.ApplySandboxingFlags(sandboxingFlags);
        document.CharacterSet = "UTF-8";
        return document;
    }

    /// <summary>Parses <paramref name="body"/> as a namespace-aware XML
    /// document. A well-formedness error gives a document whose only child is a
    /// <c>parsererror</c> element.</summary>
    public static Document ParseXml(string body) => ParseXml(body, disableScripts: false);

    internal static Document ParseXml(string body, bool disableScripts)
    {
        if (ParseWellFormedXml(body, disableScripts) is { } parsed)
        {
            return parsed;
        }

        var doc = new Document { IsHtml = false };
        doc.AppendChild(doc.CreateElementNS("http://www.mozilla.org/newlayout/xml/parsererror.xml", "parsererror"));
        return doc;
    }

    /// <summary>Parses <paramref name="body"/> as a namespace-aware XML document, or returns null
    /// when it is not well-formed.</summary>
    public static Document? ParseWellFormedXml(string body) => ParseWellFormedXml(body, disableScripts: false);

    private static Document? ParseWellFormedXml(string body, bool disableScripts)
    {
        var doc = new Document { IsHtml = false };
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Parse,
                XmlResolver = HtmlEntityResolver.Instance,
            };
            using var input = new StringReader(body);
            using var reader = XmlReader.Create(input, settings);
            ReadTree(reader, doc, disableScripts, contextual: false);
            return doc;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    // HTML §14.4. Bind DOM strings directly. Inserting them into a synthetic
    // start tag would let the XML reader normalize whitespace and expand entities.
    internal static DocumentFragment ParseXmlFragment(Element context, string markup, bool runScripts, bool contextual, ShadowRoot? shadow)
    {
        var fragment = context.OwnerDocument!.CreateDocumentFragment();
        var names = new NameTable();
        var namespaces = new XmlNamespaceManager(names);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (Element? element = context; element is not null; element = element.ParentElement)
        {
            if (element.NamespaceURI is { } uri)
            {
                Declare(element.Prefix ?? "", uri);
            }
            if (!element.HasAttributes())
            {
                continue;
            }
            foreach (var attr in element.Attributes)
            {
                if (attr.Namespace == "http://www.w3.org/2000/xmlns/")
                {
                    Declare(attr.Prefix is null ? "" : attr.LocalName, attr.Value);
                }
            }
        }

        var parser = new XmlParserContext(names, namespaces, null, XmlSpace.None);
        var settings = new XmlReaderSettings
        {
            NameTable = names,
            ConformanceLevel = ConformanceLevel.Fragment,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        try
        {
            using var input = new StringReader(markup);
            using var reader = XmlReader.Create(input, settings, parser);
            ReadTree(reader, fragment, disableScripts: !runScripts, contextual,
                CustomElementRegistries.ForParser((Node?)shadow ?? context));
            CustomElementRegistries.QueueFragmentUpgrades(fragment);
            return fragment;
        }
        catch (XmlException)
        {
            throw DomException.Create("SyntaxError", "The markup is not a well-formed XML fragment.");
        }

        void Declare(string prefix, string value)
        {
            // Empty declarations still shadow ancestors.
            if (prefix is not ("xml" or "xmlns") && seen.Add(prefix) && value.Length != 0)
            {
                namespaces.AddNamespace(prefix, value);
            }
        }
    }

    private static void ReadTree(XmlReader reader, Node root, bool disableScripts, bool contextual,
        CustomElementRegistryMode contextRegistry = default)
    {
        Node current = root;
        var stack = new Stack<Node>();
        while (reader.Read())
        {
            var document = current as Document ?? current.OwnerDocument!;
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    // Range flattens HTML document wrappers at the fragment
                    // boundary. XmlReader still maintains their namespace scope.
                    if (contextual && current == root && reader.NamespaceURI == Element.HtmlNamespace
                        && reader.LocalName is "html" or "head" or "body")
                    {
                        if (!reader.IsEmptyElement)
                        {
                            stack.Push(current);
                        }
                        break;
                    }

                    var element = ReadElement(reader, document);
                    element.RegistryMode = element.Namespace == Element.HtmlNamespace
                        && element.HasAttributeNS(null, "customelementregistry")
                            ? CustomElementRegistryMode.KeepNull
                            : current == root ? contextRegistry : CustomElementRegistries.ForParser(current);
                    if (disableScripts && element.LocalName == "script"
                        && element.Namespace is Element.HtmlNamespace or SvgElement.SvgNamespace)
                    {
                        element.ScriptAlreadyStarted = true;
                    }
                    current.AppendChild(element);
                    if (!reader.IsEmptyElement)
                    {
                        stack.Push(current);
                        current = element is HtmlTemplateElement template ? template.Content : element;
                    }
                    break;
                case XmlNodeType.EndElement:
                    current = stack.Pop();
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    if (current is not Document)
                    {
                        current.AppendChild(document.CreateTextNode(reader.Value));
                    }
                    break;
                case XmlNodeType.CDATA:
                    current.AppendChild(document.CreateCDataSection(reader.Value));
                    break;
                case XmlNodeType.Comment:
                    current.AppendChild(document.CreateComment(reader.Value));
                    break;
                case XmlNodeType.ProcessingInstruction:
                    current.AppendChild(document.CreateProcessingInstruction(reader.Name, reader.Value));
                    break;
                case XmlNodeType.DocumentType:
                    document.AppendChild(document.CreateDocumentType(reader.Name,
                        reader.GetAttribute("PUBLIC") ?? "", reader.GetAttribute("SYSTEM") ?? ""));
                    break;
                case XmlNodeType.XmlDeclaration when root is DocumentFragment:
                    throw new XmlException("A fragment cannot contain an XML declaration.");
            }
        }
    }

    private static Element ReadElement(XmlReader reader, Document document)
    {
        var element = document.CreateElementNS(reader.NamespaceURI, reader.Name);
        if (reader.MoveToFirstAttribute())
        {
            do
            {
                if (reader.Name == "is" && reader.NamespaceURI.Length == 0 && element.IsValue is null)
                {
                    element.SetIsValue(reader.Value);
                }
                element.SetAttributeNS(reader.NamespaceURI, reader.Name, reader.Value);
            } while (reader.MoveToNextAttribute());
            reader.MoveToElement();
        }
        return element;
    }
}
