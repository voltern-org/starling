// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Common;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net;

/// <summary>The document a resource is fetched for.</summary>
/// <param name="Url">The document's URL.</param>
/// <param name="Origin">The document's one origin record, so an opaque origin matches only itself.</param>
/// <param name="Csp">The document's CSP list, which every fetch checks.</param>
/// <param name="LocalFiles">Decides, and logs when it refuses, every read of a <c>file:</c> URL for the document.</param>
/// <param name="ReferrerPolicy">The policy each request takes when it starts: the document's, or the initiating element's.</param>
public sealed record FetchClient(StarlingUrl Url, Origin Origin, CspList Csp, LocalFileGuard LocalFiles, LiveReferrerPolicy ReferrerPolicy)
{
    public EmbedderPolicy EmbedderPolicy { get; init; }

    public ResourceTimingTarget Timing { get; init; }

    internal ResourcePreloads? Preloads { get; init; }

    /// <summary>The service worker that answers the document's subresource requests, or
    /// null when none can. It decides at each request whether a worker controls the document.</summary>
    public required ServiceWorkerFetchHandler? ServiceWorker { get; init; }
}

/// <summary>A subresource response body.</summary>
/// <param name="Bytes">The body, at most <see cref="GuardedFetch.MaxResponseBytes"/> long.</param>
/// <param name="ContentType">The Content-Type header, or null without one.</param>
/// <param name="CorsSameOrigin">False when the response was opaque.</param>
/// <param name="Url">The response's URL, after redirects. Relative URLs in the body resolve against it.</param>
public sealed record SubresourceBody(byte[] Bytes, string? ContentType, bool CorsSameOrigin, StarlingUrl Url);

/// <summary>A frame's document response.</summary>
/// <param name="Bytes">The body, at most <see cref="GuardedFetch.MaxResponseBytes"/> long.</param>
/// <param name="Status">The HTTP status, or null for a response that did not come over HTTP, such as a file.</param>
/// <param name="Headers">The response headers. A file has only the <c>Content-Type</c> its extension implies, if any.</param>
/// <param name="Url">The URL after redirects. The document takes its URL and origin from it.</param>
public sealed record DocumentBody(byte[] Bytes, int? Status, HttpHeaders Headers, StarlingUrl Url)
{
    /// <summary>The values of the <c>X-Frame-Options</c> headers.</summary>
    public IReadOnlyList<string> XFrameOptions => Headers.GetAll("X-Frame-Options");

    /// <summary>The policies that the response's CSP headers deliver.</summary>
    public ImmutableArray<ContentSecurityPolicy> Policies { get; } = CspList.PoliciesOf(Headers);

}

/// <summary>
/// The one fetch path for what a document loads: its style sheets, scripts,
/// fonts, images and frame documents. Redirects follow the Fetch Standard's
/// per-hop rules, responses are capped at <see cref="MaxResponseBytes"/>,
/// the request timeout bounds the body, and the client's
/// <see cref="LocalFileGuard"/> decides every <c>file:</c> read.
/// </summary>
public static class GuardedFetch
{
    public const int MaxResponseBytes = 64 * 1024 * 1024;

    // Fetch §4.1 selects the default Accept header by destination.
    public static string ScriptAccept(RequestDestination destination) => destination switch
    {
        RequestDestination.Json => "application/json,*/*;q=0.5",
        RequestDestination.Style => "text/css,*/*;q=0.1",
        RequestDestination.Text => "text/plain,*/*;q=0.5",
        _ => "*/*",
    };

