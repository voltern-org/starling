using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Starling.Codecs;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Layout.Tree;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Paint;
using Starling.Paint.Svg;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Resolves every <c>&lt;img src&gt;</c> in a <see cref="Document"/> to a
/// backend-neutral <see cref="ImageSource"/> and exposes the results as an
/// <see cref="IImageResolver"/> for layout to query. Owns the decoded
/// images and disposes them when the fetcher itself is disposed.
/// </summary>
/// <remarks>
/// <para>
/// Caches per absolute URL so an image referenced N times decodes once. The
/// fetcher is fail-soft: a network or decode failure leaves the element
/// without a resolved image, which BoxTreeBuilder degrades to its
/// <c>alt</c> text.
/// </para>
/// </remarks>
internal sealed partial class ImageFetcher : IImageResolver, IDisposable
{
    private readonly Dictionary<Element, ResolvedImage> _byElement = [];

    // The src and srcset of each <img> whose selected source failed to fetch or decode.
    private readonly Dictionary<Element, (string? Src, string? Srcset)> _failed = [];

    // Advances on each fetched image or frame raster. An inline SVG raster
    // follows its subtree, which a later layout from scratch would see the same way.
    private int _version;

    // The document state and serialization each inline-<svg> image was parsed
    // from. A script can change the subtree after the first layout.
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly Func<StarlingHttpClient> _httpFactory;
    private StarlingHttpClient? _sharedHttp;
    private readonly bool _ownsHttp;
    private readonly StarlingEngine.LiveFrames? _frames;
    private readonly ImageLoadLimits _limits;
    private readonly SemaphoreSlim _fetchSlots;
    private readonly IDisposable _reclaimer;

    // Each fetched image by request mode and absolute URL, with its tainting.
    private readonly ConcurrentDictionary<string, FetchedImage> _fetched = new(StringComparer.Ordinal);

    // A media document's element must not need a second request to a single-use URL.
    private (StarlingUrl Url, byte[] Body)? _documentResponse;
    private readonly CancellationTokenSource _lifetime = new();

    // The live loads a document stop cancels, under the lifetime. Cancelled scopes are not disposed, because a
    // fetch still registering on its token would fail.
    private CancellationTokenSource _liveScope;
    private readonly ConcurrentQueue<string> _missedCssUrls = new();
    private volatile bool _disposed;
    private readonly FetchClient _client;

    public ImageFetcher(ILoggerFactory loggerFactory, Func<StarlingHttpClient> httpFactory, FetchClient client, ImageLoadLimits limits)
    {
        Pixels = new PixelBudget(limits.MaxDecodedBytes);
        _reclaimer = Pixels.AddReclaimer(Reclaim);
        _client = client;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<ImageFetcher>();
        _httpFactory = httpFactory;
        _ownsHttp = true;
        _limits = limits;
        _fetchSlots = new SemaphoreSlim(limits.MaxConcurrentFetches, limits.MaxConcurrentFetches);
        _liveScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    }

    /// <summary>The frames whose documents this fetcher keeps resources and paints for.</summary>
    internal int FrameCount => _frames?.Count ?? 0;

    /// <summary>Lays out and paints the documents the page's frame elements show, or null when the fetcher
    /// leaves frames empty.</summary>
    internal StarlingEngine.LiveFrames? Frames => _frames;

    /// <summary>
    /// Use a caller-owned <see cref="StarlingHttpClient"/> so resource fetches
    /// share one connection pool — same-origin requests reuse the keep-alive
    /// transport instead of paying a fresh DNS+TCP+TLS handshake each time. The
    /// shared client is owned by the caller and is not disposed by this fetcher.
    /// <c>frames</c> paints the documents the page's <c>&lt;iframe&gt;</c> elements
    /// show, and this fetcher owns it. Null leaves iframes empty. <c>pixels</c>
    /// is the page's pixel budget, which the fetcher shares, or null for a
    /// budget of its own of <see cref="ImageLoadLimits.MaxDecodedBytes"/>.
    /// </summary>
    internal ImageFetcher(ILoggerFactory loggerFactory, StarlingHttpClient sharedHttp, FetchClient client, ImageLoadLimits limits, StarlingEngine.LiveFrames? frames = null, PixelBudget? pixels = null)
    {
        Pixels = pixels ?? new PixelBudget(limits.MaxDecodedBytes);
        _reclaimer = Pixels.AddReclaimer(Reclaim);
        _client = client;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<ImageFetcher>();
        _sharedHttp = sharedHttp;
        _httpFactory = () => sharedHttp;
        _ownsHttp = false;
        _frames = frames;
        _limits = limits;
        _fetchSlots = new SemaphoreSlim(limits.MaxConcurrentFetches, limits.MaxConcurrentFetches);
        _liveScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    }

    /// <summary>The decoded pixels the page may hold: this fetcher's images and
    /// the page's canvases.</summary>
    public PixelBudget Pixels { get; }

    /// <summary>Advances whenever an image that layout or paint reads arrives,
    /// fails or changes. The engine compares it to decide whether to lay out again.</summary>
    public int Version => Volatile.Read(ref _version);

