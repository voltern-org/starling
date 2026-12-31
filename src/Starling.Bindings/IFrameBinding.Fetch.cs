// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using Starling.Common;
using Starling.Common.Encoding;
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

    /// <summary>True while a navigation of <paramref name="frame"/> waits for its response.</summary>
    internal static bool HasOngoingNavigation(Element frame) => FrameFetches.TryGetValue(frame, out _);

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
    private static FetchClient? FrameClient(JsRealm parentRealm, ParentEnv parent, Element frame, bool initiatedByContainer = true) =>
        ParseUrl(parent.DocumentUrl) is { } documentUrl
            ? new FetchClient(documentUrl, WindowProxies.OriginOf(parentRealm), EnvironmentPolicies.ForElement(parentRealm, frame).Snapshot(),
                EnvironmentLocalFiles.Of(parentRealm, frame.OwnerDocument ?? throw new InvalidOperationException("The frame has no document.")),
                new LiveReferrerPolicy(Js.Hosting.DocumentReferrers.ForElement(frame)))
            {
                EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(frame.OwnerDocument),
                Timing = initiatedByContainer ? PerformanceBinding.ResourceTimingsFor(parentRealm, frame.LocalName) : default,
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
            Timing = initiator.SourceDocument is { } source && source.TryGetTarget(out var document)
                && ReferenceEquals(document, frame.OwnerDocument)
                ? PerformanceBinding.ResourceTimingsFor(parentRealm, frame.LocalName) : default,
            ServiceWorker = null,
        };

    private sealed record FrameResponse(DocumentBody Body)
    {
        public FrameInput? Input { get; init; }

        /// <summary>The encoding the frame's HTML document inherits from its container, or null.</summary>
        public string? ParentEncoding { get; init; }
    }

    private sealed class FrameInput : IAsyncDisposable
    {
        private readonly StarlingHttpClient.DocumentTransfer _transfer;
        private readonly HtmlStreamDecoder _decoder;
        private readonly CancellationTokenSource _deadline;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _abort;
        private int _closed;

        public FrameInput(StarlingHttpClient.DocumentTransfer transfer, HtmlStreamDecoder decoder, DecodedHtml first, string type,
            CancellationTokenSource deadline, CancellationToken ct)
        {
            _transfer = transfer;
            _decoder = decoder;
            First = type == "text/plain" ? new NavigationContent.Text(first, type) : new NavigationContent.Html(first);
            if (_decoder.Complete)
            {
                _transfer.Response.CompleteTiming(_decoder.BytesRead);
            }
            _deadline = deadline;
            _token = deadline.Token;
            // A removed frame need not receive another event-loop turn.
            _abort = ct.Register(Close);
        }

        public NavigationContent First { get; }
        public bool Complete => _decoder.Complete;
        public async Task<DecodedHtml> ReadAsync()
        {
            var part = await _decoder.ReadAsync(_token).ConfigureAwait(false);
            if (_decoder.Complete)
            {
                _transfer.Response.CompleteTiming(_decoder.BytesRead);
            }
            return part;
        }

        public void Close() => _ = DisposeAsync().AsTask();

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            _abort.Unregister();
            _deadline.Cancel();
            _deadline.Dispose();
            return _transfer.DisposeAsync();
        }
    }

    // frame-src checks the URL and every redirect hop inside the guarded fetch.
    // blob is the entry a blob: URL named when the container parsed it. post is the
    // form data of a submission that targets the frame.
    private static async Task<Result<FrameResponse, string>> FetchFrameDocumentAsync(
        FetchClient? client, ParentEnv parent, string url, BlobUrlEntry? blob, DocumentPost? post, Net.Csp.RequestDestination destination,
        string resultingClientId, string replacesClientId, SandboxingFlagSet sandbox, string containerEncoding, CancellationToken ct)
    {
        if (client is null || ParseUrl(url) is not { } target)
        {
            return Result<FrameResponse, string>.Err($"'{url}' is not a URL.");
        }

        var site = parent.State.TopLevel.FrameSite;
        var worker = ServiceWorkerFetch.ForNavigation(parent.State.ServiceWorkers, resultingClientId, replacesClientId);
        if (parent.Http is not { } http || !(target.IsHttp || target.IsHttps)
            || destination is Net.Csp.RequestDestination.Object or Net.Csp.RequestDestination.Embed
            || sandbox.Has(SandboxingFlag.Scripts))
        {
            var buffered = await GuardedFetch.FetchDocumentAsync(parent.Http, target, blob, post, client, destination, site, worker, ct).ConfigureAwait(false);
            return buffered.IsOk
                ? Result<FrameResponse, string>.Ok(new(buffered.Value) { ParentEncoding = InheritedEncoding(client, buffered.Value, sandbox, containerEncoding) })
                : Result<FrameResponse, string>.Err(buffered.Error);
        }

        var request = GuardedFetch.FrameRequest(target, blob, post, client, Net.Csp.RequestMetadata.ScriptApi(destination), site, worker);
        var opened = await http.OpenDocumentAsync(request, GuardedFetch.MaxResponseBytes, ct).ConfigureAwait(false);
        if (opened.IsErr)
        {
            return Result<FrameResponse, string>.Err(opened.Error.Message);
        }

        var transfer = opened.Value;
        var response = transfer.Response;
        var headers = response.Headers;
        var body = new DocumentBody([], transfer.Url.IsHttp || transfer.Url.IsHttps ? response.Status : null, headers, transfer.Url);
        var parentEncoding = InheritedEncoding(client, body, sandbox, containerEncoding);
        CancellationTokenSource? deadline = null;
        var handedOff = false;
        try
        {
            if (body.Status is not (null or 204 or 205) && response.Body is { } stream
                && !ContentDisposition.IsAttachment(headers.GetFirst("Content-Disposition"))
                && NavigationResponses.StreamedDocumentType(headers) is { } type
                && !DocumentDirectives.SandboxFlags(body.Policies).Has(SandboxingFlag.Scripts))
            {
                if (long.TryParse(headers.GetFirst("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                    && length > GuardedFetch.MaxResponseBytes)
                {
                    return Result<FrameResponse, string>.Err($"The response body is larger than {GuardedFetch.MaxResponseBytes} bytes.");
                }

                deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(transfer.Timeout);
                var decoder = HtmlDecoding.OpenStream(stream, headers.GetLast("Content-Type"),
                    GuardedFetch.MaxResponseBytes, parentEncoding, plainText: type == "text/plain");
                var first = await decoder.ReadAsync(deadline.Token).ConfigureAwait(false);
                var input = new FrameInput(transfer, decoder, first, type, deadline, ct);
                handedOff = true;
                return Result<FrameResponse, string>.Ok(new(body) { Input = input, ParentEncoding = parentEncoding });
            }

            var bytes = await transfer.BufferAsync(ct).ConfigureAwait(false);
            return bytes.IsOk
                ? Result<FrameResponse, string>.Ok(new(body with { Bytes = bytes.Value }) { ParentEncoding = parentEncoding })
                : Result<FrameResponse, string>.Err(bytes.Error.Message);
        }
        finally
        {
            if (!handedOff)
            {
                deadline?.Dispose();
                await transfer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // The frame document's origin comes from its final URL, unless a sandbox makes it opaque.
    private static string? InheritedEncoding(FetchClient client, DocumentBody body, SandboxingFlagSet sandbox, string containerEncoding) =>
        HtmlEncodingSniffer.InheritedEncoding(containerEncoding,
            !sandbox.Has(SandboxingFlag.Origin) && !DocumentDirectives.SandboxFlags(body.Policies).Has(SandboxingFlag.Origin)
            && client.Origin.Equals(Url.Origin.Of(body.Url)));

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
        var fallback = Js.Hosting.ScriptSource.ClassicFallback(script);
        var csp = Js.Hosting.DocumentCsp.ForElement(script) ?? EnvironmentPolicies.Of(runtime.Realm, ctx.Document);
        var metadata = new Net.Csp.RequestMetadata(
            Net.Csp.RequestDestination.Script, ReflectedAttributes.GetNonce(script), Net.Csp.ParserMetadata.ParserInserted)
        {
            RenderBlocking = HtmlLinkElements.BlocksRendering(script, parserScript: true),
        };
        var client = new FetchClient(documentUrl, WindowProxies.OriginOf(runtime.Realm), csp.Snapshot(), EnvironmentLocalFiles.Of(runtime.Realm, ctx.Document),
            Js.Hosting.DocumentReferrers.LivePolicyOf(ctx.Document))
        {
            EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(ctx.Document),
            Timing = PerformanceBinding.ResourceTimingsFor(ctx.Document, "script"),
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

        return mode == CorsSettings.NoCors
            ? Js.Hosting.ScriptSource.FromResponse(fetched.Value.Bytes, contentType, !fetched.Value.CorsSameOrigin).ForClassic(fallback).Text
            : WhatwgDecoder.Utf8Decode(fetched.Value.Bytes);
    }

    private static StarlingUrl? ParseUrl(string url) => Url.UrlParser.Parse(url) is { IsOk: true } parsed ? parsed.Value : null;

    // Whether the document of element may embed url, which the local file guard
    // decides and logs. A URL that does not parse is not a file.
    private static bool MayEmbed(JsRealm realm, Element element, string url) =>
        ParseUrl(url) is not { IsFile: true } target
        || EnvironmentLocalFiles.Of(realm, element.OwnerDocument ?? throw new InvalidOperationException("The element has no document.")).MayEmbed(target);
}
