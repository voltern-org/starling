// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>HTMLElement attributes whose IDL values are computed from the element and its
/// ancestors rather than reflected (HTML §3.2.6, §6.5, §6.6, §6.8).</summary>
public static class HtmlElementAttributes
{
    private static bool IsHtml(Element element) => element.Namespace == Element.HtmlNamespace;

    private static bool Is(string? value, string keyword) => value is not null && value.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    /// <summary>HTML §3.2.6.4: the translation mode. Only HTML elements carry the attribute; every
    /// element inherits from its parent element, and an element without one is translate-enabled.</summary>
    public static bool TranslationEnabled(Element element)
    {
        for (var current = element; current is not null; current = current.ParentElement)
        {
            if (!IsHtml(current))
            {
                continue;
            }

            var value = current.GetAttribute("translate");
            if (value is not null && (value.Length == 0 || Is(value, "yes")))
            {
                return true;
            }

            if (Is(value, "no"))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>HTML §6.11.7: images and hyperlinks with an href are draggable by default.</summary>
    public static bool Draggable(Element element)
    {
        var value = element.GetAttribute("draggable");
        if (Is(value, "true"))
        {
            return true;
        }

        if (Is(value, "false"))
        {
            return false;
        }

        return IsHtml(element) && (element.LocalName == "img" || (element.LocalName == "a" && element.HasAttribute("href")));
    }

    /// <summary>HTML §6.8.2: spelling checks follow the nearest ancestor with the attribute, and
    /// Starling's default is to check.</summary>
    public static bool Spellcheck(Element element)
    {
        for (var current = element; current is not null; current = current.ParentElement)
        {
            var value = current.GetAttribute("spellcheck");
            if (value is not null && (value.Length == 0 || Is(value, "true")))
            {
                return true;
            }

            if (Is(value, "false"))
            {
                return false;
            }
        }

        return true;
    }

    private static bool InheritsFromFormOwner(Element element) =>
        element.LocalName is "button" or "fieldset" or "input" or "output" or "select" or "textarea";

    /// <summary>HTML §6.8.4: the used autocorrection state. URL, Email and Password inputs never
    /// autocorrect, and a control without the attribute follows its form owner.</summary>
    public static bool Autocorrect(Element element)
    {
        if (element.LocalName == "input" && HtmlInputTypes.TypeOf(element) is "url" or "email" or "password")
        {
            return false;
        }

        return AutocorrectState(element);
    }

    private static bool AutocorrectState(Element element)
    {
        var value = element.GetAttribute("autocorrect");
        if (value is not null && (value.Length == 0 || Is(value, "on")))
        {
            return true;
        }

        if (Is(value, "off"))
        {
            return false;
        }

        return !(InheritsFromFormOwner(element) && HtmlFormControls.FormOwner(element) is { } owner) || AutocorrectState(owner);
    }

    /// <summary>HTML §6.8.6: writing suggestions follow the nearest ancestor with the attribute and
    /// are on by default.</summary>
    public static bool WritingSuggestions(Element element)
    {
        for (var current = element; current is not null; current = current.ParentElement)
        {
            var value = current.GetAttribute("writingsuggestions");
            if (value is not null && (value.Length == 0 || Is(value, "true")))
            {
                return true;
            }

            if (Is(value, "false"))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>HTML §6.8.5: the autocapitalization keyword, or the empty string for the default
    /// state. A control in the default state uses its form owner's state.</summary>
    public static string Autocapitalize(Element element)
    {
        var own = OwnAutocapitalize(element);
        if (own.Length == 0 && InheritsFromFormOwner(element) && HtmlFormControls.FormOwner(element) is { } owner)
        {
            return OwnAutocapitalize(owner);
        }

        return own;
    }

    private static string OwnAutocapitalize(Element element) => element.GetAttribute("autocapitalize")?.ToLowerInvariant() switch
    {
        "off" or "none" => "none",
        "on" or "sentences" => "sentences",
        "words" => "words",
        "characters" => "characters",
        _ => "",
    };

    /// <summary>HTML §6.6.1: the contenteditable keyword, or "inherit".</summary>
    public static string ContentEditable(Element element)
    {
        var value = element.GetAttribute("contenteditable");
        if (value is null)
        {
            return "inherit";
        }

        if (value.Length == 0 || Is(value, "true"))
        {
            return "true";
        }

        if (Is(value, "plaintext-only"))
        {
            return "plaintext-only";
        }

        return Is(value, "false") ? "false" : "inherit";
    }

    /// <summary>The contentEditable setter. "inherit" removes the attribute.</summary>
    /// <exception cref="DomException">SyntaxError for a value other than true, false,
    /// plaintext-only or inherit.</exception>
    public static void SetContentEditable(Element element, string value)
    {
        if (Is(value, "inherit"))
        {
            element.RemoveAttribute("contenteditable");
        }
        else if (Is(value, "true") || Is(value, "false") || Is(value, "plaintext-only"))
        {
            element.SetAttribute("contenteditable", value.ToLowerInvariant());
        }
        else
        {
            throw DomException.Create("SyntaxError", $"'{value}' is not a valid contentEditable value.");
        }
    }

    /// <summary>HTML §6.8.1: true for an editing host or an editable element.</summary>
    public static bool IsContentEditable(Element element) => Editing.EditingHost.IsContentEditable(element);

    /// <summary>HTML §4.10.13: the current value, clamped to the maximum.</summary>
    public static double ProgressValue(Element progress) => HtmlGauge.Progress(progress).Value;

    /// <summary>HTML §4.10.13: value divided by max, or -1 for an indeterminate progress bar.</summary>
    public static double ProgressPosition(Element progress) =>
        HtmlGauge.Progress(progress).Position;
}