    // While live loads run, the element's requests decide what it shows.
    private bool OwnsRequests(Element img) => _live is { IsDetached: false } && HtmlImageElements.HasRequests(img);

    /// <summary>True when the last fetch of <paramref name="img"/> failed and
    /// its <c>src</c> and <c>srcset</c> have not changed since.</summary>
    public bool HasFailed(Element img) => OwnsRequests(img)
        ? HtmlImageElements.IsBroken(img)
        : _failed.TryGetValue(img, out var failed) && failed == (img.GetAttribute("src"), img.GetAttribute("srcset"));

    public bool TryResolve(Element element, out ResolvedImage image)
    {
        if (HtmlEmbeddedImages.Current(element) is { } embedded)
        {
            image = new ResolvedImage(embedded.Natural, embedded);
            return true;
        }

        // A scripted page keeps the image of each <img> on its current request.
        if (HtmlImageElements.CurrentImage(element) is { } loaded)
        {
            image = new ResolvedImage(loaded.Natural, loaded.Image);
            return true;
        }

        if (OwnsRequests(element))
        {
            if (TryResolveDataUrlFallback(element, out image))
            {
                return true;
            }

            image = default;
            return false;
        }

        return _byElement.TryGetValue(element, out image);
    }

    // A data: URL needs no I/O. Layout and synchronous geometry may read a
    // simple <img> before the live image update microtask runs, as browsers do.
    private bool TryResolveDataUrlFallback(Element element, out ResolvedImage image)
    {
        image = default;
        if (_live is not { IsDetached: false }
            || element.LocalName != "img"
            || element.Namespace != Element.HtmlNamespace
            || element.GetAttribute("crossorigin") is not null
            || !string.IsNullOrEmpty(element.GetAttribute("srcset"))
            || element.ParentNode is Element { LocalName: "picture", Namespace: Element.HtmlNamespace }
            || element.GetAttribute("src") is not { Length: > 0 } raw
            || ResolveAbsolute(raw, element.OwnerDocument?.BaseUrl) is not { IsData: true } url
            || WasBlocked(element, url, ImageCorsMode.NoCors))
        {
            return false;
        }

        var metadata = ImageRequest with { InitiatorType = element.LocalName };
        if (_client.Csp.BlocksRequest(metadata, "", url, url, 0))
        {
            return false;
        }

        var key = RequestKey(url, ImageCorsMode.NoCors);
        if (!_fetched.TryGetValue(key, out var fetched))
        {
            if (!DataUrl.TryDecode(url, out var payload) || payload.Bytes.Length > _limits.MaxResponseBytes)
            {
                return false;
            }

            ImageSource decoded;
            try
            {
                decoded = Decode(payload.Bytes, Pixels);
            }
            catch (Exception ex) when (ex is ImageDecodeException or SvgDecodeException)
            {
                ImageFetcherLog.ImageDecodeFailed(_log, ex, url.ToString());
                return false;
            }

            if (_disposed)
            {
                (decoded as IDisposable)?.Dispose();
                return false;
            }

            fetched = new FetchedImage(decoded, true, url);
            if (!Admit(key, fetched, indexUrl: true))
            {
                (decoded as IDisposable)?.Dispose();
                ImageFetcherLog.DecodedBudgetExceeded(_log, url.ToString(), Pixels.CapacityBytes);
                return false;
            }
        }

        Claim(fetched.Image, element);
        image = new ResolvedImage(fetched.Image.Natural, fetched.Image);
        return true;
    }

    /// <summary>
    /// The image of an inline <c>&lt;svg&gt;</c>: the document's
    /// <see cref="InlineSvgScene"/> brings the svg's retained tree up to date
    /// with the DOM and <paramref name="styleOf"/>, and the image draws again
    /// only after a change.
    /// </summary>
    public bool TryResolveInlineSvg(Element svg, Func<Element, ComputedStyle> styleOf, out ResolvedImage image)
    {
        if (svg.OwnerDocument is not { } document)
        {
            image = default;
            return false;
        }

        var svgImage = InlineSvgScene.For(document).Sync(svg, styleOf, Pixels);
        image = new ResolvedImage(svgImage.Natural, svgImage);
        return true;
    }

    /// <inheritdoc/>
    public InlineSvgUpdate UpdateInlineSvg(Element svg, IReadOnlyCollection<Element> changed, IReadOnlyCollection<Element> childLists,
        Func<Element, ComputedStyle> styleOf, Starling.Layout.Size? contentSize)
        => svg.OwnerDocument is { } document
            ? InlineSvgScene.For(document).Update(svg, changed, childLists, styleOf, contentSize)
            : InlineSvgUpdate.Rebuild.Instance;

    // The display scale for image-set() when no live page tracks it.
    private double _cssDeviceScale = 1;

    /// <summary>
    /// [Spec] CSS Images 4 §2.4: picks the option for the page's device scale
    /// among those whose <c>type()</c> this host decodes.
    /// </summary>
    public Starling.Css.Values.BackgroundImage? SelectImageSetOption(IReadOnlyList<Starling.Css.Values.ImageSetOption> options)
        => SelectImageSetOption(options, _live?.DeviceScale ?? _cssDeviceScale);

