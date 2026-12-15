// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Common;
using Starling.Dom;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Fetch;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

public static partial class IFrameBinding
{
    private static readonly ConditionalWeakTable<Element, CancellationTokenSource> FrameFetches = new();
    private static readonly Lock FrameFetchLock = new();

    // Starts the frame's document fetch, which the page's end also aborts. A
    // fetch still in flight for the frame is aborted.
    private static CancellationTokenSource BeginFrameFetch(Element frame, CancellationToken page)
    {
        var fetch = CancellationTokenSource.CreateLinkedTokenSource(page);
        lock (FrameFetchLock)
        {
            if (FrameFetches.TryGetValue(frame, out var previous))
            {
                previous.Cancel();
            }

            FrameFetches.AddOrUpdate(frame, fetch);
        }

        return fetch;
    }

    /// <summary>HTML "abort a document and its descendants" for the frames of <paramref name="document"/> still
    /// loading their documents: each load stops without a <c>load</c> event.</summary>
    internal static void AbortFrameFetches(Document document)
    {
        lock (FrameFetchLock)
        {
            var aborted = new List<(Element Frame, CancellationTokenSource Fetch)>();
            foreach (var (frame, fetch) in FrameFetches)
            {
                if (ReferenceEquals(frame.OwnerDocument, document))
                {
                    aborted.Add((frame, fetch));
                }
            }

            foreach (var (frame, fetch) in aborted)
            {
                FrameFetches.Remove(frame);
                fetch.Cancel();
            }
        }
    }

    private static void AbortFrameFetch(Element frame)
    {
        lock (FrameFetchLock)
        {
            if (FrameFetches.TryGetValue(frame, out var fetch))
            {
                FrameFetches.Remove(frame);
                fetch.Cancel();
            }
        }
    }

    // Only the fetch's own completion disposes it, after the table lets go of
    // it, so a cancel never meets a disposed source.
    private static void EndFrameFetch(Element frame, CancellationTokenSource fetch)
    {
        lock (FrameFetchLock)
        {
            if (FrameFetches.TryGetValue(frame, out var current) && ReferenceEquals(current, fetch))
            {
                FrameFetches.Remove(frame);
            }
        }

        fetch.Dispose();
    }

    // Built on the event loop: the fetch runs on a worker, which must not read the realm.
    // [Fetch] the request takes a copy of the container's policies when it starts.
    private static FetchClient? FrameClient(JsRealm parentRealm, ParentEnv parent, Element frame) =>
        ParseUrl(parent.DocumentUrl) is { } documentUrl
            ? new FetchClient(documentUrl, WindowProxies.OriginOf(parentRealm), EnvironmentPolicies.ForElement(parentRealm, frame).Snapshot(),
                EnvironmentLocalFiles.Of(parentRealm, frame.OwnerDocument ?? throw new InvalidOperationException("The frame has no document.")),
                new LiveReferrerPolicy(Js.Hosting.DocumentReferrers.ForElement(frame)))
            {
                EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(frame.OwnerDocument),
                ServiceWorker = null,
            }
            : null;

    // HTML navigation params: a navigation a document starts sends that document's origin,
    // referrer and referrer policy. The container's policies still decide frame-src.
    private static FetchClient InitiatorClient(JsRealm parentRealm, Element frame, Js.Hosting.NavigationInitiator initiator) =>
        new(initiator.Creator.Url, initiator.Origin, EnvironmentPolicies.ForElement(parentRealm, frame).Snapshot(),
            EnvironmentLocalFiles.Of(parentRealm, frame.OwnerDocument ?? throw new InvalidOperationException("The frame has no document.")),
            new LiveReferrerPolicy(initiator.ReferrerPolicy))
        {
            EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(frame.OwnerDocument),
            ServiceWorker = null,
        };

