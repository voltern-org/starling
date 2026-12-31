// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Dom;

namespace Starling.Html;

/// <summary>DOM Parsing §5.1 <c>XMLSerializer</c>.</summary>
public sealed class DomXmlSerializer
{
    /// <summary>DOM Parsing §5.1 <c>serializeToString</c>: the XML serialization
    /// of <paramref name="root"/> with "require well-formed" false, so it never
    /// throws for content that would not round-trip.</summary>
    public string SerializeToString(Node root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return XmlMarkup.Serialize(root);
    }
}

/// <summary>DOM Parsing §5.2.1. XML fragment getters require well-formed
/// markup. The XMLSerializer interface permits other content.</summary>
internal sealed class XmlMarkup
{
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";
    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";

    private readonly StringBuilder _markup = new();
    private readonly Stack<Frame> _stack = new();
    private readonly bool _strict;
    private int _prefixIndex;

    private readonly record struct Frame(Node? Next, string? Namespace, PrefixMap Prefixes, string? EndTag);

    private XmlMarkup(bool strict) => _strict = strict;

    public static string Serialize(Node node) => Write(node, strict: false, childrenOnly: false);

    internal static string SerializeFragment(Node node, bool childrenOnly) => Write(node, strict: true, childrenOnly);

    private static string Write(Node node, bool strict, bool childrenOnly)
    {
        var serializer = new XmlMarkup(strict);
        var map = new PrefixMap();
        map.Add(XmlNamespace, "xml");
        if (childrenOnly)
        {
            var parent = node is HtmlTemplateElement template ? template.Content : node;
            for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
            {
                serializer.SerializeSubtree(child, map);
            }
        }
        else
        {
            serializer.SerializeSubtree(node, map);
        }
        return serializer._markup.ToString();
    }

    // Hold one frame per ancestor, independent of the number of siblings.
    private void SerializeSubtree(Node node, PrefixMap map)
    {
        _prefixIndex = 1;
        _stack.Push(new(node, null, map, null));
        while (_stack.TryPop(out var frame))
        {
            if (frame.Next is not { } next)
            {
                if (frame.EndTag is { } name)
                {
                    _markup.Append("</").Append(name).Append('>');
                }
                continue;
            }
            if (next != node && (next.NextSibling is not null || frame.EndTag is not null))
            {
                _stack.Push(frame with { Next = next.NextSibling });
            }
            switch (next)
            {
                case Element element:
                    SerializeElement(element, frame.Namespace, frame.Prefixes);
                    break;
                case Document or DocumentFragment:
                    _stack.Push(new(next.FirstChild, frame.Namespace, frame.Prefixes, null));
                    break;
                case DocumentType doctype:
                    SerializeDoctype(doctype);
                    break;
                case Comment comment:
                    Validate(comment.Data, XmlTokenKind.Comment);
                    _markup.Append("<!--").Append(comment.Data).Append("-->");
                    break;
                case CData cdata:
                    Validate(cdata.Data, XmlTokenKind.CData);
                    _markup.Append("<![CDATA[").Append(cdata.Data).Append("]]>");
                    break;
                case ProcessingInstruction instruction:
                    Validate(instruction.Target, XmlTokenKind.NCName);
                    if (_strict && instruction.Target.Equals("xml", StringComparison.OrdinalIgnoreCase))
                    {
                        throw InvalidMarkup();
                    }
                    Validate(instruction.Data, XmlTokenKind.ProcessingInstruction);
                    _markup.Append("<?").Append(instruction.Target).Append(' ').Append(instruction.Data).Append("?>");
                    break;
                case Text text:
                    Validate(text.Data, XmlTokenKind.Characters);
                    HtmlSerializer.AppendEscaped(text.Data, _markup, attribute: false, xml: true);
                    break;
            }
        }
    }

    private void Validate(string value, XmlTokenKind kind)
    {
        if (_strict && !XmlTokens.IsValid(value, kind))
        {
            throw InvalidMarkup();
        }
    }