    private static Starling.Css.Values.BackgroundImage? SelectImageSetOption(IReadOnlyList<Starling.Css.Values.ImageSetOption> options, double deviceScale)
        => Starling.Css.Values.CssBackground.SelectImageSetOption(options, deviceScale, static type => ImageTypes.IsSupported(type));

    public bool TryResolveUrl(string url, out ImageSource image)
    {
        // The fetcher's prefetch pass keys the cache by absolute URL string;
        // the paint pipeline calls this with the verbatim CSS url() value, so
        // we look up by the same key the resolver code stored.
        lock (_cacheLock)
        {
            if (_byUrl.TryGetValue(url, out var node))
            {
                Touch(node, fromCss: true);
                image = node.Value.Image;
                return true;
            }

            // A scripted page fetches a CSS image the first time layout or paint asks for it.
            if (_live is not null && _requestedCssUrls.Add(url))
            {
                _missedCssUrls.Enqueue(url);
            }
        }

        image = null!;
        return false;
    }

    public Task FetchAllAsync(Document document, CancellationToken ct)
        => FetchAllAsync(document, viewportWidthCssPx: 0, fontSizeCssPx: 16, deviceScale: 1, ct);

    /// <summary>
    /// Fetch every <c>&lt;img&gt;</c> and <c>&lt;video poster&gt;</c> in the document. When an element has
    /// <c>srcset</c> (and optionally <c>sizes</c>), pick the best candidate
    /// for the supplied viewport and device scale (device pixels per CSS pixel) and record the
    /// <see href="https://html.spec.whatwg.org/multipage/images.html#density-corrected-intrinsic-width-and-height">
    /// density-corrected intrinsic dimensions</see>: the bitmap's size divided by the
    /// candidate's pixel density. <paramref name="waitForFetches"/> waits for the fetches, so a load that
    /// shares the page with its host records the results in its own turn; null awaits them.
    /// </summary>
    public Task FetchAllAsync(
        Document document,
        double viewportWidthCssPx, double fontSizeCssPx, double deviceScale,
        CancellationToken ct, Func<Task, Task>? waitForFetches = null)
    {
        if (document is null)
        {
            return Task.FromException(new ArgumentNullException(nameof(document)));
        }

        var images = HtmlImageElements.SourcesIn(document);
        var videos = document.ElementsByTagName("video");
        if (_frames is null && waitForFetches is null && images.Count == 0 && videos.Count == 0)
        {
            return Task.CompletedTask;
        }

        return FetchElementsAsync(document, images, videos, viewportWidthCssPx, fontSizeCssPx, deviceScale, ct, waitForFetches);
    }

