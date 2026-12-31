// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net.Csp;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>
/// The CSP list of a document's policy container. A document from a network
/// response has the list its response delivered. An about:blank or
/// about:srcdoc frame document has a copy of its container's list. Any other
/// document gets its own empty list on first use.
/// </summary>
public static class EnvironmentPolicies
{
    private static readonly Lock CreateLock = new();

    internal static CspList Of(JsRealm realm, Document document) =>
        DocumentCsp.For(document) ?? Create(document, WindowBinding.UrlFor(realm, document), () => EnvironmentOrigins.Of(realm, document));

    /// <summary>[Fetch] "fetch" step: a request takes a copy of its client's
    /// policies when it starts, so a policy added later does not apply to it.</summary>
    internal static CspList ForRequest(JsRealm realm, Document document) => Of(realm, document).Snapshot();

    /// <summary>The policies that govern a request <paramref name="element"/> starts.</summary>
    internal static CspList ForElement(JsRealm realm, Element element) =>
        DocumentCsp.ForElement(element) ?? Of(realm, element.OwnerDocument ?? throw new InvalidOperationException("The element has no document."));

    /// <summary>The list of a frame's document at <paramref name="url"/>, which
    /// is null when the frame's URL does not parse.</summary>
    public static CspList ForFrameDocument(Document document, Url.Url? url)
    {
        ArgumentNullException.ThrowIfNull(document);
        return DocumentCsp.For(document) ?? Create(document, url?.ToString() ?? "about:blank", () => url is null ? Origin.NewOpaque() : Origin.Of(url));
    }

    /// <summary>Gives <paramref name="document"/>, loaded from a response for
    /// <paramref name="url"/>, a new policy container with the response's
    /// policies and the policies of its parsed meta elements.</summary>
    internal static void OpenForResponse(Document document, string url, ImmutableArray<ContentSecurityPolicy> policies)
    {
        var self = UrlParser.Parse(url) is { IsOk: true } parsed
            ? CspSelfOrigin.Of(Origin.Of(parsed.Value), parsed.Value)
            : new CspSelfOrigin(Origin.NewOpaque(), null);
        DocumentCsp.Set(document, new CspList(self, policies));
        DocumentCsp.ApplyParsedMetaPolicies(document);
        InlineCsp.Enforce(document);
    }

    /// <summary>Gives an about:srcdoc <paramref name="document"/> a copy of its
    /// container's policy container, then the policies of its parsed meta elements.</summary>
    internal static void OpenInherited(Document document, string url)
    {
        Create(document, url, Origin.NewOpaque);
        DocumentCsp.ApplyParsedMetaPolicies(document);
        InlineCsp.Enforce(document);
    }

    /// <summary>HTML "determine navigation params policy container": a document at
    /// an about:, blob: or data: URL has a copy of <paramref name="creator"/>, its
    /// creator's policies, and the policies of its parsed meta elements.</summary>
    internal static void OpenInherited(Document document, CspList creator)
    {
        DocumentCsp.Set(document, creator.Clone());
        DocumentCsp.ApplyParsedMetaPolicies(document);
        InlineCsp.Enforce(document);
    }

    private static CspList Create(Document document, string url, Func<Origin> origin)
    {
        lock (CreateLock)
        {
            if (DocumentCsp.For(document) is { } created)
            {
                return created;
            }

            // HTML: an about:blank or srcdoc document inherits a copy of its
            // creator's policy container. A loop, as script sets the nesting depth.
            var source = document;
            var sourceUrl = url;
            while (HtmlNavigation.InheritsFrameEnvironment(sourceUrl)
                && DocumentCsp.For(source) is null
                && FrameContext.FrameOf(source)?.OwnerDocument is { } container)
            {
                source = container;
                sourceUrl = DocumentAddress.For(source)?.CurrentUrl ?? "";
            }

            CspList fresh;
            if (DocumentCsp.For(source) is { } inherited)
            {
                fresh = inherited.Clone();
            }
            else
            {
                var self = origin();
                fresh = new CspList(
                    UrlParser.Parse(url) is { IsOk: true } parsed ? CspSelfOrigin.Of(self, parsed.Value) : new CspSelfOrigin(self, null),
                    []);
            }

            DocumentCsp.Set(document, fresh);
            InlineCsp.Enforce(document);
            return fresh;
        }
    }
}
