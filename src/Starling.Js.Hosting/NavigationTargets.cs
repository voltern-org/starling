// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Dom;
using Starling.Url;

namespace Starling.Js.Hosting;

/// <summary>The parts of HTML "follow the hyperlink", form submission and "navigate" that read only the
/// document, so a host can apply them to a page that has no script realm.</summary>
public static class NavigationTargets
{
    /// <summary>HTML "get an element's target": <paramref name="attribute"/> of <paramref name="element"/>, else
    /// the <c>target</c> of the first <c>base</c> element of its document that has one, else the empty string.</summary>
    public static string Of(Element element, string attribute)
    {
        ArgumentNullException.ThrowIfNull(element);
        var target = element.GetAttribute(attribute);
        if (target is null && element.OwnerDocument is { } document)
        {
            foreach (var candidate in document.DescendantElements())
            {
                if (candidate.LocalName == "base" && candidate.GetAttribute("target") is { } baseTarget)
                {
                    target = baseTarget;
                    break;
                }
            }
        }

        // A name that could hide dangling markup opens a new navigable instead.
        return target is not null && target.AsSpan().IndexOfAny('\t', '\n', '\r') >= 0 && target.Contains('<', StringComparison.Ordinal)
            ? "_blank"
            : target ?? "";
    }

    /// <summary>The target of a submission of <paramref name="form"/>: the submitter's <c>formtarget</c>, else
    /// the form's target.</summary>
    public static string OfSubmission(Element form, Element submitter)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(submitter);
        return !ReferenceEquals(submitter, form) && submitter.GetAttribute("formtarget") is { } formTarget ? formTarget : Of(form, "target");
    }

    /// <summary>True when <paramref name="target"/> chooses the navigable of a top-level document with no frames:
    /// the empty string, <c>_self</c>, <c>_parent</c> or <c>_top</c>.</summary>
    public static bool ChoosesTopLevelSelf(string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Length == 0 || target.Equals("_self", StringComparison.OrdinalIgnoreCase)
            || target.Equals("_parent", StringComparison.OrdinalIgnoreCase) || target.Equals("_top", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when "navigate" to <paramref name="url"/> from a document at <paramref name="current"/> is a
    /// fragment navigation: the URL has a fragment and differs from the current URL at most in it.</summary>
    public static bool IsFragmentNavigation(string url, string current) =>
        UrlParser.Parse(url) is { IsOk: true, Value.Fragment: not null } && SameExceptFragment(url, current);

    /// <summary>HTML "select the indicated part" of <paramref name="document"/> for the fragment of
    /// <paramref name="url"/>. Null when the URL has no fragment or the fragment indicates nothing.</summary>
    public static IndicatedPart? SelectIndicatedPart(Document document, string url)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (UrlParser.Parse(url) is not { IsOk: true, Value.Fragment: { } fragment })
        {
            return null;
        }

        if (fragment.Length == 0)
        {
            return new IndicatedPart.TopOfDocument();
        }

        if (PotentialIndicatedElement(document, fragment) is { } element)
        {
            return new IndicatedPart.Target(element);
        }

        var decoded = PercentDecode(fragment);
        if (PotentialIndicatedElement(document, decoded) is { } decodedElement)
        {
            return new IndicatedPart.Target(decodedElement);
        }

        return decoded.Equals("top", StringComparison.OrdinalIgnoreCase) ? new IndicatedPart.TopOfDocument() : null;
    }

    /// <summary>HTML "scroll to the fragment": sets the target element of <paramref name="document"/> from the
    /// fragment of <paramref name="url"/>, then scrolls to it when the document has a layout host.
    /// A fragment that indicates nothing clears the target and does not scroll.</summary>
    public static void ScrollToFragment(Document document, string url, ILayoutHost? layout)
    {
        switch (SelectIndicatedPart(document, url))
        {
            case IndicatedPart.Target { Element: var target }:
                document.TargetElement = target;
                if (layout is not null)
                {
                    ElementScrolling.IntoView(layout, target, ScrollAlign.Start, ScrollAlign.Nearest);
                }

                break;
            case IndicatedPart.TopOfDocument:
                document.TargetElement = null;
                layout?.SetRootScrollOffset(0, 0);
                break;
            default:
                document.TargetElement = null;
                break;
        }
    }

    // HTML "find a potential indicated element": the first element in tree order whose ID is the fragment, else the
    // first a element with that name.
    private static Element? PotentialIndicatedElement(Document document, string fragment)
    {
        if (document.GetElementById(fragment) is { } byId)
        {
            return byId;
        }

        foreach (var element in document.DescendantElements())
        {
            if (element is { LocalName: "a", Namespace: Element.HtmlNamespace } && element.GetAttribute("name") == fragment)
            {
                return element;
            }
        }

        return null;
    }

    // URL "percent-decode", then UTF-8 decode without BOM, with replacement characters for invalid bytes.
    private static string PercentDecode(string fragment)
    {
        if (!fragment.Contains('%', StringComparison.Ordinal))
        {
            return fragment;
        }

        var bytes = new List<byte>(fragment.Length);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 0; i < fragment.Length; i++)
        {
            if (fragment[i] == '%' && i + 2 < fragment.Length && Uri.IsHexDigit(fragment[i + 1]) && Uri.IsHexDigit(fragment[i + 2]))
            {
                bytes.Add((byte)Convert.ToInt32(fragment.Substring(i + 1, 2), 16));
                i += 2;
                continue;
            }

            System.Text.Rune.DecodeFromUtf16(fragment.AsSpan(i), out var rune, out var consumed);
            var written = rune.EncodeToUtf8(utf8);
            for (var b = 0; b < written; b++)
            {
                bytes.Add(utf8[b]);
            }

            i += consumed - 1;
        }

        return new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes.ToArray());
    }

    /// <summary>True when <paramref name="url"/>, parsed against the base URL of <paramref name="document"/>, is a
    /// <c>javascript:</c> URL. Running one needs the document's script realm.</summary>
    public static bool IsJavaScriptUrl(Document document, string url)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(url);
        // The URL parser drops tabs and newlines anywhere, so only the parsed scheme tells.
        return UrlParser.Parse(url, document.BaseUrl) is { IsOk: true, Value.Scheme: "javascript" };
    }

    /// <summary>True when a submission of <paramref name="form"/> by <paramref name="submitter"/> goes to a
    /// <c>javascript:</c> URL: the submitter's <c>formaction</c>, else the form's <c>action</c>.</summary>
    public static bool SubmitsToJavaScriptUrl(Element form, Element submitter)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(submitter);
        var action = !ReferenceEquals(submitter, form) && submitter.HasAttribute("formaction")
            ? submitter.GetAttribute("formaction")
            : form.GetAttribute("action");
        return !string.IsNullOrEmpty(action) && submitter.OwnerDocument is { } document && IsJavaScriptUrl(document, action);
    }

    /// <summary>True when both URLs parse and differ at most in their fragments.</summary>
    public static bool SameExceptFragment(string first, string second) =>
        UrlParser.Parse(first) is { IsOk: true } a && UrlParser.Parse(second) is { IsOk: true } b
            && (a.Value with { Fragment = null }).ToString() == (b.Value with { Fragment = null }).ToString();

    /// <summary>HTML "fetch scheme" plus <c>about</c>, <c>blob</c> and <c>data</c>: the schemes "navigate" loads a
    /// document for.</summary>
    public static bool IsFetchScheme(string url) =>
        UrlParser.Parse(url) is { IsOk: true } parsed && parsed.Value.Scheme is "about" or "blob" or "data" or "file" or "http" or "https";
}

/// <summary>HTML "indicated part" of a document: an element, or the top of the document.</summary>
public abstract record IndicatedPart
{
    private IndicatedPart()
    {
    }

    /// <summary>The element the fragment names, which becomes the target element.</summary>
    public sealed record Target(Element Element) : IndicatedPart;

    /// <summary>The empty fragment or <c>top</c>, which scrolls to the beginning of the document.</summary>
    public sealed record TopOfDocument : IndicatedPart;
}
