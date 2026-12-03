// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Starling.Dom;

/// <summary>
/// HTML §2.6.1 "Reflecting content attributes in IDL attributes": the value
/// rules for an IDL attribute that reflects a content attribute. The bindings
/// convert script values and call these members.
/// </summary>
public static class ReflectedAttributes
{
    private const double MaxLong = 2147483647;
    private static readonly char[] AsciiWhitespace = [' ', '\t', '\n', '\f', '\r'];

    // Explicitly set attr-elements. An entry is a WeakReference<Element> for an
    // Element? attribute and a list of them for a FrozenArray<Element>? attribute.
    private static readonly ConditionalWeakTable<Element, Dictionary<string, object>> ExplicitElements = new();

    /// <summary>Returns the canonical keyword without changing the content attribute's spelling.</summary>
    public static string? GetEnumerated(Element element, string attribute, ReadOnlySpan<string> keywords,
        string? missing, string invalid, string empty)
    {
        string? value = element.GetAttribute(attribute);
        if (value is null)
        {
            return missing;
        }

        if (value.Length == 0)
        {
            return empty;
        }

        foreach (string keyword in keywords)
        {
            if (Ascii.EqualsIgnoreCase(value, keyword))
            {
                return keyword;
            }
        }

        return invalid;
    }

    // ---- long and unsigned long ---------------------------------------------

    public static double GetLong(Element element, string attribute, double defaultValue) =>
        ParseInteger(element.GetAttribute(attribute)) is { } n && n >= -MaxLong - 1 && n <= MaxLong ? n : defaultValue;

