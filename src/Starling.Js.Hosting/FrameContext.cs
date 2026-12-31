// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;

namespace Starling.Js.Hosting;

public sealed class FrameContext
{
    private static readonly ConditionalWeakTable<Document, FrameContext> Containers = [];
    private static readonly Url.Url AboutBlank = Url.UrlParser.Parse("about:blank").Value;

    /// <summary>A frame showing its initial about:blank document, restricted by
    /// <paramref name="sandboxingFlags"/>.</summary>
    public FrameContext(Element frame, SandboxingFlagSet sandboxingFlags)
    {
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        TargetName = frame.GetAttribute("name") ?? "";
        Document = BuildBlankDocument();
        Document.Mode = QuirksMode.Quirks;
        Document.IsInitialAboutBlank = true;
        Document.ApplySandboxingFlags(sandboxingFlags);
        Document.InitializeVisibilityState(frame.OwnerDocument?.VisibilityState ?? DocumentVisibilityState.Visible);
        DocumentUrl = "about:blank";
        History.Navigate(DocumentUrl, new DocumentRequest.Host());
        Document.SetUrl(AboutBlank, frame.OwnerDocument?.BaseUrl);
        Containers.AddOrUpdate(Document, this);
        HtmlFocus.SetContainer(Document, frame);
    }

    public Element Frame
    {
        get;
    }
    public Document Document
    {
        get; private set;
    }
    public string DocumentUrl
    {
        get; private set;
    }

    /// <summary>The opaque origin the shown document has whatever its URL, such as an error document's, or null
    /// when its URL, or its container for about:blank and about:srcdoc, gives its origin.</summary>
    public Url.Origin? OpaqueOrigin
    {
        get; private set;
    }

    /// <summary>HTML navigable target name: the frame's <c>name</c> attribute when the navigable was created or
    /// the attribute last changed, or the <c>window.name</c> its last window set. It outlives each window.</summary>
    public string TargetName { get; set; }

    /// <summary>True once the frame's src or srcdoc has been processed for this navigable, so the
    /// parser-inserted frame pass does not process it again.</summary>
    public bool AttributesProcessed { get; set; }

    /// <summary>True until the frame shows a document other than its initial about:blank.</summary>
    public bool ShowsInitialDocument => Document.IsInitialAboutBlank;

    /// <summary>The history of this child navigable, shared by the active window.</summary>
    public SessionHistory History { get; private set; } = new(SessionHistory.DefaultMaxEntries);

    public static bool IsFrameElement(Element element) => element.LocalName.Equals("iframe", StringComparison.OrdinalIgnoreCase)
        || element.LocalName.Equals("frame", StringComparison.OrdinalIgnoreCase);

    /// <summary>Shows <paramref name="document"/>, created for <paramref name="url"/>
    /// and restricted by <paramref name="sandboxingFlags"/>, in the frame. <paramref name="opaqueOrigin"/>
    /// is the document's origin when it is opaque whatever the URL, as for an error document; null when
    /// the URL, or the container for about:blank and about:srcdoc, gives the origin.</summary>
    /// <exception cref="ArgumentException"><paramref name="opaqueOrigin"/> is not opaque.</exception>
    public void Replace(Document document, string url, SandboxingFlagSet sandboxingFlags, Url.Origin? opaqueOrigin) =>
        Replace(document, url, sandboxingFlags, opaqueOrigin, null);

    /// <summary>Commit a document with the history prepared by its navigation.
    /// A frame attribute change creates an entry when the response arrives.</summary>
    public void Replace(Document document, string url, SandboxingFlagSet sandboxingFlags, Url.Origin? opaqueOrigin, SessionHistory? pending)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (opaqueOrigin is { IsOpaque: false })
        {
            throw new ArgumentException("The origin is not opaque.", nameof(opaqueOrigin));
        }

        if (pending is null)
        {
            pending = History.Fork();
            var plan = HtmlNavigation.Plan(History.Reload(), url,
                Document.ReadyState == DocumentReadyState.Complete ? NavigationHistoryBehavior.Auto : NavigationHistoryBehavior.Replace,
                ShowsInitialDocument);
            _ = plan.Replace
                ? pending.Replace(url, new DocumentRequest.Host())
                : pending.Navigate(url, new DocumentRequest.Host());
        }
        else if (pending.Current != url)
        {
            pending.Redirect(url, pending.CurrentEntry.Request);
        }

        if (ShowsInitialDocument)
        {
            pending.OmitInitialDocument();
        }

        History = pending;
        OpaqueOrigin = opaqueOrigin;
        document.ApplySandboxingFlags(sandboxingFlags);
        document.InitializeVisibilityState(Frame.OwnerDocument?.VisibilityState ?? DocumentVisibilityState.Visible);
        // An about:blank or about:srcdoc document takes the container's base URL as its about base URL.
        document.SetUrl(Url.UrlParser.Parse(url) is { IsOk: true } parsed ? parsed.Value : AboutBlank, Frame.OwnerDocument?.BaseUrl);
        Document = document;
        DocumentUrl = url;
        Containers.AddOrUpdate(document, this);
        HtmlFocus.SetContainer(document, Frame);
    }

    /// <summary>The frame element whose nested document is <paramref name="document"/>; null for a top-level document.</summary>
    public static Element? FrameOf(Document document) =>
        Containers.TryGetValue(document, out var context) && ReferenceEquals(context.Document, document) ? context.Frame : null;

    /// <summary>The URL of the frame document <paramref name="document"/>; null for a top-level document.</summary>
    public static string? FrameDocumentUrl(Document document) =>
        Containers.TryGetValue(document, out var context) && ReferenceEquals(context.Document, document) ? context.DocumentUrl : null;

    /// <summary>HTML "ancestor origins list": the origins of the documents that
    /// contain <paramref name="document"/>, nearest first. Empty for a top-level document.</summary>
    public static IReadOnlyList<string> AncestorOrigins(Document document)
    {
        var origins = new List<string>();
        for (var container = Containers.TryGetValue(document, out var frame) ? frame.Frame.OwnerDocument : null;
            container is not null;
            container = Containers.TryGetValue(container, out frame) ? frame.Frame.OwnerDocument : null)
        {
            origins.Add(container.SandboxedOrigin is null ? DocumentAddress.For(container)?.Origin ?? "null" : "null");
        }

        return origins;
    }

    /// <summary>HTML "create a new browsing context and document": the initial
    /// about:blank document, which allows declarative shadow roots.</summary>
    public static Document BuildBlankDocument()
    {
        var doc = new Document { IsHtml = true, AllowDeclarativeShadowRoots = true };
        var html = doc.CreateElement("html");
        html.AppendChild(doc.CreateElement("head"));
        html.AppendChild(doc.CreateElement("body"));
        doc.AppendChild(html);
        return doc;
    }
}
