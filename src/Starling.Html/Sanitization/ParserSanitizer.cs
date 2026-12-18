// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Url;

namespace Starling.Html.Sanitization;

/// <summary>What the parser does with an element (HTML §8.6.4 "sanitizer action").</summary>
public enum SanitizerAction
{
    Keep = 0,
    Remove = 1,
    ReplaceWithChildren = 2,
}

/// <summary>
/// An immutable copy of a valid sanitizer configuration, which the HTML parser
/// consults for each element, attribute, comment and processing instruction (HTML "parser sanitizer
/// configuration"). <see cref="Sanitizer.Snapshot"/> creates it.
/// </summary>
public sealed class ParserSanitizer
{
    private const string MathMlNamespace = "http://www.w3.org/1998/Math/MathML";
    private const string XLinkNamespace = "http://www.w3.org/1999/xlink";

    private readonly FrozenDictionary<SanitizerName, LocalAttributes>? _elements;
    private readonly FrozenSet<SanitizerName>? _removeElements;
    private readonly FrozenSet<SanitizerName> _replaceWithChildren;
    private readonly FrozenSet<SanitizerName>? _attributes;
    private readonly FrozenSet<SanitizerName>? _removeAttributes;
    private readonly FrozenSet<string>? _processingInstructions;
    private readonly FrozenSet<string>? _removeProcessingInstructions;
    private readonly bool _dataAttributes;
    private readonly bool _javascriptUrls;

    internal ParserSanitizer(SanitizerConfig config)
    {
        _elements = config.Elements?.ToFrozenDictionary(static rule => rule.Name,
            static rule => new LocalAttributes(rule.Attributes?.ToFrozenSet(), rule.RemoveAttributes?.ToFrozenSet()));
        _removeElements = config.RemoveElements?.ToFrozenSet();
        _replaceWithChildren = (config.ReplaceWithChildrenElements ?? []).ToFrozenSet();
        _attributes = config.Attributes?.ToFrozenSet();
        _removeAttributes = config.RemoveAttributes?.ToFrozenSet();
        _processingInstructions = config.ProcessingInstructions?.ToFrozenSet(StringComparer.Ordinal);
        _removeProcessingInstructions = config.RemoveProcessingInstructions?.ToFrozenSet(StringComparer.Ordinal);
        AllowsComments = config.Comments == true;
        _dataAttributes = config.DataAttributes == true;
        _javascriptUrls = config.JavascriptUrls == true;
    }

    private readonly record struct LocalAttributes(FrozenSet<SanitizerName>? Allowed, FrozenSet<SanitizerName>? Removed);

    /// <summary>HTML "check if a sanitizer config allows comments".</summary>
    public bool AllowsComments { get; }

    /// <summary>HTML "allows processing instruction target".</summary>
    /// <param name="target">The target of the processing instruction.</param>
    public bool AllowsProcessingInstruction(string target) =>
        _processingInstructions is not null ? _processingInstructions.Contains(target) : _removeProcessingInstructions?.Contains(target) != true;

    /// <summary>HTML "get the sanitizer action for an element name".</summary>
    /// <param name="localName">The element's local name.</param>
    /// <param name="elementNamespace">The element's namespace. Null or empty means none.</param>
    public SanitizerAction ActionFor(string localName, string? elementNamespace)
    {
        var name = new SanitizerName(localName, NullIfEmpty(elementNamespace));
        if (_replaceWithChildren.Contains(name))
        {
            return SanitizerAction.ReplaceWithChildren;
        }

        var removed = _elements is not null ? !_elements.ContainsKey(name) : _removeElements!.Contains(name);
        return removed ? SanitizerAction.Remove : SanitizerAction.Keep;
    }

    /// <summary>HTML "check if a sanitizer config allows an attribute".</summary>
    /// <param name="localName">The attribute's local name.</param>
    /// <param name="attributeNamespace">The attribute's namespace. Null or empty means none.</param>
    /// <param name="value">The attribute's value.</param>
    /// <param name="elementLocalName">The element's local name.</param>
    /// <param name="elementNamespace">The element's namespace. Null or empty means none.</param>
    public bool AllowsAttribute(string localName, string? attributeNamespace, string value, string elementLocalName, string? elementNamespace)
    {
        var attribute = new SanitizerName(localName, NullIfEmpty(attributeNamespace));
        var element = new SanitizerName(elementLocalName, NullIfEmpty(elementNamespace));
        var local = default(LocalAttributes);
        _elements?.TryGetValue(element, out local);

        if (local.Removed?.Contains(attribute) == true)
        {
            return false;
        }

        if (_attributes is not null)
        {
            if (!_attributes.Contains(attribute) && local.Allowed?.Contains(attribute) != true
                && !(_dataAttributes && attribute.IsCustomDataAttribute))
            {
                return false;
            }
        }
        else if (local.Allowed is not null ? !local.Allowed.Contains(attribute) : _removeAttributes!.Contains(attribute))
        {
            return false;
        }

        if (_javascriptUrls)
        {
            return true;
        }

        if (SanitizerBuiltIns.IsNavigatingUrlAttribute(element, attribute) && IsJavascriptUrl(value))
        {
            return false;
        }

        if (element.Namespace == MathMlNamespace && localName == "href"
            && attribute.Namespace is null or XLinkNamespace && IsJavascriptUrl(value))
        {
            return false;
        }

        return !(SanitizerBuiltIns.IsAnimatingUrlAttribute(element, attribute) && value is "href" or "xlink:href");
    }

    // HTML "contains a javascript: URL".
    private static bool IsJavascriptUrl(string value) =>
        UrlParser.Parse(value) is { IsOk: true } parsed && parsed.Value.Scheme == "javascript";

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