    private static DomException InvalidMarkup() =>
        DomException.Create("InvalidStateError", "The subtree cannot be serialized as well-formed XML.");

    private void SerializeDoctype(DocumentType doctype)
    {
        _markup.Append("<!DOCTYPE ").Append(doctype.Name);
        if (doctype.PublicId.Length > 0)
        {
            _markup.Append(" PUBLIC \"").Append(doctype.PublicId).Append('"');
        }
        else if (doctype.SystemId.Length > 0)
        {
            _markup.Append(" SYSTEM");
        }

        if (doctype.SystemId.Length > 0)
        {
            _markup.Append(" \"").Append(doctype.SystemId).Append('"');
        }

        _markup.Append('>');
    }

    private void SerializeElement(Element node, string? @namespace, PrefixMap prefixMap)
    {
        Validate(node.LocalName, XmlTokenKind.NCName);
        if (_strict && node.Prefix == "xmlns")
        {
            throw InvalidMarkup();
        }

        _markup.Append('<');
        string qualifiedName;
        bool ignoreNamespaceDefinitionAttribute = false;
        bool hasAttributes = node.HasAttributes();
        var map = hasAttributes || node.Prefix is not null ? prefixMap.Copy() : prefixMap;
        var localPrefixes = hasAttributes ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
        string? localDefaultNamespace = localPrefixes is null ? null : RecordNamespaceInformation(node, map, localPrefixes);
        string? inheritedNs = @namespace;
        string? ns = node.NamespaceURI;
        if (inheritedNs == ns)
        {
            if (localDefaultNamespace is not null)
            {
                ignoreNamespaceDefinitionAttribute = true;
            }

            qualifiedName = ns == XmlNamespace ? "xml:" + node.LocalName : node.LocalName;
            _markup.Append(qualifiedName);
        }
        else
        {
            string? prefix = node.Prefix;
            string? candidatePrefix = ns is null ? null : map.Preferred(prefix, ns);
            if (prefix == "xmlns")
            {
                candidatePrefix = prefix;
            }

            if (candidatePrefix is not null)
            {
                qualifiedName = candidatePrefix + ":" + node.LocalName;
                if (localDefaultNamespace is not null && localDefaultNamespace != XmlNamespace)
                {
                    inheritedNs = localDefaultNamespace.Length == 0 ? null : localDefaultNamespace;
                }

                _markup.Append(qualifiedName);
            }
            else if (prefix is not null)
            {
                if (localPrefixes?.ContainsKey(prefix) == true)
                {
                    prefix = GeneratePrefix(map, ns);
                }
                else
                {
                    map.Add(ns, prefix);
                }

                qualifiedName = prefix + ":" + node.LocalName;
                _markup.Append(qualifiedName).Append(" xmlns:").Append(prefix).Append("=\"");
                AppendEscapedAttributeValue(ns);
                _markup.Append('"');
                if (localDefaultNamespace is not null)
                {
                    inheritedNs = localDefaultNamespace.Length == 0 ? null : localDefaultNamespace;
                }
            }
            else if (localDefaultNamespace is null || localDefaultNamespace != (ns ?? ""))
            {
                ignoreNamespaceDefinitionAttribute = true;
                qualifiedName = node.LocalName;
                inheritedNs = ns;
                _markup.Append(qualifiedName).Append(" xmlns=\"");
                AppendEscapedAttributeValue(ns);
                _markup.Append('"');
            }
            else
            {
                qualifiedName = node.LocalName;
                inheritedNs = ns;
                _markup.Append(qualifiedName);
            }
        }

        if (HtmlSerializer.NeedsRegistryAttribute(node))
        {
            _markup.Append(" customelementregistry=\"\"");
        }
        if (localPrefixes is not null)
        {
            SerializeAttributes(node, map, localPrefixes, ignoreNamespaceDefinitionAttribute);
        }
        bool html = ns == Element.HtmlNamespace;
        if (node.FirstChild is null && html && IsVoid(node.LocalName))
        {
            _markup.Append(" />");
            return;
        }

        if (node.FirstChild is null && !html)
        {
            _markup.Append("/>");
            return;
        }

        _markup.Append('>');
        var first = node is HtmlTemplateElement template ? template.Content.FirstChild : node.FirstChild;
        _stack.Push(new(first, inheritedNs, map, qualifiedName));
    }