    /// <summary>Fetches a subresource of <paramref name="client"/>'s document.</summary>
    /// <param name="http">Supplies the client for an HTTP(S) or <c>blob:</c> URL. Not called otherwise.</param>
    /// <param name="url">The resource's URL.</param>
    /// <param name="client">The document the resource is fetched for.</param>
    /// <param name="mode">The element's CORS settings.</param>
    /// <param name="accept">The <c>Accept</c> header.</param>
    /// <param name="metadata">The request's destination, nonce and parser metadata, for the CSP check.</param>
    /// <param name="cache">The request's cache mode. It applies to HTTP(S) requests only.</param>
    /// <param name="ct">Cancels the fetch, which then throws <see cref="OperationCanceledException"/>.</param>
    public static async Task<Result<SubresourceBody, string>> FetchSubresourceAsync(
        Func<StarlingHttpClient> http, StarlingUrl url, FetchClient client, CorsSettings mode, string accept,
        RequestMetadata metadata, RequestCache cache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(client);
        // [Fetch] main fetch checks CSP before it answers a data: or file: URL too.
        // The network path checks every hop itself.
        var integrity = metadata.IntegrityMetadata ?? "";
        if ((url.IsData || url.IsFile) && client.Csp.BlocksRequest(metadata, integrity, url, url, 0))
        {
            return Result<SubresourceBody, string>.Err(CspList.BlockedMessage);
        }

        if (url.IsData)
        {
            if (!DataUrl.TryDecode(url, out var payload) || payload.Bytes.Length > MaxResponseBytes)
            {
                return Result<SubresourceBody, string>.Err("The data: URL is malformed or too large.");
            }
            return integrity.Length > 0 && !Integrity.Matches(payload.Bytes, integrity)
                ? Result<SubresourceBody, string>.Err("The data does not match the request's integrity metadata.")
                : Result<SubresourceBody, string>.Ok(new SubresourceBody(payload.Bytes, payload.MediaType, true, url));
        }

        if (url.IsFile)
        {
            // A file: document has an opaque origin, so a CORS request reads a file
            // only under a directory grant. That response counts as same-origin,
            // which is what lets script read the style sheet or image it gives.
            var cors = mode != CorsSettings.NoCors;
            var file = cors
                ? await client.LocalFiles.ReadAsync(url, MaxResponseBytes, ct).ConfigureAwait(false)
                : await client.LocalFiles.EmbedAsync(url, MaxResponseBytes, ct).ConfigureAwait(false);
            if (file.IsErr)
            {
                return Result<SubresourceBody, string>.Err(file.Error);
            }
            return integrity.Length > 0 && (!cors || !Integrity.Matches(file.Value, integrity))
                ? Result<SubresourceBody, string>.Err("The file failed the request's integrity check.")
                : Result<SubresourceBody, string>.Ok(new SubresourceBody(file.Value, null, cors, url));
        }

        if (!url.IsHttp && !url.IsHttps && !url.IsBlob)
        {
            return Result<SubresourceBody, string>.Err($"The {url.Scheme}: scheme cannot be fetched.");
        }

        var request = Request(url, client, accept,
            mode == CorsSettings.NoCors ? RequestMode.NoCors : RequestMode.Cors,
            mode == CorsSettings.Anonymous ? RequestCredentials.SameOrigin : RequestCredentials.Include, metadata, cache);
        var response = await http().FetchSubresourceAsync(request, MaxResponseBytes, ct).ConfigureAwait(false);
        if (response.IsErr)
        {
            return Result<SubresourceBody, string>.Err(response.Error.Message);
        }

        if (response.Value.Status is < 200 or >= 300)
        {
            return Result<SubresourceBody, string>.Err($"HTTP {response.Value.Status}");
        }

        return Result<SubresourceBody, string>.Ok(
            new SubresourceBody(response.Value.Body, response.Value.ContentType, response.Value.Type != ResponseType.Opaque, response.Value.Url));
    }

    /// <summary>Fetches the document of a frame in <paramref name="client"/>'s document.
    /// A response displays whatever its status. Every failure, a refused redirect
    /// included, is the same error.</summary>
    /// <param name="http">The client for an HTTP(S), <c>blob:</c> or <c>data:</c> URL, or null when the page has none.</param>
    /// <param name="url">The frame's URL.</param>
    /// <param name="blobEntry">The entry <paramref name="url"/>, a <c>blob:</c> URL, named when the frame's
    /// container parsed it, or null to resolve it at fetch time.</param>
    /// <param name="post">The form data an HTTP(S) request sends by POST, or null for a GET.</param>
    /// <param name="client">The document that contains the frame, whose policies check every hop.</param>
    /// <param name="destination">The frame's request destination: <c>iframe</c> or <c>frame</c>.</param>
    /// <param name="frameSite">The host's limit on frame document sites, or null for any site.</param>
    /// <param name="serviceWorker">Asks a service worker for the document, or null when none can answer it.</param>
    /// <param name="ct">Cancels the fetch, which then throws <see cref="OperationCanceledException"/>.</param>
    public static async Task<Result<DocumentBody, string>> FetchDocumentAsync(
        StarlingHttpClient? http, StarlingUrl url, BlobUrlEntry? blobEntry, DocumentPost? post, FetchClient client, RequestDestination destination,
        Site? frameSite, ServiceWorkerFetchHandler? serviceWorker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(client);
        var metadata = RequestMetadata.ScriptApi(destination);
        if (url.IsFile)
        {
            // Local files bypass the network request's site check and have opaque origins.
            if (frameSite is not null)
            {
                return Result<DocumentBody, string>.Err($"'{url}' is outside the site {frameSite}.");
            }

            if (client.Csp.BlocksRequest(metadata, "", url, url, 0))
            {
                return Result<DocumentBody, string>.Err(CspList.BlockedMessage);
            }

            var file = await client.LocalFiles.EmbedAsync(url, MaxResponseBytes, ct).ConfigureAwait(false);
            return file.IsErr
                ? Result<DocumentBody, string>.Err(file.Error)
                : Result<DocumentBody, string>.Ok(new DocumentBody(file.Value, null, FileHeaders(url), url));
        }

        if (!url.IsHttp && !url.IsHttps && !url.IsBlob && !url.IsData)
        {
            return Result<DocumentBody, string>.Err($"A frame does not fetch a {url.Scheme}: URL.");
        }

        if (http is null)
        {
            return Result<DocumentBody, string>.Err("The page has no HTTP client.");
        }

        var request = FrameRequest(url, blobEntry, post, client, metadata, frameSite, serviceWorker);
        var response = await http.FetchDocumentAsync(request, MaxResponseBytes, ct).ConfigureAwait(false);
        if (response.IsErr)
        {
            return Result<DocumentBody, string>.Err(response.Error.Message);
        }

        var fetchedUrl = response.Value.Url;
        return Result<DocumentBody, string>.Ok(new DocumentBody(
            response.Value.Body, fetchedUrl.IsHttp || fetchedUrl.IsHttps ? response.Value.Status : null, response.Value.Headers, fetchedUrl));
    }

