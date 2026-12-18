// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using System.Collections.Immutable;
using Starling.Common;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Net.Permissions;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

public sealed partial class StarlingEngine
{
    // Fetch §5.1 fetch step 12: the Accept value of a document request.
    private const string DocumentAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    private static readonly LocalFileGuard NoNavigationFiles = new(LocalFileReads.None.Instance, static _ => { });

    /// <summary>Fetches the document of a top-level navigation: a <c>file:</c> URL reads the
    /// file as HTML, and an HTTP(S) URL is a navigation request. The request names who requested the
    /// document, with the referrer, policy and POST resource to send. userActivation is true when the
    /// user started this navigation, through the host or a page. A non-null top-level site refuses a URL or redirect
    /// location of another site.</summary>
    private async Task<Result<NavigationResponse, RenderError>> FetchTopLevelDocumentAsync(
        StarlingUrl url, DocumentRequest request, bool userActivation, RenderOptions options, StarlingHttpClient http, CancellationToken ct)
    {
        var site = options.TopLevelSite;
        if (request is DocumentRequest.Page { Post: not null } && !url.IsHttp && !url.IsHttps)
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError($"Cannot post to '{url.Scheme}' URLs."));
        }

        if (MatchesAboutBlank(url))
        {
            return Result<NavigationResponse, RenderError>.Ok(new NavigationResponse.Document(AboutBlankDocument(url, request)));
        }

        if (url.Scheme.Equals("about", StringComparison.OrdinalIgnoreCase))
        {
            // HTML "navigate": about:srcdoc belongs only to an iframe with a srcdoc attribute.
            return Result<NavigationResponse, RenderError>.Err(new RenderError($"A top-level document cannot load '{url}'."));
        }

        // Browsers refuse a page that puts a data: URL in the top-level document, where it could pose as another
        // site. The host, like an address bar, may load one.
        if (url.IsData && request is DocumentRequest.Page)
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError("A page cannot navigate the top-level document to a data: URL."));
        }

        if (url.IsBlob && request is DocumentRequest.Page { Blob: { } blob, Origin: var initiator } && blob.Origin != initiator)
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError($"A page of another origin cannot navigate to '{url}'."));
        }

        // After the page rules above, so a page's data: or foreign blob: navigation keeps its own reason and no handoff.
        if (site is not null && !site.Contains(url))
        {
            return Result<NavigationResponse, RenderError>.Err(OutsideSite(url, request, site));
        }

        if (url.IsHttp || url.IsHttps || url.IsData || url.IsBlob)
        {
            var clientId = Guid.NewGuid().ToString();
            var fetch = FetchNavigationAsync(url, request, userActivation, site, http,
                Bindings.ServiceWorkerFetch.ForNavigation(_serviceWorkers, clientId, options.ReplacesClientId), clientId, options.Tail, ct);
            if ((url.IsHttp || url.IsHttps) && !fetch.IsCompleted)
            {
                Starling.Css.Cascade.StyleEngine.PrepareUserAgentStyleSheet(_loggerFactory);
            }

            return await fetch.ConfigureAwait(false);
        }

        if (!url.IsFile)
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError($"Unsupported scheme '{url.Scheme}'."));
        }

        var path = url.ToFileSystemPath();
        if (!File.Exists(path))
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError($"File not found: {path}"));
        }

        var file = await GuardedFetch.ReadRegularFileAsync(path, Array.MaxLength, ct).ConfigureAwait(false);
        if (file.IsErr)
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError(file.Error));
        }

        return Result<NavigationResponse, RenderError>.Ok(new NavigationResponse.Document(
            new FetchedDocument(Html.NavigatedDocuments.ParseScriptedHtml(HtmlEncodingSniffer.Decode(contentType: null, file.Value, parentEncoding: null), isIframeSrcdoc: false), url)
            {
                Status = null,
                Security = null,
                Timing = null,
                Policies = [],
                OpenerPolicy = OpenerPolicy.UnsafeNone,
                RequestsOriginAgentCluster = false,
                PermissionsPolicy = PermissionsPolicyHeader.None,
                ReferrerPolicy = ReferrerPolicy.Unset,
                Referrer = null,
                Request = request,
                ClientId = Guid.NewGuid().ToString(),
                Creator = null,
            }));
    }

    internal static RenderError OutsideSite(StarlingUrl url, DocumentRequest request, Site site) =>
        new($"Cannot navigate to {url}: it is outside the site {site}.")
        {
            OutsideSite = new SiteRefusal
            {
                Handoff = url.IsHttp || url.IsHttps
                    ? new CrossSiteNavigation(url.ToString(), request is DocumentRequest.Page { Post: not null } ? "POST" : "GET")
                    : null,
            },
        };

    /// <summary>HTML "matches about:blank": the about scheme, the path <c>blank</c> and no authority. A query or
    /// fragment may follow.</summary>
    private static bool MatchesAboutBlank(StarlingUrl url) =>
        url.Scheme.Equals("about", StringComparison.OrdinalIgnoreCase) && url.Path == "blank" && url.Host is null
        && string.IsNullOrEmpty(url.Username) && string.IsNullOrEmpty(url.Password);

    /// <summary>HTML "create navigation params from a srcdoc resource" for about:blank: an empty HTML document. A
    /// page's navigation gives it the initiator's origin and base URL; the host's gives it an opaque origin.</summary>
    private static FetchedDocument AboutBlankDocument(StarlingUrl url, DocumentRequest request) =>
        new(Html.NavigatedDocuments.ParseScriptedHtml(new DecodedHtml("", WhatwgEncodingLabels.Canonical.Utf8), isIframeSrcdoc: false), url)
        {
            Status = null,
            Security = null,
            Timing = null,
            Policies = [],
            OpenerPolicy = null,
            RequestsOriginAgentCluster = false,
            PermissionsPolicy = PermissionsPolicyHeader.None,
            ReferrerPolicy = ReferrerPolicy.Unset,
            Referrer = null,
            Request = request,
            ClientId = Guid.NewGuid().ToString(),
            Creator = (request as DocumentRequest.Page)?.Creator,
        };

    /// <summary>HTML "evaluate a javascript: URL": the result string as a UTF-8 HTML response at the document's
    /// own URL, in its creator's origin, sending no referrer.</summary>
    private static FetchedDocument JavaScriptResultDocument(StarlingUrl url, DocumentContent.JavaScriptResult result, DocumentRequest request) =>
        new(Html.NavigatedDocuments.ParseScriptedHtml(new DecodedHtml(result.Html, WhatwgEncodingLabels.Canonical.Utf8), isIframeSrcdoc: false), url)
        {
            Status = null,
            Security = null,
            Timing = null,
            Policies = [],
            OpenerPolicy = null,
            RequestsOriginAgentCluster = false,
            PermissionsPolicy = PermissionsPolicyHeader.None,
            ReferrerPolicy = ReferrerPolicy.Unset,
            Referrer = null,
            Request = request,
            ClientId = Guid.NewGuid().ToString(),
            Creator = result.Creator,
        };

    /// <summary>Why a navigation that kept the current document shows nothing.</summary>
    private static string NoDocumentMessage(StarlingUrl url, NavigationResponse response) => response switch
    {
        NavigationResponse.NoContent noContent => $"HTTP {noContent.Status} from {url} has no content to display.",
        NavigationResponse.Download download => $"{url} is a download ({download.Response.MimeType}), not a document.",
        _ => throw new InvalidOperationException($"{response} is a document."),
    };

    /// <summary>
    /// HTML "create navigation params by fetching": fetches <paramref name="url"/> as a
    /// navigation request and sorts the response into the document it shows, no content,
    /// or a download. Only a network error, a blocked request or a refused redirect fails.
    /// </summary>
    private static async Task<Result<NavigationResponse, RenderError>> FetchNavigationAsync(
        StarlingUrl url, DocumentRequest documentRequest, bool userActivation, Site? site, StarlingHttpClient http,
        ServiceWorkerFetchHandler serviceWorker, string clientId, LoadTail? steps, CancellationToken ct)
    {
        var page = documentRequest as DocumentRequest.Page;
        var post = page?.Post;
        var headers = new HttpHeaders();
        headers.Set("Accept", DocumentAccept);
        if (post is not null)
        {
            headers.Set("Content-Type", post.ContentType);
        }

        var origin = page?.Origin ?? Url.Origin.NewOpaque();
        var request = new NetworkRequest
        {
            Method = post is null ? "GET" : "POST",
            Url = url,
            Headers = headers,
            Body = post?.Body,
            Origin = origin,
            BlobUrlEntry = page?.Blob,
            Referrer = page?.Referrer,
            ReferrerPolicy = page?.ReferrerPolicy ?? ReferrerPolicy.Unset,
            Mode = RequestMode.Navigate,
            Trigger = (page, userActivation) switch
            {
                (null, true) => RequestTrigger.Host,
                (null, false) => RequestTrigger.HostWithoutActivation,
                (_, true) => RequestTrigger.PageUserActivation,
                _ => RequestTrigger.Page,
            },
            Credentials = RequestCredentials.Include,
            Redirect = RequestRedirect.Follow,
            Cache = RequestCache.Default,
            Integrity = "",
            UnsafeRequest = false,
            HttpsOnly = false,
            Keepalive = false,
            Metadata = RequestMetadata.ScriptApi(RequestDestination.Document),
            // CSP governs no top-level document request.
            Csp = new CspList(CspSelfOrigin.Of(origin, url), []),
            LocalFiles = NoNavigationFiles,
            ServiceWorker = serviceWorker,
            TopLevelSite = site,
        };
        var fetched = await http.OpenDocumentAsync(request, GuardedFetch.MaxResponseBytes, ct).ConfigureAwait(false);
        if (fetched.IsErr)
        {
            return Result<NavigationResponse, RenderError>.Err(fetched.Error.Kind == FetchFailureKind.OutsideSite
                ? new RenderError($"Cannot navigate to {url}: {fetched.Error.Message}") { OutsideSite = new SiteRefusal { Handoff = fetched.Error.Handoff } }
                : new RenderError($"Network error fetching {url}: {fetched.Error.Message}"));
        }

        // HTML "create navigation params by fetching": a redirect that turns the POST into a GET drops the POST resource.
        var transfer = fetched.Value;
        var sent = page is { Post: not null } && transfer.Method != "POST" ? page with { Post = null } : documentRequest;
        var response = transfer.Response;
        var finalUrl = transfer.Url;
        var isHttp = finalUrl.IsHttp || finalUrl.IsHttps;
        int? status = isHttp ? response.Status : null;
        headers = response.Headers;
        var disposition = headers.GetFirst("Content-Disposition");
        var embedderPolicy = finalUrl.IsPotentiallyTrustworthy ? EmbedderPolicies.FromResponse(headers) : EmbedderPolicy.UnsafeNone;

        Result<NavigationResponse, RenderError> Loaded(Document doc, HtmlDocumentInput? input, NavigationContent? resource) =>
            Result<NavigationResponse, RenderError>.Ok(new NavigationResponse.Document(new FetchedDocument(doc, finalUrl)
            {
                Input = input,
                Resource = resource,
                Status = status,
                Security = transfer.Security,
                Timing = transfer.Timing(complete: input is null),
                Policies = CspList.PoliciesOf(headers),
                EmbedderPolicy = embedderPolicy,
                OpenerPolicy = finalUrl.IsPotentiallyTrustworthy ? OpenerPolicies.FromResponse(headers, embedderPolicy) : OpenerPolicy.UnsafeNone,
                RequestsOriginAgentCluster = finalUrl.IsPotentiallyTrustworthy && OriginAgentClusters.Requested(headers),
                PermissionsPolicy = PermissionsPolicyHeader.FromResponse(headers),
                ReferrerPolicy = Referrers.ParseHeader(headers),
                Referrer = transfer.Referrer,
                Request = sent,
                Creator = null,
                ClientId = clientId,
            }));

        // A supplied HTML type cannot be overridden by byte sniffing. Other types
        // still need the shared navigation classifier, including downloads.
        if (isHttp && status is not (204 or 205) && response.Body is not null && !ContentDisposition.IsAttachment(disposition)
            && headers.GetLast("Content-Type") is { } type && MimeTypeRecord.Parse(type)?.Essence == "text/html")
        {
            var input = new HtmlDocumentInput(transfer, steps);
            var handedOff = false;
            try
            {
                await input.ReadAsync(ct).ConfigureAwait(false);
                var result = Loaded(input.Document, input.Complete ? null : input, null);
                handedOff = !input.Complete;
                return result;
            }
            finally
            {
                if (!handedOff)
                {
                    await input.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        await using var buffered = transfer;
        var body = await transfer.BufferAsync(ct).ConfigureAwait(false);
        if (body.IsErr)
        {
            return Result<NavigationResponse, RenderError>.Err(new RenderError($"Network error fetching {url}: {body.Error.Message}"));
        }

        return NavigationResponses.Classify(status, headers, body.Value, static essence => ImageTypes.IsSupported(essence), parentEncoding: null) switch
        {
            NavigationResponseOutcome.NoContent noContent => Result<NavigationResponse, RenderError>.Ok(new NavigationResponse.NoContent(noContent.Status)),
            NavigationResponseOutcome.Download download => Result<NavigationResponse, RenderError>.Ok(new NavigationResponse.Download(new DownloadResponse(finalUrl.ToString(), download.MimeType,
                ContentDisposition.Filename(disposition, finalUrl), body.Value))),
            NavigationResponseOutcome.Document { Content: NavigationContent.Html html } => Loaded(Html.NavigatedDocuments.ParseScriptedHtml(html.Body, isIframeSrcdoc: false), null, null),
            NavigationResponseOutcome.Document document => Loaded(Html.NavigatedDocuments.Create(document.Content, finalUrl.ToString(), scriptingEnabled: true), null, document.Content),
            var other => throw new InvalidOperationException($"Unknown navigation outcome {other}."),
        };
    }
}

/// <summary>What a top-level load produced.</summary>
internal abstract record DocumentLoad
{
    private DocumentLoad()
    {
    }

    /// <summary>The new document, laid out. The caller owns the page.</summary>
    public sealed record Page(LaidOutPage Laid) : DocumentLoad;

    /// <summary>A 204 or 205 response: the current document stays.</summary>
    public sealed record NoContent(int Status) : DocumentLoad;

    /// <summary>A download: the current document stays.</summary>
    public sealed record Download(DownloadResponse Response) : DocumentLoad;
}

/// <summary>What a top-level navigation's response leads to.</summary>
internal abstract record NavigationResponse
{
    private NavigationResponse()
    {
    }

    /// <summary>The response becomes the new document.</summary>
    public sealed record Document(FetchedDocument Fetched) : NavigationResponse;

    /// <summary>A 204 or 205 response: the current document stays.</summary>
    public sealed record NoContent(int Status) : NavigationResponse;

    /// <summary>The response is a download: the current document stays.</summary>
    public sealed record Download(DownloadResponse Response) : NavigationResponse;
}

/// <summary>A fetched document response.</summary>
/// <param name="Dom">The parsed tree up to the first blocking script.</param>
/// <param name="FinalUrl">The URL after redirects. Relative URLs in the document resolve against it.</param>
internal sealed record FetchedDocument(Document Dom, StarlingUrl FinalUrl)
{
    public HtmlDocumentInput? Input { get; init; }
    public NavigationContent? Resource { get; init; }

    /// <summary>The HTTP status, or null for a document that did not come over HTTP, such as a file.</summary>
    public required int? Status { get; init; }

    /// <summary>The connection's security state, or null when no network carried the response.</summary>
    public required ConnectionSecurity? Security { get; init; }

    /// <summary>The fetch timing, or null for a file.</summary>
    public required DocumentFetchTiming? Timing { get; init; }

    /// <summary>The Content Security Policies of the response headers.</summary>
    public required ImmutableArray<ContentSecurityPolicy> Policies { get; init; }

    public EmbedderPolicy EmbedderPolicy { get; init; }

    /// <summary>[HTML] The response's opener policy, which only a top-level navigation enforces. Null for an
    /// about:blank or javascript: URL result, which no fetch produced and which stays in the active document's browsing
    /// context group.</summary>
    public required OpenerPolicy? OpenerPolicy { get; init; }

    /// <summary>[HTML] Whether the secure response sent <c>Origin-Agent-Cluster: ?1</c>.</summary>
    public required bool RequestsOriginAgentCluster { get; init; }

    /// <summary>The <c>Permissions-Policy</c> header of the response.</summary>
    public required PermissionsPolicyHeader PermissionsPolicy { get; init; }

    /// <summary>The policy of the <c>Referrer-Policy</c> header, or <see cref="Net.Fetch.ReferrerPolicy.Unset"/>.</summary>
    public required ReferrerPolicy ReferrerPolicy { get; init; }

    /// <summary>The <c>Referer</c> the last request sent, or null for none.</summary>
    public required string? Referrer { get; init; }

    /// <summary>The request as its last hop made it, which the document's history entry keeps.</summary>
    public required DocumentRequest Request { get; init; }

    /// <summary>The document whose origin an about:blank or javascript: result document takes, or null when the
    /// document's origin comes from its URL.</summary>
    public required CreatorEnvironment? Creator { get; init; }

    /// <summary>The client id the window of this document takes: the id the navigation
    /// reserved, which a service worker saw as <c>resultingClientId</c>.</summary>
    public required string ClientId { get; init; }
}

/// <summary>What a top-level navigation loads.</summary>
internal abstract record DocumentContent
{
    private DocumentContent()
    {
    }

    /// <summary>The response to the navigation's URL.</summary>
    public sealed record Fetched : DocumentContent
    {
        public static Fetched Instance { get; } = new();
    }

    /// <summary>The string a javascript: URL evaluated to, which replaces the document at its URL.</summary>
    public sealed record JavaScriptResult(string Html, CreatorEnvironment Creator) : DocumentContent;
}