    // frame-src checks the URL and every redirect hop inside the guarded fetch.
    // blob is the entry a blob: URL named when the container parsed it. post is the
    // form data of a submission that targets the frame.
    private static Task<Result<DocumentBody, string>> FetchFrameDocumentAsync(
        FetchClient? client, ParentEnv parent, string url, BlobUrlEntry? blob, DocumentPost? post, Element frame, string resultingClientId,
        string replacesClientId, CancellationToken ct) =>
        client is not null && ParseUrl(url) is { } target
            ? GuardedFetch.FetchDocumentAsync(parent.Http, target, blob, post, client, FrameDestination(frame),
                parent.State.TopLevel.FrameSite, ServiceWorkerFetch.ForNavigation(parent.State.ServiceWorkers, resultingClientId, replacesClientId), ct)
            : Task.FromResult(Result<DocumentBody, string>.Err($"'{url}' is not a URL."));

    // A script of a frame document that no fetch started before its turn: a
    // file: script, which the local file guard reads, or one whose src changed.
    private static string FetchFrameScript(
        BrowsingContext ctx, ParentEnv parent, string frameUrl, string url, Element script, CorsSettings mode, CancellationToken ct) =>
        FetchFrameScriptAsync(ctx, parent, frameUrl, url, script, mode, ct).GetAwaiter().GetResult();

    /// <summary>The text of a frame document's script. A module script's
    /// response must have a JavaScript MIME type ([HTML] "fetch a single module script").</summary>
    /// <exception cref="IOException">The URL does not parse or the fetch failed.</exception>
    private static async Task<string> FetchFrameScriptAsync(
        BrowsingContext ctx, ParentEnv parent, string frameUrl, string url, Element script, CorsSettings mode, CancellationToken ct)
    {
        if (ParseUrl(url) is not { } target || ParseUrl(frameUrl) is not { } documentUrl || ctx.Runtime is not { } runtime)
        {
            throw new IOException($"'{url}' is not a URL.");
        }

        // HTML "prepare the script element": the parser's request carries the element's nonce.
        var csp = Js.Hosting.DocumentCsp.ForElement(script) ?? EnvironmentPolicies.Of(runtime.Realm, ctx.Document);
        var metadata = new Net.Csp.RequestMetadata(
            Net.Csp.RequestDestination.Script, ReflectedAttributes.GetNonce(script), Net.Csp.ParserMetadata.ParserInserted);
        var client = new FetchClient(documentUrl, WindowProxies.OriginOf(runtime.Realm), csp.Snapshot(), EnvironmentLocalFiles.Of(runtime.Realm, ctx.Document),
            Js.Hosting.DocumentReferrers.LivePolicyOf(ctx.Document))
        {
            EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(ctx.Document),
            ServiceWorker = ServiceWorkerFetch.ForDocument(ctx.Document),
        };
        var fetched = await GuardedFetch.FetchSubresourceAsync(
            () => parent.Http ?? throw new InvalidOperationException("The page has no HTTP client."),
            target, client, mode, "*/*", metadata, RequestCache.Default, ct).ConfigureAwait(false);
        if (fetched.IsErr)
        {
            throw new IOException(fetched.Error);
        }

        var contentType = fetched.Value.ContentType ?? (fetched.Value.Url.IsFile ? LocalFileGuard.ContentTypeOf(fetched.Value.Url) : null);
        // A frame fetches only its module scripts in CORS mode.
        if (mode != CorsSettings.NoCors
            && (contentType is null || MimeTypeRecord.Parse(contentType) is not { } type || !MimeSniffing.IsJavaScript(type)))
        {
            throw new IOException($"The module script {url} has the MIME type '{contentType}', which is not a JavaScript MIME type.");
        }

        return Encoding.UTF8.GetString(fetched.Value.Bytes);
    }

    private static StarlingUrl? ParseUrl(string url) => Url.UrlParser.Parse(url) is { IsOk: true } parsed ? parsed.Value : null;

    // Whether the document of element may embed url, which the local file guard
    // decides and logs. A URL that does not parse is not a file.
    private static bool MayEmbed(JsRealm realm, Element element, string url) =>
        ParseUrl(url) is not { IsFile: true } target
        || EnvironmentLocalFiles.Of(realm, element.OwnerDocument ?? throw new InvalidOperationException("The element has no document.")).MayEmbed(target);
}
