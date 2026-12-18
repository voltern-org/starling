// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Dom;

/// <summary>DOMStringMap (HTML §3.2.6.6): an element's data-* attributes under camel-case names.</summary>
public sealed class DomStringMap
{
    private readonly Element _element;

    private DomStringMap(Element element) => _element = element;

    /// <summary>The element's map. One object serves each element.</summary>
    public static DomStringMap For(Element element) => element.FormState.Dataset ??= new DomStringMap(element);

    /// <summary>The supported property names, in attribute order.</summary>
    public IEnumerable<string> Names
    {
        get
        {
            foreach (var attribute in _element.Attributes.ToList())
            {
                if (ToPropertyName(attribute) is { } name)
                {
                    yield return name;
                }
            }
        }
    }

    /// <summary>The value for a supported name, or null.</summary>
    public string? Get(string name)
    {
        foreach (var attribute in _element.Attributes)
        {
            if (ToPropertyName(attribute) == name)
            {
                return attribute.Value;
            }
        }

        return null;
    }

    /// <summary>The named setter.</summary>
    /// <exception cref="DomException">SyntaxError when a hyphen precedes a lowercase ASCII letter;
    /// InvalidCharacterError when the attribute name is not valid.</exception>
    public void Set(string name, string value)
    {
        for (var i = 0; i + 1 < name.Length; i++)
        {
            if (name[i] == '-' && char.IsAsciiLetterLower(name[i + 1]))
            {
                throw DomException.Create("SyntaxError", $"'{name}' is not a valid dataset property name.");
            }
        }

        var attribute = ToAttributeName(name);
        DocumentFactories.ValidateAttributeName(attribute);
        _element.SetAttribute(attribute, value);
    }

    /// <summary>The named deleter.</summary>
    public void Remove(string name) => _element.RemoveAttribute(ToAttributeName(name));

    private static string? ToPropertyName(AttrNode attribute)
    {
        var name = attribute.Name;
        if (attribute.Namespace is not null || !name.StartsWith("data-", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = name.AsSpan(5);
        if (rest.IndexOfAnyInRange('A', 'Z') >= 0)
        {
            return null;
        }

        var result = new StringBuilder(rest.Length);
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] == '-' && i + 1 < rest.Length && char.IsAsciiLetterLower(rest[i + 1]))
            {
                result.Append(char.ToUpperInvariant(rest[i + 1]));
                i++;
            }
            else
            {
                result.Append(rest[i]);
            }
        }

        return result.ToString();
    }

    private static string ToAttributeName(string name)
    {
        var result = new StringBuilder("data-", name.Length + 8);
        foreach (var c in name)
        {
            if (char.IsAsciiLetterUpper(c))
            {
                result.Append('-').Append(char.ToLowerInvariant(c));
            }
            else
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }
}
