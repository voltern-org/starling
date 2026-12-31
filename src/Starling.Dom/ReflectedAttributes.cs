// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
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
    private const string SvgNamespace = "http://www.w3.org/2000/svg";
    private const string MathMLNamespace = "http://www.w3.org/1998/Math/MathML";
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

    // ---- tabIndex and hidden ---------------------------------------------------

    /// <summary>HTML §6.6.3: the parsed <c>tabindex</c> attribute, else 0 for
    /// elements that are focusable by default and -1 for the rest.</summary>
    public static double GetTabIndex(Element element) =>
        GetLong(element, "tabindex", IsDefaultFocusable(element) ? 0 : -1);

    private static bool IsDefaultFocusable(Element element) => element.Namespace switch
    {
        Element.HtmlNamespace => element.LocalName is "a" or "area" or "button" or "frame" or "iframe" or "input"
            or "object" or "select" or "textarea" || IsSummaryForParentDetails(element),
        SvgNamespace or MathMLNamespace => element.LocalName == "a",
        _ => false,
    };

    internal static bool IsSummaryForParentDetails(Element element)
    {
        if (element.LocalName != "summary" || element.ParentElement is not { LocalName: "details", Namespace: Element.HtmlNamespace } details)
        {
            return false;
        }

        for (var child = details.FirstElementChild; child is not null; child = child.NextElementSibling)
        {
            if (child is { LocalName: "summary", Namespace: Element.HtmlNamespace })
            {
                return ReferenceEquals(child, element);
            }
        }

        return false;
    }

    /// <summary>HTML §6.1: whether the <c>hidden</c> attribute is in the Hidden Until Found state.</summary>
    public static bool IsHiddenUntilFound(Element element) =>
        element.GetAttribute("hidden") is { } value && Ascii.EqualsIgnoreCase(value, "until-found");

    // ---- double ---------------------------------------------------------------

    public static double GetDouble(Element element, string attribute, double defaultValue) =>
        ParseFloat(element.GetAttribute(attribute)) ?? defaultValue;

    /// <summary>A <c>double</c> that is limited to only positive numbers.</summary>
    public static double GetPositiveDouble(Element element, string attribute, double defaultValue) =>
        ParseFloat(element.GetAttribute(attribute)) is { } d && d > 0 ? d : defaultValue;

    // ---- meter ------------------------------------------------------------------

    /// <summary>HTML §4.10.14: the meter's minimum, maximum, actual value, low,
    /// high and optimum points, each clamped to the range that the others give.</summary>
    public static double GetMeter(Element element, string member)
    {
        double min = ParseFloat(element.GetAttribute("min")) ?? 0;
        double max = Math.Max(ParseFloat(element.GetAttribute("max")) ?? 1, min);
        double Clamped(string attribute, double defaultValue, double lower) =>
            Math.Clamp(ParseFloat(element.GetAttribute(attribute)) ?? defaultValue, lower, max);

        return member switch
        {
            "min" => min,
            "max" => max,
            "value" => Clamped("value", 0, min),
            "low" => Clamped("low", min, min),
            "high" => Clamped("high", max, Clamped("low", min, min)),
            "optimum" => Clamped("optimum", (min + max) / 2, min),
            _ => throw new ArgumentOutOfRangeException(nameof(member), member, "Not a meter member."),
        };
    }

    // ---- nonce --------------------------------------------------------------------

    // HTML §3.2.7 [[CryptographicNonce]] after script set it and before the next
    // change of the content attribute. Otherwise the slot holds the attribute's value.
    private static readonly ConditionalWeakTable<Element, string> NonceSlots = new();

    public static string GetNonce(Element element) =>
        NonceSlots.TryGetValue(element, out var nonce) ? nonce : element.GetAttribute("nonce") ?? "";

    public static void SetNonce(Element element, string value) => NonceSlots.AddOrUpdate(element, value);

    /// <summary>The nonce attribute change steps: the content attribute replaces the slot.</summary>
    internal static void NonceAttributeChanged(Element element) => NonceSlots.Remove(element);

    // ---- autocomplete -------------------------------------------------------------

    private static readonly FrozenSet<string> NormalFieldNames = FrozenSet.Create(StringComparer.Ordinal,
        "name", "honorific-prefix", "given-name", "additional-name", "family-name", "honorific-suffix", "nickname",
        "username", "new-password", "current-password", "one-time-code", "organization-title", "organization",
        "street-address", "address-line1", "address-line2", "address-line3", "address-level4", "address-level3",
        "address-level2", "address-level1", "country", "country-name", "postal-code", "cc-name", "cc-given-name",
        "cc-additional-name", "cc-family-name", "cc-number", "cc-exp", "cc-exp-month", "cc-exp-year", "cc-csc",
        "cc-type", "transaction-currency", "transaction-amount", "language", "bday", "bday-day", "bday-month",
        "bday-year", "sex", "url", "photo");

    private static readonly FrozenSet<string> ContactFieldNames = FrozenSet.Create(StringComparer.Ordinal,
        "tel", "tel-country-code", "tel-national", "tel-area-code", "tel-local", "tel-local-prefix",
        "tel-local-suffix", "tel-extension", "email", "impp");

    /// <summary>HTML §4.10.18.7.1: the IDL-exposed autofill value of a form control.
    /// Empty when the autocomplete attribute is missing or is not a valid list of
    /// autofill detail tokens. The check of a field name against the control
    /// type is not applied.</summary>
    public static string GetAutocomplete(Element element)
    {
        if (element.GetAttribute("autocomplete") is not { } value)
        {
            return "";
        }

        var tokens = value.ToLowerInvariant().Split(AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return "";
        }

        // A hidden input wears the autofill anchor mantle, which has no on or off state.
        bool anchor = element.LocalName == "input" && Ascii.EqualsIgnoreCase(element.GetAttribute("type") ?? "", "hidden");
        if (tokens is [var only] && only is "on" or "off")
        {
            return anchor ? "" : only;
        }

        int index = tokens.Length - 1;
        bool webauthn = tokens[index] == "webauthn";
        if (webauthn)
        {
            index--;
            if (index < 0)
            {
                return "";
            }
        }

        string field = tokens[index];
        bool contact = ContactFieldNames.Contains(field);
        if (!contact && !NormalFieldNames.Contains(field))
        {
            return "";
        }

        var result = new List<string>(5) { field };
        index--;
        if (contact && index >= 0 && tokens[index] is "home" or "work" or "mobile" or "fax" or "pager")
        {
            result.Insert(0, tokens[index]);
            index--;
        }

        if (index >= 0 && tokens[index] is "shipping" or "billing")
        {
            result.Insert(0, tokens[index]);
            index--;
        }

        if (index >= 0 && tokens[index].StartsWith("section-", StringComparison.Ordinal))
        {
            result.Insert(0, tokens[index]);
            index--;
        }

        if (index >= 0)
        {
            return "";
        }

        if (webauthn)
        {
            result.Add("webauthn");
        }

        return string.Join(' ', result);
    }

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

    internal static void ClearExplicitReference(Element element, string attribute)
    {
        if (ExplicitElements.TryGetValue(element, out var slots))
        {
            slots.Remove(attribute);
        }
    }

    // Only the referring side can cross shadow boundaries, toward the host.
    private static bool InScope(Element element, Element target)
    {
        var root = target.GetRootNode(default);
        for (var ancestor = element.ParentNode; ancestor is not null;
             ancestor = ancestor.ParentNode ?? (ancestor as ShadowRoot)?.Host)
        {
            if (ancestor == root && target != root)
            {
                return true;
            }
        }

        return false;
    }

    private static Element? FindById(Element element, string id)
    {
        var root = element.GetRootNode(default);
        if (root is Element rootElement && rootElement.GetAttribute("id") == id)
        {
            return rootElement;
        }

        foreach (var node in root.Descendants())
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
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryHtmlInteger(input, out var parsed) is { } valid)
        {
            return valid ? parsed : null;
        }
#endif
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

        // "-0" parses as zero.
        return negative && value != 0 ? -value : value;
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
        // After an integer part, a full stop may be followed by nothing or by
        // the exponent: "1." and "1.e2" are numbers.
        if (i < input.Length && input[i] == '.' && (hasInteger || (i + 1 < input.Length && char.IsAsciiDigit(input[i + 1]))))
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