    // DOM Parsing §5.2.1.1.1 recording the namespace information.
    private static string? RecordNamespaceInformation(Element element, PrefixMap map, Dictionary<string, string> localPrefixes)
    {
        string? defaultNamespaceAttrValue = null;
        foreach (var attr in element.Attributes)
        {
            if (IsUnnamespacedDefaultDeclaration(attr))
            {
                defaultNamespaceAttrValue = attr.Value;
                continue;
            }

            if (attr.Namespace != XmlnsNamespace)
            {
                continue;
            }

            if (attr.Prefix is null)
            {
                defaultNamespaceAttrValue = attr.Value;
                continue;
            }

            string prefixDefinition = attr.LocalName;
            string? namespaceDefinition = attr.Value;
            if (namespaceDefinition == XmlNamespace)
            {
                continue;
            }

            if (namespaceDefinition.Length == 0)
            {
                namespaceDefinition = null;
            }

            if (map.Contains(namespaceDefinition, prefixDefinition))
            {
                continue;
            }

            map.Add(namespaceDefinition, prefixDefinition);
            localPrefixes[prefixDefinition] = namespaceDefinition ?? "";
        }

        return defaultNamespaceAttrValue;
    }

    // DOM Parsing §5.2.1.1.3 the XML serialization of the attributes.
    private void SerializeAttributes(Element element, PrefixMap map, Dictionary<string, string> localPrefixes, bool ignoreNamespaceDefinitionAttribute)
    {
        var names = _strict && element.Attributes.Count > 1 ? new HashSet<(string?, string)>() : null;
        foreach (var attr in element.Attributes)
        {
            string? attributeNamespace = string.IsNullOrEmpty(attr.Namespace) ? null : attr.Namespace;
            Validate(attr.LocalName, XmlTokenKind.NCName);
            if (_strict && ((attributeNamespace is null && attr.LocalName == "xmlns")
                || names?.Add((attributeNamespace, attr.LocalName)) == false
                || (attributeNamespace == XmlnsNamespace && (attr.Value == XmlnsNamespace
                    || (attr.Prefix is not null && attr.Value.Length == 0)))))
            {
                throw InvalidMarkup();
            }
            if (ignoreNamespaceDefinitionAttribute && IsUnnamespacedDefaultDeclaration(attr))
            {
                continue;
            }

            string? candidatePrefix = null;
            if (attributeNamespace is not null)
            {
                string? prefix = attr.Prefix;
                candidatePrefix = map.Preferred(prefix, attributeNamespace);
                if (attributeNamespace == XmlnsNamespace)
                {
                    if (attr.Value == XmlNamespace
                        || (prefix is null && ignoreNamespaceDefinitionAttribute)
                        || (prefix is not null
                            && (!localPrefixes.TryGetValue(attr.LocalName, out var local) || local != attr.Value)
                            && map.Contains(attr.Value.Length == 0 ? null : attr.Value, attr.LocalName)))
                    {
                        continue;
                    }

                    if (prefix == "xmlns")
                    {
                        candidatePrefix = "xmlns";
                    }
                }
                else if (candidatePrefix is null)
                {
                    // Browsers also replace a prefix that an ancestor binds to
                    // another namespace, which the spec text does not check.
                    candidatePrefix = prefix is not null && !localPrefixes.ContainsKey(prefix) && map.NamespaceOf(prefix) is null
                        ? prefix
                        : GeneratePrefix(map, attributeNamespace);
                    if (candidatePrefix == prefix)
                    {
                        map.Add(attributeNamespace, candidatePrefix);
                    }

                    localPrefixes[candidatePrefix] = attributeNamespace;
                    _markup.Append(" xmlns:").Append(candidatePrefix).Append("=\"");
                    AppendEscapedAttributeValue(attributeNamespace);
                    _markup.Append('"');
                }
            }

            _markup.Append(' ');
            if (candidatePrefix is not null)
            {
                _markup.Append(candidatePrefix).Append(':');
            }

            _markup.Append(attr.LocalName).Append("=\"");
            AppendEscapedAttributeValue(attr.Value);
            _markup.Append('"');
        }
    }

