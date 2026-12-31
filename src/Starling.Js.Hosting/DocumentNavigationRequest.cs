// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Net;
using Starling.Net.Fetch;

namespace Starling.Js.Hosting;

/// <summary>A navigation that a page started and only the host can finish, because it needs another document.
/// The page has already fired <c>navigate</c> and no listener canceled or intercepted it.</summary>
public abstract record DocumentNavigationRequest
{
    private DocumentNavigationRequest()
    {
    }

    /// <summary>Reports the committed document to the initiator, or null if the host abandoned the load.</summary>
    public void Complete(Document? document)
    {
        if (this is Load load)
        {
            load.Initiator.NavigationCompleted?.Invoke(document);
        }
    }

    /// <summary>Load <paramref name="Url"/>. <paramref name="Replace"/> replaces the current history entry
    /// instead of adding one. <see cref="Post"/> is the body of a POST form submission.</summary>
    public sealed record Load(string Url, bool Replace) : DocumentNavigationRequest
    {
        public FormPostBody? Post { get; init; }

        /// <summary>[URL] The entry a <c>blob:</c> URL named when the navigation started; null otherwise.</summary>
        public BlobUrlEntry? Blob { get; init; }

        /// <summary>The document that started the navigation, whose URL and policy decide the referrer.</summary>
        public required NavigationInitiator Initiator { get; init; }
    }

    /// <summary>Load the current entry again with the request that loaded it. <paramref name="UserActivation"/> is
    /// true when a user activation started the reload.</summary>
    public sealed record Reload(bool UserActivation) : DocumentNavigationRequest;

    /// <summary>Move <paramref name="Delta"/> entries through the session history, to an entry of another document,
    /// and load it with the request that first loaded it. <paramref name="UserActivation"/> is true when a user
    /// activation started the traversal.</summary>
    public sealed record Traverse(int Delta, bool UserActivation) : DocumentNavigationRequest;

    /// <summary>HTML "evaluate a <c>javascript:</c> URL": replace the document with <paramref name="Html"/>, the
    /// string the URL's script evaluated to, at the current URL and in <paramref name="Creator"/>'s origin.</summary>
    public sealed record JavaScriptResult(string Html, CreatorEnvironment Creator) : DocumentNavigationRequest;
}

/// <summary>The encoded entries of a POST form submission. <paramref name="ContentType"/> includes any
/// multipart boundary.</summary>
public sealed record FormPostBody(IReadOnlyList<FormEntry> Entries, ReadOnlyMemory<byte> Body, string ContentType);

/// <summary>The document that starts a navigation, as HTML "navigate" records it in the request.</summary>
/// <param name="Origin">The document's origin, which <c>Origin</c> and <c>Sec-Fetch-Site</c> report.</param>
/// <param name="Referrer">The document's URL, or null when it is not an HTTP(S) URL and so sends no referrer.</param>
/// <param name="ReferrerPolicy">The policy of the element that started the navigation, else the document's.</param>
/// <param name="UserActivation">True when a user activation started the navigation, as a click on a link does.</param>
public sealed record NavigationInitiator(Url.Origin Origin, Url.Url? Referrer, ReferrerPolicy ReferrerPolicy, bool UserActivation)
{
    /// <summary>Identifies the requesting document for nested resource timing
    /// without retaining a detached page through session history.</summary>
    public WeakReference<Document>? SourceDocument { get; init; }

    /// <summary>The initiating document's origin, URL and base URL.</summary>
    public required CreatorEnvironment Creator { get; init; }

    /// <summary>A worker that requested a navigation needs the resulting document, including after redirects.</summary>
    public Action<Document?>? NavigationCompleted { get; init; }
}