    public static void SetLong(Element element, string attribute, int value) =>
        element.SetAttribute(attribute, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>A <c>long</c> that is limited to only non-negative numbers.</summary>
    public static double GetNonNegativeLong(Element element, string attribute, double defaultValue) =>
        ParseInteger(element.GetAttribute(attribute)) is { } n && n >= 0 && n <= MaxLong ? n : defaultValue;

    public static void SetNonNegativeLong(Element element, string attribute, int value)
    {
        if (value < 0)
        {
            throw DomException.Create("IndexSizeError", $"The value provided ({value.ToString(CultureInfo.InvariantCulture)}) is negative.");
        }

        SetLong(element, attribute, value);
    }

    /// <summary>An <c>unsigned long</c>. A range other than 0 to 2147483647
    /// makes the attribute clamped to the range.</summary>
    public static double GetUnsignedLong(Element element, string attribute, double defaultValue, double min = 0, double max = MaxLong)
    {
        if (ParseInteger(element.GetAttribute(attribute)) is not { } n || n < 0)
        {
            return defaultValue;
        }

        if (max < MaxLong || min > 0)
        {
            return Math.Clamp(n, min, max);
        }

        return n <= MaxLong ? n : defaultValue;
    }

    public static void SetUnsignedLong(Element element, string attribute, uint value, double defaultValue) =>
        element.SetAttribute(attribute, FormatInteger(value <= MaxLong ? value : defaultValue));

    /// <summary>An <c>unsigned long</c> that is limited to only positive numbers.</summary>
    public static double GetPositiveUnsignedLong(Element element, string attribute, double defaultValue) =>
        ParseInteger(element.GetAttribute(attribute)) is { } n && n >= 1 && n <= MaxLong ? n : defaultValue;

    /// <summary>Stores a positive <c>unsigned long</c>. With <paramref name="fallback"/>
    /// ("limited to only positive numbers with fallback") zero stores the default.
    /// Without it, zero throws.</summary>
    public static void SetPositiveUnsignedLong(Element element, string attribute, uint value, double defaultValue, bool fallback)
    {
        if (value == 0 && !fallback)
        {
            throw DomException.Create("IndexSizeError", "The value provided is 0, which is an invalid size.");
        }

        element.SetAttribute(attribute, FormatInteger(value >= 1 && value <= MaxLong ? value : defaultValue));
    }

    // ---- double ---------------------------------------------------------------

    public static double GetDouble(Element element, string attribute, double defaultValue) =>
        ParseFloat(element.GetAttribute(attribute)) ?? defaultValue;

    /// <summary>A <c>double</c> that is limited to only positive numbers.</summary>
    public static double GetPositiveDouble(Element element, string attribute, double defaultValue) =>
        ParseFloat(element.GetAttribute(attribute)) is { } d && d > 0 ? d : defaultValue;

    // ---- Element? and FrozenArray<Element>? -----------------------------------

    /// <summary>The attr-associated element: the explicitly set element when it
    /// is still in scope, otherwise the first element in tree order whose ID is
    /// the attribute value.</summary>
    public static Element? GetElement(Element element, string attribute)
    {
        if (Explicit(element, attribute) is WeakReference<Element> explicitElement)
        {
            return explicitElement.TryGetTarget(out var target) && InScope(element, target) ? target : null;
        }

        return element.GetAttribute(attribute) is { Length: > 0 } id ? FindById(element, id) : null;
    }

    public static void SetElement(Element element, string attribute, Element? value)
    {
        var slots = ExplicitElements.GetValue(element, static _ => new(StringComparer.Ordinal));
        if (value is null)
        {
            slots.Remove(attribute);
            element.RemoveAttribute(attribute);
            return;
        }

        element.SetAttribute(attribute, "");
        slots[attribute] = new WeakReference<Element>(value);
    }

    /// <summary>The attr-associated elements, or null when the content attribute
    /// is absent and no elements are explicitly set.</summary>
    public static IReadOnlyList<Element>? GetElements(Element element, string attribute)
    {
        if (Explicit(element, attribute) is List<WeakReference<Element>> explicitElements)
        {
            var result = new List<Element>(explicitElements.Count);
            foreach (var reference in explicitElements)
            {
                if (reference.TryGetTarget(out var target) && InScope(element, target))
                {
                    result.Add(target);
                }
            }

            return result;
        }

        if (element.GetAttribute(attribute) is not { } ids)
        {
            return null;
        }

        var found = new List<Element>();
        foreach (var id in ids.Split(AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries))
        {
            if (FindById(element, id) is { } target)
            {
                found.Add(target);
            }
        }

        return found;
    }

    public static void SetElements(Element element, string attribute, IReadOnlyList<Element>? value)
    {
        var slots = ExplicitElements.GetValue(element, static _ => new(StringComparer.Ordinal));
        if (value is null)
        {
            slots.Remove(attribute);
            element.RemoveAttribute(attribute);
            return;
        }

        var references = new List<WeakReference<Element>>(value.Count);
        foreach (var target in value)
        {
            references.Add(new WeakReference<Element>(target));
        }

        element.SetAttribute(attribute, "");
        slots[attribute] = references;
    }

    private static object? Explicit(Element element, string attribute) =>
        ExplicitElements.TryGetValue(element, out var slots) && slots.TryGetValue(attribute, out var value) ? value : null;

    // The standard requires a descendant of a shadow-including ancestor. Starling
    // compares roots, which is the same when no shadow tree is involved.
    private static bool InScope(Element element, Element target) =>
        ReferenceEquals(element.GetRootNode(), target.GetRootNode());

    private static Element? FindById(Element element, string id)
    {
        foreach (var node in element.GetRootNode().Descendants())
        {
            if (node is Element candidate && candidate.GetAttribute("id") == id)
            {
                return candidate;
            }
        }

        return null;
    }

    // ---- HTML microsyntaxes -----------------------------------------------------

    /// <summary>HTML §2.3.4.1 rules for parsing integers. Null on a parse error.</summary>
    public static double? ParseInteger(string? input)
    {
        if (input is null)
        {
            return null;
        }

        int i = SkipWhitespace(input);
        bool negative = false;
        if (i < input.Length && (input[i] == '-' || input[i] == '+'))
        {
            negative = input[i] == '-';
            i++;
        }

        if (i >= input.Length || !char.IsAsciiDigit(input[i]))
        {
            return null;
        }

        double value = 0;
        while (i < input.Length && char.IsAsciiDigit(input[i]))
        {
            value = value * 10 + (input[i] - '0');
            i++;
        }

        return negative ? -value : value;
    }

    /// <summary>HTML §2.3.4.3 rules for parsing floating-point number values.
    /// Null on a parse error.</summary>
    public static double? ParseFloat(string? input)
    {
        if (input is null)
        {
            return null;
        }

        int start = SkipWhitespace(input);
        int i = start;
        if (i < input.Length && (input[i] == '-' || input[i] == '+'))
        {
            i++;
        }

        int digits = i;
        while (i < input.Length && char.IsAsciiDigit(input[i]))
        {
            i++;
        }

        bool hasInteger = i > digits;
        if (i + 1 < input.Length && input[i] == '.' && char.IsAsciiDigit(input[i + 1]))
        {
            i++;
            while (i < input.Length && char.IsAsciiDigit(input[i]))
            {
                i++;
            }
        }
        else if (!hasInteger)
        {
            return null;
        }

        if (i < input.Length && (input[i] == 'e' || input[i] == 'E'))
        {
            int e = i + 1;
            if (e < input.Length && (input[e] == '-' || input[e] == '+'))
            {
                e++;
            }

            if (e < input.Length && char.IsAsciiDigit(input[e]))
            {
                while (e < input.Length && char.IsAsciiDigit(input[e]))
                {
                    e++;
                }

                i = e;
            }
        }

        var text = input.AsSpan(start, i - start);
        if (text.Length > 0 && text[0] == '+')
        {
            text = text[1..];
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || double.IsInfinity(d))
        {
            return null;
        }

        // Negative zero reads as zero.
        return d == 0 ? 0 : d;
    }

    private static int SkipWhitespace(string input)
    {
        int i = 0;
        while (i < input.Length && input[i] is ' ' or '\t' or '\n' or '\f' or '\r')
        {
            i++;
        }

        return i;
    }

    private static string FormatInteger(double value) => ((long)value).ToString(CultureInfo.InvariantCulture);
}