    // An attribute named "xmlns" without a namespace, as setAttribute makes
    // it, declares the default namespace for browsers, as one in the XMLNS
    // namespace does.
    private static bool IsUnnamespacedDefaultDeclaration(AttrNode attr) =>
        attr.Prefix is null && string.IsNullOrEmpty(attr.Namespace) && attr.LocalName == "xmlns";

    // DOM Parsing §5.2.1.1.4: "generate a prefix" adds the prefix to the map.
    private string GeneratePrefix(PrefixMap map, string? newNamespace)
    {
        string generated;
        do
        {
            generated = "ns" + _prefixIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _prefixIndex++;
        } while (_strict && map.NamespaceOf(generated) is not null);

        map.Add(newNamespace, generated);
        return generated;
    }

    private void AppendEscapedAttributeValue(string? value)
    {
        if (value is not null)
        {
            Validate(value, XmlTokenKind.Characters);
            HtmlSerializer.AppendEscaped(value, _markup, attribute: true, xml: true);
        }
    }

    private static bool IsVoid(string localName) => localName is "area" or "base" or "basefont" or "bgsound" or "br"
        or "col" or "embed" or "frame" or "hr" or "img" or "input" or "keygen" or "link" or "menuitem"
        or "meta" or "param" or "source" or "track" or "wbr";

    /// <summary>DOM Parsing §5.2.1.1.2 namespace prefix map: each namespace
    /// maps to its prefixes, the most recent last. The empty string is the
    /// key of the null namespace.</summary>
    private sealed class PrefixMap
    {
        private readonly Dictionary<string, List<string>> _prefixes;

        // The namespace each prefix was most recently added for.
        private readonly Dictionary<string, string> _bindings;

        public PrefixMap()
        {
            _prefixes = new(StringComparer.Ordinal);
            _bindings = new(StringComparer.Ordinal);
        }

        private PrefixMap(Dictionary<string, List<string>> prefixes, Dictionary<string, string> bindings)
        {
            _prefixes = prefixes;
            _bindings = bindings;
        }

        public PrefixMap Copy()
        {
            var copy = new Dictionary<string, List<string>>(_prefixes.Count, StringComparer.Ordinal);
            foreach (var (key, value) in _prefixes)
            {
                copy[key] = [.. value];
            }

            return new PrefixMap(copy, new Dictionary<string, string>(_bindings, StringComparer.Ordinal));
        }

        /// <summary>The namespace that <paramref name="prefix"/> was last added
        /// for, the empty string for the null namespace, or null when it was
        /// never added.</summary>
        public string? NamespaceOf(string prefix) => _bindings.GetValueOrDefault(prefix);

        public void Add(string? @namespace, string prefix)
        {
            _bindings[prefix] = @namespace ?? "";
            if (_prefixes.TryGetValue(@namespace ?? "", out var candidates))
            {
                candidates.Add(prefix);
            }
            else
            {
                _prefixes[@namespace ?? ""] = [prefix];
            }
        }

        public bool Contains(string? @namespace, string prefix) =>
            _prefixes.TryGetValue(@namespace ?? "", out var candidates) && candidates.Contains(prefix);

        // Retrieve a preferred prefix string.
        public string? Preferred(string? preferredPrefix, string? @namespace)
        {
            if (!_prefixes.TryGetValue(@namespace ?? "", out var candidates))
            {
                return null;
            }

            if (preferredPrefix is not null && candidates.Contains(preferredPrefix))
            {
                return preferredPrefix;
            }

            return candidates[^1];
        }
    }
}