    private async Task FetchElementsAsync(
        Document document, LiveElementCollection images, LiveElementCollection videos,
        double viewportWidthCssPx, double fontSizeCssPx, double deviceScale,
        CancellationToken ct, Func<Task, Task>? waitForFetches)
    {
        StarlingUrl baseUrl = document.BaseUrl;

        // Two-pass fetch so the images download in parallel instead of one
        // round-trip after another. Pass 1 walks the document and kicks off each
        // fetch+decode without awaiting (the synchronous prefix — srcset
        // selection, URL resolve, cache probe — still runs sequentially here;
        // only the network I/O + decode overlap). Pass 2 awaits them all, then
        // records the resolved intrinsic sizes against each element.
        var loads = new PageLoop.PendingLoads();
        List<(Element Img, double Density, Task<ImageSource?> Task)>? pending = null;
        foreach (var img in images)
        {
            ct.ThrowIfCancellationRequested();
            // After the live loads stop, a one-shot render still fetches the
            // images whose requests had not finished.
            if (HtmlImageElements.CurrentImage(img) is not null || OwnsRequests(img))
            {
                continue;
            }

            var src = img.GetAttribute("src");
            var srcset = HtmlImageElements.IsImageButton(img) ? null : img.GetAttribute("srcset");
            var sizes = img.GetAttribute("sizes");

            var (selectedUrl, density) = Srcset.Select(
                srcset, sizes, src, viewportWidthCssPx, fontSizeCssPx, deviceScale, document.Fonts.Media, dimensions: img);

            if (string.IsNullOrEmpty(selectedUrl))
            {
                continue;
            }

            var absolute = ResolveAbsolute(selectedUrl, baseUrl);
            if (absolute is null)
            {
                ImageFetcherLog.CannotResolveImgSrc(_log, selectedUrl);
                _failed[img] = (src, srcset);
                continue;
            }

            var cors = HtmlImageElements.CorsMode(img);
            if (WasBlocked(img, absolute, cors))
            {
                _failed[img] = (src, srcset);
                continue;
            }

            var load = DecodeElementImageAsync(img, absolute, cors, Js.Hosting.DocumentReferrers.ForElement(img), ct);
            (pending ??= []).Add((img, density, load));
            loads.Add(load);
        }

        // HTML §4.8.9: a <video>'s poster supplies its natural size and the
        // picture it paints. Media data is never fetched.
        foreach (var video in videos)
        {
            ct.ThrowIfCancellationRequested();
            var poster = video.GetAttribute("poster");
            if (string.IsNullOrWhiteSpace(poster))
            {
                continue;
            }

            var absolute = ResolveAbsolute(poster, baseUrl);
            if (absolute is null)
            {
                ImageFetcherLog.CannotResolveImgSrc(_log, poster);
                continue;
            }

            if (WasBlocked(video, absolute, ImageCorsMode.NoCors))
            {
                continue;
            }

            var load = DecodeElementImageAsync(video, absolute, ImageCorsMode.NoCors, _client.ReferrerPolicy.Value, ct);
            (pending ??= []).Add((video, 1, load));
            loads.Add(load);
        }

        if (_frames is not null)
        {
            loads.Add(_frames.LoadAllAsync(document, ct));
        }

        var fetches = loads.WhenAll();
        await (waitForFetches?.Invoke(fetches) ?? fetches).ConfigureAwait(false);
        if (pending is null)
        {
            return;
        }

        foreach (var (img, density, task) in pending)
        {
            var decoded = task.Result; // completed; null = fetch/decode failed
            if (decoded is null)
            {
                if (img.LocalName == "img" || HtmlImageElements.IsImageButton(img))
                {
                    _failed[img] = (img.GetAttribute("src"), img.GetAttribute("srcset"));
                }

                continue;
            }

            _failed.Remove(img);
            // Intrinsic dims are the true image size even when the decode was
            // resolution-clamped and the pixel buffer is smaller.
            var natural = decoded.Natural;
            _byElement[img] = new ResolvedImage(NaturalSize.Partial(natural.Width / density, natural.Height / density, natural.Ratio), decoded);
            Pin(decoded);
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>
    /// Walk the stylesheets and the <c>style</c> attributes of
    /// <paramref name="document"/> (none when it is null) for <c>url(...)</c>
    /// references in image-valued declarations and prefetch each one so paint
    /// can resolve the URL synchronously when emitting display items. The CSS
    /// url() value is also indexed verbatim so the paint pipeline's lookup
    /// matches without the caller needing to re-resolve URLs. <paramref name="waitForFetches"/> is as for
    /// <see cref="FetchAllAsync(Document, double, double, double, CancellationToken, Func{Task, Task}?)"/>.
    /// </summary>
    public Task FetchBackgroundsAsync(
        Document? document,
        IEnumerable<(Starling.Css.Parser.StyleSheet Sheet, StarlingUrl? BaseUrl)> stylesheets,
        double deviceScale,
        CancellationToken ct, Func<Task, Task>? waitForFetches = null)
    {
        ArgumentNullException.ThrowIfNull(stylesheets);
        _cssDeviceScale = deviceScale;
        var rawByBase = BackgroundUrls(document, stylesheets, deviceScale);
        return FetchBackgroundsAsync(rawByBase, ct, waitForFetches);
    }

    private static Dictionary<string, StarlingUrl?> BackgroundUrls(Document? document,
        IEnumerable<(Starling.Css.Parser.StyleSheet Sheet, StarlingUrl? BaseUrl)> stylesheets, double deviceScale)
    {
        var documentBaseUrl = document?.BaseUrl;
        // (raw url, base url used to resolve relative references). External
        // stylesheets carry their own base URL so relative paths inside them
        // resolve against the sheet, not the document.
        var rawByBase = new Dictionary<string, StarlingUrl?>(StringComparer.Ordinal);
        foreach (var (sheet, sheetBase) in stylesheets)
        {
            CollectBackgroundUrls(sheet, rawByBase, sheetBase ?? documentBaseUrl, deviceScale);
        }

        if (document is not null)
        {
            // CSS Style Attributes §4: url()s in a style attribute resolve
            // against the document.
            for (var node = document.FirstChild; node is not null; node = node.NextInSubtree(document))
            {
                if (node is not Element element)
                {
                    continue;
                }

                var inlineStyle = element.GetAttribute("style");
                // src() and string image-set() candidates can carry a URL
                // without a literal url() token. CSS escapes can spell any name.
                if (inlineStyle is null || !inlineStyle.Contains('('))
                {
                    continue;
                }

                foreach (var decl in new Starling.Css.Parser.CssParser(inlineStyle).ParseDeclarationList())
                {
                    CollectFromDeclaration(decl, rawByBase, documentBaseUrl, deviceScale);
                }
            }
        }

        return rawByBase;
    }

    private async Task FetchBackgroundsAsync(Dictionary<string, StarlingUrl?> rawByBase, CancellationToken ct, Func<Task, Task>? waitForFetches)
    {
        // Two-pass like FetchAllAsync: kick off every background fetch+decode in
        // parallel (pass 1), then index the results under the raw CSS url()
        // string (pass 2) so the paint-time lookup — which only sees the CSS
        // value — finds the prefetched bitmap.
        var loads = new PageLoop.PendingLoads();
        List<(string Raw, Task<FetchedImage?> Task)>? pending = null;
        foreach (var (raw, baseUrl) in rawByBase)
        {
            ct.ThrowIfCancellationRequested();
            lock (_cacheLock)
            {
                if (_byUrl.ContainsKey(raw))
                {
                    continue;
                }
            }

            var absolute = ResolveAbsolute(raw, baseUrl);
            if (absolute is null)
            {
                continue;
            }

            var load = FetchCssImageAsync(absolute, ct);
            (pending ??= []).Add((raw, load));
            loads.Add(load);
        }

        if (pending is null)
        {
            return;
        }

        var fetches = loads.WhenAll();
        await (waitForFetches?.Invoke(fetches) ?? fetches).ConfigureAwait(false);

        foreach (var (raw, task) in pending)
        {
            if (task.Result is not { } fetched)
            {
                continue;
            }

            Settle(raw, fetched.Image, fromCss: false);
            Interlocked.Increment(ref _version);
        }
    }

    private static void CollectBackgroundUrls(Starling.Css.Parser.StyleSheet sheet, Dictionary<string, StarlingUrl?> urls, StarlingUrl? baseUrl, double deviceScale)
    {
        foreach (var rule in sheet.Rules)
        {
            CollectFromRule(rule, urls, baseUrl, deviceScale);
        }
    }

    private static void CollectFromRule(Starling.Css.Parser.CssRule rule, Dictionary<string, StarlingUrl?> urls, StarlingUrl? baseUrl, double deviceScale)
    {
        if (rule is Starling.Css.Parser.StyleRule sr)
        {
            foreach (var decl in sr.Declarations)
            {
                CollectFromDeclaration(decl, urls, baseUrl, deviceScale);
            }
        }
        else if (rule is Starling.Css.Parser.AtRule at)
        {
            if (at.Name.Equals("counter-style", StringComparison.OrdinalIgnoreCase))
            {
                if (Starling.Css.CounterStyle.CounterStyleParser.TryParse(at, out var counter) && counter is not null)
                {
                    foreach (var image in counter.ImageSymbols)
                    {
                        CollectImage(image, urls, baseUrl, deviceScale);
                    }
                }
                return;
            }
            // Walk inner rules (e.g. @media wraps StyleRule children) and any
            // declarations carried directly on the at-rule (rare, but harmless).
            foreach (var inner in at.Rules)
            {
                CollectFromRule(inner, urls, baseUrl, deviceScale);
            }

            foreach (var decl in at.Declarations)
            {
                CollectFromDeclaration(decl, urls, baseUrl, deviceScale);
            }
        }
    }

    private static void CollectFromDeclaration(Starling.Css.Parser.CssDeclaration decl, Dictionary<string, StarlingUrl?> urls, StarlingUrl? baseUrl, double deviceScale)
    {
        // Prefetch url() images referenced by background-image, mask-image (and
        // the -webkit-mask-* aliases / mask shorthand), border-image,
        // list-style-image, cursor, generated content, and custom properties.
        // Custom properties are included because a mask-image: var(--x) reads its
        // url() from the --x declaration, not from the mask-image declaration
        // itself, so the raw url() only appears on the custom property.
        if (!WantsImagePrefetch(decl.Name))
        {
            return;
        }

        // A malformed candidate invalidates its entire declaration. Do not
        // request a different candidate from a list that cannot win the cascade.
        if (!decl.Name.StartsWith("--", StringComparison.Ordinal)
            && (decl.Name.Equals("content", StringComparison.OrdinalIgnoreCase)
                || decl.Name.Equals("list-style-type", StringComparison.OrdinalIgnoreCase)
                || decl.Name.Equals("list-style", StringComparison.OrdinalIgnoreCase)
                || decl.Value.Any(static value => value is Starling.Css.Parser.CssFunction function
                    && function.Name.EndsWith("image-set", StringComparison.OrdinalIgnoreCase)))
            && !Starling.Css.Properties.PropertyRegistry.Parse(decl).Any())
        {
            return;
        }
        var parsed = Starling.Css.Values.CssValueParser.Parse(decl.Value);
        if (parsed is Starling.Css.Values.CssValueList list)
        {
            for (var i = 0; i < list.Values.Count; i++)
            {
                CollectImage(list.Values[i], urls, baseUrl, deviceScale);
            }
        }
        else
        {
            CollectImage(parsed, urls, baseUrl, deviceScale);
        }
    }

    private static void CollectImage(Starling.Css.Values.CssValue value, Dictionary<string, StarlingUrl?> urls, StarlingUrl? baseUrl, double deviceScale)
    {
        if (value is Starling.Css.Values.CssUrl url && !string.IsNullOrEmpty(url.Value))
        {
            urls.TryAdd(url.Value, baseUrl);
        }
        else if (value is Starling.Css.Values.CssFunctionValue { Name: "cross-fade" or "counter" or "counters" or "symbols" } function)
        {
            // Read each source even when a sibling still needs var()
            // substitution before it can be parsed as an image or color.
            foreach (var argument in function.Arguments)
            {
                if (argument is Starling.Css.Values.CssValueList parts)
                {
                    foreach (var part in parts.Values)
                    {
                        CollectImage(part, urls, baseUrl, deviceScale);
                    }
                }
                else
                {
                    CollectImage(argument, urls, baseUrl, deviceScale);
                }
            }
        }
        else if (value is Starling.Css.Values.CssFunctionValue { Name: "image-set" or "-webkit-image-set" })
        {
            // Only the option that paint selects needs fetching.
            foreach (var image in Starling.Css.Values.CssBackground.ParseImages(value))
            {
                CollectSelectedImage(image, urls, baseUrl, deviceScale);
            }
        }
    }

    private static void CollectSelectedImage(Starling.Css.Values.BackgroundImage image,
        Dictionary<string, StarlingUrl?> urls, StarlingUrl? baseUrl, double deviceScale)
    {
        switch (image)
        {
            case Starling.Css.Values.BackgroundImage.Url url:
                urls.TryAdd(url.Value, baseUrl);
                break;
            case Starling.Css.Values.BackgroundImage.ImageSet set when SelectImageSetOption(set.Options, deviceScale) is { } chosen:
                CollectSelectedImage(chosen, urls, baseUrl, deviceScale);
                break;
            case Starling.Css.Values.BackgroundImage.CrossFade fade:
                foreach (var part in fade.Parts)
                {
                    CollectSelectedImage(part.Image, urls, baseUrl, deviceScale);
                }
                break;
        }
    }

    private static bool WantsImagePrefetch(string name)
        => name.Contains("background", StringComparison.OrdinalIgnoreCase)
            || name.Contains("mask", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("border-image", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("list-style", StringComparison.OrdinalIgnoreCase)
            || name.Equals("cursor", StringComparison.OrdinalIgnoreCase)
            || name.Equals("content", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("--", StringComparison.Ordinal);

    private static string RequestKey(StarlingUrl url, ImageCorsMode cors) => cors == ImageCorsMode.NoCors ? url.ToString() : $"{cors}|{url}";

    /// <summary>Fetches the image <paramref name="element"/> asks for, which is a new request each time, and
    /// records whether a Content Security Policy blocked it.</summary>
    private async Task<FetchedImage?> FetchElementImageAsync(
        Element element, StarlingUrl url, ImageCorsMode cors, ReferrerPolicy referrerPolicy, CancellationToken ct)
    {
        var (image, policyBlocked) = await FetchImageAsync(url, cors, referrerPolicy, element.LocalName, ct).ConfigureAwait(false);
        if (policyBlocked)
        {
            _blockedElementRequests.AddOrUpdate(element, RequestKey(url, cors));
        }
        else
        {
            _blockedElementRequests.Remove(element);
        }

        return image;
    }

    private async Task<ImageSource?> DecodeElementImageAsync(
        Element element, StarlingUrl url, ImageCorsMode cors, ReferrerPolicy referrerPolicy, CancellationToken ct)
        => (await FetchElementImageAsync(element, url, cors, referrerPolicy, ct).ConfigureAwait(false))?.Image;

    // True when a policy blocked the element's last request and that request was for this URL. A pass that
    // walks the document's elements then has no new request to make: CSP §4.1.2 reports each request once.
    private bool WasBlocked(Element element, StarlingUrl url, ImageCorsMode cors) =>
        _blockedElementRequests.TryGetValue(element, out var blocked) && blocked == RequestKey(url, cors);

    /// <summary>Fetches the image of a style's <c>url()</c>. Layout asks for it on every pass until it arrives,
    /// which is one request of the document: CSP §4.1.2 reports each request, so a URL that a policy blocked
    /// is not requested again. A document's policies only grow, so the block stands.</summary>
    private async Task<FetchedImage?> FetchCssImageAsync(StarlingUrl url, CancellationToken ct)
    {
        var key = url.ToString();
        if (_blockedCssImages.ContainsKey(key))
        {
            return null;
        }

        var (image, policyBlocked) = await FetchImageAsync(url, ImageCorsMode.NoCors, _client.ReferrerPolicy.Value, "css", ct).ConfigureAwait(false);
        if (policyBlocked)
        {
            _blockedCssImages.TryAdd(key, 0);
        }

        return image;
    }

    /// <summary>
    /// Fetches and decodes <paramref name="url"/> for the fetcher's document, through the Fetch Standard's rules for
    /// the request mode <paramref name="cors"/>. A <c>file:</c> URL loads only
    /// for a <c>file:</c> document. The image is null on any failure, including a
    /// response or decoded image past the <see cref="ImageLoadLimits"/>. <c>PolicyBlocked</c> is true
    /// when a Content Security Policy refused the request.
    /// </summary>
    // referrerPolicy is the requesting element's referrerpolicy attribute, else the document's policy.
    // The cache does not key on it: the response does not depend on the Referer.
    private async Task<(FetchedImage? Image, bool PolicyBlocked)> FetchImageAsync(
        StarlingUrl url, ImageCorsMode cors, ReferrerPolicy referrerPolicy, string initiatorType, CancellationToken ct)
    {
        var key = RequestKey(url, cors);
        if (_fetched.TryGetValue(key, out var cached))
        {
            // A meta policy can arrive after the first fetch, so a cached image is checked again.
            if (SubresourceFetch.BlockedForCachedResponse(_client, ImageRequest, url, cached.ResponseUrl))
            {
                return (null, true);
            }

            lock (_cacheLock)
            {
                if (_entries.TryGetValue(cached.Image, out var node))
                {
                    Touch(node, fromCss: false);
                }
            }
            return (cached, false);
        }

        using var _ = StarlingTelemetry.Span("engine", "fetch_image");
        Activity.Current?.SetTag("url", key);

        await _fetchSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_fetched.TryGetValue(key, out cached))
            {
                return SubresourceFetch.BlockedForCachedResponse(_client, ImageRequest, url, cached.ResponseUrl) ? (null, true) : (cached, false);
            }

            var metadata = ImageRequest with { InitiatorType = initiatorType };
            var (read, policyBlocked) = await ReadAsync(url, cors, referrerPolicy, metadata, ImageTypes.Accept, ct).ConfigureAwait(false);
            if (read is not { } body)
            {
                StarlingTelemetry.Counter("engine.fetch.image.failed", 1);
                return (null, policyBlocked);
            }

            Activity.Current?.SetTag("bytes", body.Bytes.Length);
            var decoded = body.PublicImage ? DecodePublicImage(body) : Decode(body.Bytes, Pixels);
            if (decoded is DecodedImage raster)
            {
                Activity.Current?.SetTag("image.w", raster.Width);
                Activity.Current?.SetTag("image.h", raster.Height);
            }

            if (_disposed)
            {
                (decoded as IDisposable)?.Dispose();
                return (null, false);
            }

            var fetched = new FetchedImage(decoded, body.CorsSameOrigin, body.ResponseUrl);
            if (!Admit(key, fetched, cors == ImageCorsMode.NoCors))
            {
                (decoded as IDisposable)?.Dispose();
                ImageFetcherLog.DecodedBudgetExceeded(_log, url.ToString(), Pixels.CapacityBytes);
                StarlingTelemetry.Counter("engine.fetch.image.failed", 1);
                return (null, false);
            }

            // Each caller advances the version when it puts the image where layout or paint reads it.
            StarlingTelemetry.Counter("engine.fetch.image", 1);
            return (fetched, false);
        }
        catch (Exception ex) when (ex is IOException or ImageDecodeException or SvgDecodeException)
        {
            ImageFetcherLog.ImageDecodeFailed(_log, ex, url.ToString());
            StarlingTelemetry.Counter("engine.fetch.image.failed", 1);
            return (null, false);
        }
        finally
        {
            _fetchSlots.Release();
        }
    }

    private static readonly RequestMetadata ImageRequest = RequestMetadata.ScriptApi(RequestDestination.Image);

    internal void UseDocumentResponse(StarlingUrl url, NavigationContent source) => _documentResponse = source switch
    {
        NavigationContent.Image image => (url, image.Body),
        NavigationContent.Audio audio => (url, audio.Body),
        NavigationContent.Video video => (url, video.Body),
        _ => null,
    };

    // metadata gives the request destination that CSP and the network see; accept is the Accept header.
    // The request of an element's subresource fetch over the network. `range` is a `Range` header value, which
    // [Fetch] lets a user agent add to a no-cors request too, or null for the whole resource.
    private NetworkRequest SubresourceRequest(StarlingUrl url, ImageCorsMode cors, ReferrerPolicy referrerPolicy, RequestMetadata metadata,
        string accept, string? range)
    {
        var headers = new HttpHeaders();
        headers.Set("Accept", accept);
        if (range is not null)
        {
            headers.Set("Range", range);
        }

        return new NetworkRequest
        {
            Method = "GET",
            Url = url,
            BlobUrlEntry = null,
            Headers = headers,
            Body = null,
            Origin = _client.Origin,
            Preloads = _client.Preloads,
            Timing = _client.Timing with
            {
                InitiatorType = metadata.InitiatorType ?? metadata.Destination switch
                {
                    RequestDestination.Audio => "audio",
                    RequestDestination.Video => "video",
                    RequestDestination.Track => "track",
                    _ => "img",
                },
            },
            Referrer = _client.Url is { IsHttp: true } or { IsHttps: true } ? _client.Url : null,
            ReferrerPolicy = referrerPolicy,
            EmbedderPolicy = _client.EmbedderPolicy,
            // HTML §2.5.4 "create a potential-CORS request".
            Mode = cors == ImageCorsMode.NoCors ? RequestMode.NoCors : RequestMode.Cors,
            Trigger = RequestTrigger.Page,
            Credentials = cors == ImageCorsMode.Anonymous ? RequestCredentials.SameOrigin : RequestCredentials.Include,
            Redirect = RequestRedirect.Follow,
            Cache = RequestCache.Default,
            Integrity = "",
            UnsafeRequest = false,
            HttpsOnly = false,
            Keepalive = false,
            Metadata = metadata,
            Csp = _client.Csp,
            LocalFiles = _client.LocalFiles,
            ServiceWorker = _client.ServiceWorker,
        };
    }

    private readonly record struct ImageBody(byte[] Bytes, bool CorsSameOrigin, StarlingUrl ResponseUrl, bool PublicImage);

    // PolicyBlocked is true when a Content Security Policy refused the request.
    private async Task<(ImageBody? Body, bool PolicyBlocked)> ReadAsync(
        StarlingUrl url, ImageCorsMode cors, ReferrerPolicy referrerPolicy, RequestMetadata metadata, string accept, CancellationToken ct)
    {
        if (cors == ImageCorsMode.NoCors && _documentResponse is { } document && document.Url == url)
        {
            _documentResponse = null;
            return (new ImageBody(document.Body, true, url, false), false);
        }

        // [Fetch] main fetch checks CSP before it answers a data: or file: URL too.
        if ((url.IsFile || url.IsData) && _client.Csp.BlocksRequest(metadata, "", url, url, 0))
        {
            return (null, true);
        }

        if (url.IsFile)
        {
            // A file: document has an opaque origin, so its images taint a canvas
            // unless a directory grant lets a CORS request read the file.
            var corsRead = cors != ImageCorsMode.NoCors;
            var file = corsRead
                ? await _client.LocalFiles.ReadAsync(url, _limits.MaxResponseBytes, ct).ConfigureAwait(false)
                : await _client.LocalFiles.EmbedAsync(url, _limits.MaxResponseBytes, ct).ConfigureAwait(false);
            if (file.IsErr)
            {
                ImageFetcherLog.MissingLocalImage(_log, file.Error);
                return (null, false);
            }

            return (new ImageBody(file.Value, corsRead, url, false), false);
        }

        if (url.IsData)
        {
            // Fetch §4.2 scheme fetch: a data: URL decodes in process and its
            // response is same-origin, so it never taints a canvas.
            if (!DataUrl.TryDecode(url, out var payload) || payload.Bytes.Length > _limits.MaxResponseBytes)
            {
                ImageFetcherLog.MalformedDataUrl(_log);
                return (null, false);
            }

            return (new ImageBody(payload.Bytes, true, url, false), false);
        }

        if (!url.IsHttp && !url.IsHttps && !url.IsBlob)
        {
            ImageFetcherLog.UnsupportedImageScheme(_log, url.Scheme, url.ToString());
            return (null, false);
        }

        _sharedHttp ??= _httpFactory();
        var request = SubresourceRequest(url, cors, referrerPolicy, metadata, accept, range: null);
        var response = await _sharedHttp.FetchSubresourceAsync(request, _limits.MaxResponseBytes, ct).ConfigureAwait(false);
        if (response.IsErr)
        {
            ImageFetcherLog.ImageFetchFailed(_log, url.ToString(), response.Error.Message);
            return (null, response.Error.Message == SubresourceFetch.CspBlocked);
        }

        Activity.Current?.SetTag("http.status_code", response.Value.Status);
        if (response.Value.Status is < 200 or >= 400)
        {
            ImageFetcherLog.ImageFetchHttpError(_log, response.Value.Status, url.ToString());
            return (null, false);
        }

        return (new ImageBody(response.Value.Body, response.Value.Type != ResponseType.Opaque, response.Value.Url, response.Value.PublicImage), false);
    }

    /// <summary>Parses an SVG, whose rasters <paramref name="budget"/> charges,
    /// or decodes a raster image into RGBA pixels.</summary>
    /// <exception cref="ImageDecodeException">The bytes are not a supported raster image.</exception>
    /// <exception cref="SvgDecodeException">The bytes are not a valid SVG.</exception>
    internal static ImageSource Decode(ReadOnlyMemory<byte> bytes, PixelBudget? budget) =>
        ImageFormatSniffer.LooksLikeSvg(bytes.Span) ? SvgImage.Parse(bytes.Span, currentColor: null, budget)
            : budget is null ? RasterImageDecoder.Decode(bytes) : RasterImageDecoder.DecodeForDisplay(bytes, budget.CapacityBytes);

    private static StarlingUrl? ResolveAbsolute(string src, StarlingUrl? baseUrl)
    {
        var parsed = baseUrl is null
            ? UrlParser.Parse(src)
            : UrlParser.Parse(src, baseUrl);
        return parsed.IsOk ? parsed.Value : null;
    }

    public void Dispose()
    {
        _disposed = true;
        _reclaimer.Dispose();
        _lifetime.Cancel();
        DisposeCache();
        _frames?.Dispose();
        _byElement.Clear();
        if (_ownsHttp)
        {
            _sharedHttp?.Dispose();
        }

        _sharedHttp = null;
    }
}

internal static partial class ImageFetcherLog
{

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not resolve <img src='{Src}'>")]
    public static partial void CannotResolveImgSrc(ILogger logger, string src);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local image not read: {Reason}")]
    public static partial void MissingLocalImage(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image fetch failed {Url}: {Error}")]
    public static partial void ImageFetchFailed(ILogger logger, string url, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image fetch HTTP {StatusCode} from {Url}")]
    public static partial void ImageFetchHttpError(ILogger logger, int statusCode, string url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unsupported image scheme '{Scheme}' for {Url}")]
    public static partial void UnsupportedImageScheme(ILogger logger, string scheme, string url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image {Url} not kept: the page holds {Budget} bytes of decoded images")]
    public static partial void DecodedBudgetExceeded(ILogger logger, string url, long budget);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malformed data: URL for image")]
    public static partial void MalformedDataUrl(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image decode failed {Url}")]
    public static partial void ImageDecodeFailed(ILogger logger, Exception ex, string url);
}
