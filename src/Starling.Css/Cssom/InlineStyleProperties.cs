// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Dom;

namespace Starling.Css.Cssom;

public static class InlineStyleProperties
{
    extension(Element element)
    {
        public string CssText
        {
            get => element.GetAttribute("style") ?? string.Empty;
            set
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    element.ClearStyle();
                }
                else
                {
                    InlineStylePolicy.CssomWrote(element, value);
                    element.SetAttribute("style", value);
                }
            }
        }

        public string GetPropertyValue(string property) => Get(element, property);
        /// <summary>CSSOM §6.6.1 setProperty: an empty value removes the
        /// property, and a value that does not parse leaves the style unchanged.</summary>
        public void SetProperty(string property, string value, string priority)
        {
            var name = NormalizeName(property);
            var trimmed = value.Trim();
            if (trimmed.Length == 0 || name.StartsWith("--", StringComparison.Ordinal))
            {
                Set(element, name, trimmed);
                return;
            }

            if (SupportsEvaluator.Supports(name, trimmed)
                && CssValueSerializer.CanonicalizeDeclaration(name, trimmed) is { } canonical)
            {
                Set(element, name, canonical);
            }
        }
        public void ClearStyle() => element.RemoveAttribute("style");

        public string RemoveProperty(string property)
        {
            var name = NormalizeName(property);
            var old = Get(element, name);
            Set(element, name, null);
            return old;
        }
    }

    /// <summary>CSSOM lowercases a property name unless it is a custom
    /// property: custom property names are case-sensitive.</summary>
    public static string NormalizeName(string property)
    {
        var name = property.Trim();
        return name.StartsWith("--", StringComparison.Ordinal) ? name : name.ToLowerInvariant();
    }

    public static List<(string Name, string Value)> Entries(Element element)
    {
        var list = new List<(string, string)>();
        var styleAttr = element.GetAttribute("style");
        if (string.IsNullOrEmpty(styleAttr))
        {
            return list;
        }

        foreach (var decl in styleAttr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            list.Add((NormalizeName(decl[..colon]), decl[(colon + 1)..].Trim()));
        }
        return list;
    }

    public static string Get(Element element, string kebabProp)
    {
        var name = NormalizeName(kebabProp);
        var styleAttr = element.GetAttribute("style");
        if (string.IsNullOrEmpty(styleAttr))
        {
            return "";
        }

        foreach (var decl in styleAttr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            if (NormalizeName(decl[..colon]).Equals(name, StringComparison.Ordinal))
            {
                // CSSOM §6.7.2 getPropertyValue serializes the parsed value, as
                // setProperty stores it. A custom property keeps its tokens.
                var value = decl[(colon + 1)..].Trim();
                return name.StartsWith("--", StringComparison.Ordinal)
                    ? value
                    : CssValueSerializer.CanonicalizeDeclaration(name, value) ?? value;
            }
        }
        return "";
    }

    /// <summary>Set (or remove when <paramref name="value"/> is null/"") a
    /// single property in the element's inline style attribute.</summary>
    public static void Set(Element element, string kebabProp, string? value)
    {
        var name = NormalizeName(kebabProp);
        var styleAttr = element.GetAttribute("style") ?? "";
        var pairs = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var decl in styleAttr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = decl.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            pairs[NormalizeName(decl[..colon])] = decl[(colon + 1)..].Trim();
        }
        // CSSOM setProperty and removeProperty update the style attribute only
        // when a declaration changed, so an unchanged one queues no record.
        if (string.IsNullOrEmpty(value))
        {
            if (!pairs.Remove(name))
            {
                return;
            }
        }
        else if (pairs.TryGetValue(name, out var existing) && existing == value)
        {
            return;
        }
        else
        {
            pairs[name] = value;
        }

        if (pairs.Count == 0)
        {
            element.RemoveAttribute("style");
        }
        else
        {
            var text = string.Join("; ", pairs.Select(p => $"{p.Key}: {p.Value}"));
            InlineStylePolicy.CssomWrote(element, text);
            element.SetAttribute("style", text);
        }
    }
}
