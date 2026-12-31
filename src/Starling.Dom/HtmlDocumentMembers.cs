// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Common.Text;

namespace Starling.Dom;

public enum DocumentReadyState
{
    Loading, Interactive, Complete
}
public enum DocumentVisibilityState
{
    Visible, Hidden
}

public static class HtmlDocumentMembers
{
    private static void SetVisibility(Document document, DocumentVisibilityState state)
    {
        if (state == DocumentVisibilityState.Hidden)
        {
            HiddenDocuments.AddOrUpdate(document, document);
        }
        else
        {
            HiddenDocuments.Remove(document);
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Document, HtmlAllCollection> AllCollections = new();

    // Documents that are hidden. A document starts visible unless its host is hidden when it is created.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Document, object> HiddenDocuments = new();

    extension(Document document)
    {
        public Element? ActiveElement => FocusMembers.ActiveElementOf(document);
        public string CompatMode => document.Mode == QuirksMode.Quirks ? "BackCompat" : "CSS1Compat";
        public DocumentVisibilityState VisibilityState =>
            HiddenDocuments.TryGetValue(document, out _) ? DocumentVisibilityState.Hidden : DocumentVisibilityState.Visible;

        public bool Hidden => document.VisibilityState == DocumentVisibilityState.Hidden;

        /// <summary>Sets the visibility state of a document that no script has seen yet, without an event.</summary>
        public void InitializeVisibilityState(DocumentVisibilityState state) => SetVisibility(document, state);

        /// <summary>HTML "update the visibility state": changes the state and fires a bubbling
        /// <c>visibilitychange</c> at the document. Does nothing when the state is already
        /// <paramref name="state"/>.</summary>
        public void UpdateVisibilityState(DocumentVisibilityState state)
        {
            if (document.VisibilityState == state)
            {
                return;
            }

            SetVisibility(document, state);
            if (state == DocumentVisibilityState.Visible)
            {
                document.NotifyViewActivated();
            }

            document.DispatchEvent(new Events.Event("visibilitychange", new Events.EventInit(Bubbles: true)) { IsTrusted = true });
        }

        public bool HasFocus() => HtmlFocus.HasFocus(document);

        /// <summary>HTML §3.1.5: local time as MM/DD/YYYY hh:mm:ss. No load records the
        /// source's modification time, so this is the current time, as the standard
        /// requires when the time is unknown.</summary>
        public string LastModified => DateTime.Now.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture);

        /// <summary>HTML §3.2.6.4: reflects the <c>dir</c> attribute of the html element,
        /// limited to known values. Empty, and ignored on set, without that element.</summary>
        public string Dir
        {
            get => document.DocumentElement is { LocalName: "html", Namespace: Element.HtmlNamespace } root
                ? ReflectedAttributes.GetEnumerated(root, "dir", ["ltr", "rtl", "auto"], missing: "", invalid: "", empty: "") ?? "" : "";
            set
            {
                if (document.DocumentElement is { LocalName: "html", Namespace: Element.HtmlNamespace } root)
                {
                    root.SetAttribute("dir", value);
                }
            }
        }

        public Element? HtmlBody
        {
            get => document.DocumentElement is { LocalName: "html", Namespace: Element.HtmlNamespace } root
                ? root.ChildNodes.OfType<Element>().FirstOrDefault(e => e is { Namespace: Element.HtmlNamespace, LocalName: "body" or "frameset" }) : null;
            set
            {
                if (value is not { Namespace: Element.HtmlNamespace, LocalName: "body" or "frameset" })
                {
                    throw DomException.Create("HierarchyRequestError", "document.body must be a body or frameset element");
                }

                if (document.HtmlBody is { } body)
                {
                    body.ParentNode!.ReplaceChild(value, body);
                }
                else if (document.DocumentElement is { } root)
                {
                    root.AppendChild(value);
                }
                else
                {
                    throw DomException.Create("HierarchyRequestError", "document.body cannot be set without a document element");
                }
            }
        }

        public string Title
        {
            get => ReadTitle(document) ?? "";
            set
            {
                var root = document.DocumentElement;
                Element? element;
                if (root is { LocalName: "svg", Namespace: Svg.SvgElement.SvgNamespace })
                {
                    element = FirstTitleElement(document);
                    if (element is null)
                    {
                        element = document.CreateElementNS(Svg.SvgElement.SvgNamespace, "title");
                        root.InsertBefore(element, root.FirstChild);
                    }
                }
                else if (root is { Namespace: Element.HtmlNamespace })
                {
                    element = FirstTitleElement(document);
                    if (element is null)
                    {
                        if (document.Head is not { } head)
                        {
                            return;
                        }

                        element = document.CreateElementNS(Element.HtmlNamespace, "title");
                        head.AppendChild(element);
                    }
                }
                else
                {
                    return;
                }

                element.ChildText = value;
            }
        }

        public IEnumerable<Element> Images => document.HtmlElements().Where(e => e.LocalName == "img");
        public IEnumerable<Element> Forms => document.HtmlElements().Where(e => e.LocalName == "form");
        public IEnumerable<Element> Scripts => document.HtmlElements().Where(e => e.LocalName == "script");
        public IEnumerable<Element> Embeds => document.HtmlElements().Where(e => e.LocalName == "embed");
        public IEnumerable<Element> Links => document.HtmlElements().Where(e => e.LocalName is "a" or "area" && e.HasAttribute("href"));
        public IEnumerable<Element> Anchors => document.HtmlElements().Where(e => e.LocalName == "a" && e.HasAttribute("name"));

        /// <summary>HTML §16.3.4 <c>applets</c>: a collection whose filter matches nothing.</summary>
        public IEnumerable<Element> Applets => [];

        /// <summary>HTML §16.3.4 <c>all</c>. Every read returns the same collection.</summary>
        public HtmlAllCollection All => AllCollections.GetValue(document, static d => new HtmlAllCollection(d));
        public IEnumerable<Element> GetElementsByName(string name) => document.ElementsNamed(name);

        private IEnumerable<Element> HtmlElements() => document.DescendantElements().Where(e => e.Namespace == Element.HtmlNamespace);
    }

    // The host distinguishes a missing title from an empty one.
    internal static string? ReadTitle(Document document)
        => FirstTitleElement(document) is { } title ? StripAndCollapseAsciiWhitespace(title.ChildText) : null;

    private static Element? FirstTitleElement(Document d)
    {
        const string svgNs = Svg.SvgElement.SvgNamespace;
        if (d.DocumentElement is { LocalName: "svg", Namespace: svgNs } svgRoot)
        {
            for (var c = svgRoot.FirstChild; c is not null; c = c.NextSibling)
            {
                if (c is Element { LocalName: "title", Namespace: svgNs } st)
                {
                    return st;
                }
            }

            return null;
        }
        foreach (var n in d.Descendants())
        {
            if (n is Element { LocalName: "title", Namespace: Element.HtmlNamespace } t)
            {
                return t;
            }
        }

        return null;
    }

    internal static string NormalizePlainText(string value)
        => NormalizeLineEndings(value, HtmlLineEnding.PlainText);

    internal static string NormalizeLineEndings(string value, HtmlLineEnding mode)
#if STARLING_BLOOD_ENGINE
        => HtmlLineEndings.Apply(value, mode, Codecs.BloodNative.HtmlNewlines);
#else
        => HtmlLineEndings.Apply(value, mode, null);
#endif

    /// <summary>Infra "strip and collapse ASCII whitespace": remove leading and
    /// trailing ASCII whitespace and replace any internal run of ASCII whitespace
    /// (tab/LF/FF/CR/space only — U+000B and other Unicode spaces are kept) with a
    /// single U+0020.</summary>
    internal static string StripAndCollapseAsciiWhitespace(string s)
    {
        if (s.Length == 0)
        {
            return s;
        }

#if STARLING_BLOOD_ENGINE
        Span<char> output = s.Length <= 256 ? stackalloc char[s.Length] : new char[s.Length];
        var size = Codecs.BloodNative.HtmlCollapsedText(s, output);
        if (size > 0 && size - 1 <= output.Length)
        {
            var result = output[..(size - 1)];
            return result.SequenceEqual(s) ? s : result.ToString();
        }
#endif
        var sb = new System.Text.StringBuilder(s.Length);
        var pending = false;
        foreach (var c in s)
        {
            if (c is '\t' or '\n' or '\f' or '\r' or ' ')
            {
                pending = sb.Length != 0;
            }
            else
            {
                if (pending)
                {
                    sb.Append(' ');
                    pending = false;
                }

                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