    internal static NetworkRequest FrameRequest(StarlingUrl url, BlobUrlEntry? blobEntry, DocumentPost? post,
        FetchClient client, RequestMetadata metadata, Site? frameSite, ServiceWorkerFetchHandler? serviceWorker)
    {
        var request = Request(url, client, "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            RequestMode.Navigate, RequestCredentials.Include, metadata, RequestCache.Default) with
        { BlobUrlEntry = blobEntry, ServiceWorker = serviceWorker, TopLevelSite = frameSite };
        if (post is not null && (url.IsHttp || url.IsHttps))
        {
            request.Headers.Set("Content-Type", post.ContentType);
            request = request with { Method = "POST", Body = post.Body };
        }

        return request;
    }

    /// <summary>Reads the regular file at <paramref name="path"/>, following links.
    /// Refuses a directory, device, pipe or socket without reading from it, and a
    /// file longer than <paramref name="maxBytes"/>. A page's reads come through
    /// <see cref="LocalFileGuard"/>; only a file the host chose is read directly.</summary>
    /// <param name="path">The file's path.</param>
    /// <param name="maxBytes">The largest file to read.</param>
    /// <param name="ct">Cancels the read, which then throws <see cref="OperationCanceledException"/>.</param>
    public static async Task<Result<byte[], string>> ReadRegularFileAsync(string path, int maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            var info = new FileInfo(path);
            // A link reports the length of its own target path, so check the file it leads to.
            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            {
                info = target;
            }

            if (!info.Exists)
            {
                return Result<byte[], string>.Err($"{info.FullName} is not a regular file.");
            }

            if (info.Length > maxBytes)
            {
                return Result<byte[], string>.Err($"{info.FullName} is larger than {maxBytes} bytes.");
            }

            // Pipes, devices and sockets report no length, and opening a pipe to read
            // waits for a writer. Opening for read and write never waits, so an empty
            // entry opens that way and its handle shows what it is before any read.
            var access = info.Length == 0 ? FileAccess.ReadWrite : FileAccess.Read;
            using var handle = File.OpenHandle(info.FullName, FileMode.Open, access, FileShare.Read, FileOptions.Asynchronous);
            if (handle.Type != FileHandleType.RegularFile)
            {
                return Result<byte[], string>.Err($"{info.FullName} is not a regular file.");
            }

            var length = RandomAccess.GetLength(handle);
            if (length > maxBytes)
            {
                return Result<byte[], string>.Err($"{info.FullName} is larger than {maxBytes} bytes.");
            }

            var bytes = new byte[length];
            var filled = 0;
            int read;
            while (filled < bytes.Length
                && (read = await RandomAccess.ReadAsync(handle, bytes.AsMemory(filled), filled, ct).ConfigureAwait(false)) > 0)
            {
                filled += read;
            }

            return Result<byte[], string>.Ok(filled == bytes.Length ? bytes : bytes[..filled]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<byte[], string>.Err(ex.Message);
        }
    }

    public static NetworkRequest Request(
        StarlingUrl url, FetchClient client, string accept, RequestMode mode, RequestCredentials credentials, RequestMetadata metadata,
        RequestCache cache)
    {
        var headers = new HttpHeaders();
        headers.Set("Accept", accept);
        return new NetworkRequest
        {
            Method = "GET",
            Url = url,
            BlobUrlEntry = null,
            Headers = headers,
            Body = null,
            Origin = client.Origin,
            Preloads = client.Preloads,
            Timing = client.Timing with
            {
                InitiatorType = metadata.InitiatorType ?? client.Timing.InitiatorType,
                RenderBlocking = metadata.RenderBlocking || client.Timing.RenderBlocking,
            },
            Referrer = client.Url is { IsHttp: true } or { IsHttps: true } ? client.Url : null,
            ReferrerPolicy = client.ReferrerPolicy.Value,
            EmbedderPolicy = client.EmbedderPolicy,
            Mode = mode,
            Trigger = RequestTrigger.Page,
            Credentials = credentials,
            Redirect = RequestRedirect.Follow,
            Cache = cache,
            Integrity = metadata.IntegrityMetadata ?? "",
            UnsafeRequest = false,
            HttpsOnly = false,
            Keepalive = false,
            Metadata = metadata,
            Csp = client.Csp,
            LocalFiles = client.LocalFiles,
            ServiceWorker = mode == RequestMode.Navigate ? null : client.ServiceWorker,
        };
    }

    private static HttpHeaders FileHeaders(StarlingUrl url)
    {
        var headers = new HttpHeaders();
        if (LocalFileGuard.ContentTypeOf(url) is { } type)
        {
            headers.Set("Content-Type", type);
        }

        return headers;
    }
}
