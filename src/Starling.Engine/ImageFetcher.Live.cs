// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Css.Media;
using Starling.Css.Parser;
using StyleSheet = Starling.Css.Parser.StyleSheet;
using Starling.Dom;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>Bounds on the image loads of one page.</summary>
/// <param name="MaxConcurrentFetches">Image fetches in flight at once. Later ones wait.</param>
/// <param name="MaxResponseBytes">The largest image response body.</param>
/// <param name="MaxDecodedBytes">The decoded pixels the page may hold. Loads past it fail.</param>
internal sealed record ImageLoadLimits(int MaxConcurrentFetches, int MaxResponseBytes, long MaxDecodedBytes)
{
    public static ImageLoadLimits Default { get; } = new(6, 64 * 1024 * 1024, 512L * 1024 * 1024);
}

/// <summary>A decoded image in the fetch cache, and whether its response was CORS-same-origin.</summary>
internal sealed record FetchedImage(ImageSource Image, bool CorsSameOrigin, StarlingUrl ResponseUrl);

/// <summary>The viewport and device a page selects image sources for.</summary>
/// <param name="ViewportWidth">The viewport width in CSS pixels.</param>
/// <param name="FontSize">The initial font size in CSS pixels.</param>
/// <param name="DeviceScale">Device pixels per CSS pixel.</param>
/// <param name="Media">The media features <c>&lt;source media&gt;</c> matches.</param>
internal sealed record ImageSourceContext(double ViewportWidth, double FontSize, double DeviceScale, MediaContext? Media);

internal sealed partial class ImageFetcher
{
    private LiveImages? _live;

    /// <summary>Cancels the image and media fetches started under the live scope, and starts a new scope for later
    /// loads. A cancelled media fetch ends with <c>MEDIA_ERR_ABORTED</c>.</summary>
    internal void CancelLiveFetches()
    {
        var cancelled = _liveScope;
        _liveScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cancelled.Cancel();
    }

    /// <summary>The image requests of the scripted document, or null before
    /// <see cref="AttachLive"/>.</summary>
    public LiveImages? Live => _live;

    /// <summary>
    /// Runs HTML "update the image data" for every <c>&lt;img&gt;</c> of
    /// <paramref name="document"/> from now on, including the ones already
    /// parsed. <paramref name="honorLazy"/> defers <c>loading=lazy</c> images
    /// until they near the viewport; a one-shot render loads them at once.
    /// </summary>
    public LiveImages AttachLive(
        Document document, ImageSourceContext context,
        Func<IEnumerable<(StyleSheet Sheet, StarlingUrl? BaseUrl)>> sheets, bool honorLazy, Action? workQueued)
    {
        _live = new LiveImages(this, document, context, sheets, honorLazy, workQueued);
        HtmlImageElements.Attach(document, _live.Schedule, _live.ResetAutoSizes,
            static (before, after) => ReferrerState(before) == ReferrerState(after));
        HtmlEmbeddedImages.Attach(document, DecodeEmbeddedImage);
        _live.Media = new LiveMedia(this, document, workQueued);
        foreach (var image in HtmlImageElements.SourcesIn(document))
        {
            HtmlImageElements.RequestUpdate(image);
        }

        foreach (var image in document.ElementsByTagName("image"))
        {
            HtmlImageElements.RequestUpdate(image);
        }

        return _live;
    }

    private static Net.Fetch.ReferrerPolicy ReferrerState(string? raw) =>
        Net.Fetch.FetchKeywords.TryParsePolicyHeader(raw, out var value) ? value : Net.Fetch.ReferrerPolicy.Unset;

    /// <summary>
    /// The image loads of one document: schedules updates from relevant
    /// mutations, starts fetches, and completes them on the thread that runs
    /// script. DOM hooks only queue work; <see cref="Pump"/> does it.
    /// </summary>
    internal sealed partial class LiveImages
    {
        private const double LazyMarginPx = 1250;

        private readonly ImageFetcher _owner;
        private readonly Document _document;
        private ImageSourceContext _context;
        private readonly Func<IEnumerable<(StyleSheet Sheet, StarlingUrl? BaseUrl)>> _sheets;
        private readonly bool _honorLazy;
        // Tells the host that a fetch finished, so its load event can fire before the next frame.
        private readonly Action? _workQueued;
        private readonly List<(string Raw, Task<FetchedImage?> Fetch)> _cssInFlight = [];
        private readonly ImageEnvironment _environment;
        internal ILayoutHost? Layout { private get; set; }
        internal bool HasResponsiveImages { get; private set; }
        internal Action? RefreshViewport { private get; set; }
        private Queue<(Element Image, int Generation)>? _selectionErrors;
        private readonly Queue<Element> _scheduled = new();
        private readonly HashSet<Element> _scheduledSet = new(ReferenceEqualityComparer.Instance);
        private readonly List<(ImageRequest Request, Task<FetchedImage?> Fetch, double Density)> _inFlight = [];
        // Held weakly: an image removed before it nears the viewport never resumes, and must not keep its
        // detached subtree and script wrappers alive. An image's newer deferred fetch replaces its older one.
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Element, ImageUpdate.Fetch> _lazy = [];
        private bool _detached;

        public bool IsDetached => _detached;

        /// <summary>The media element loads of the document.</summary>
        public LiveMedia? Media { get; set; }

        public LiveImages(
            ImageFetcher owner, Document document, ImageSourceContext context,
            Func<IEnumerable<(StyleSheet Sheet, StarlingUrl? BaseUrl)>> sheets, bool honorLazy, Action? workQueued)
        {
            _owner = owner;
            _workQueued = workQueued;
            _document = document;
            _context = context;
            _sheets = sheets;
            _honorLazy = honorLazy;
            _environment = new ImageEnvironment(SelectSource, ResolveUrl);
        }

        private bool HasSelections => _scheduledSet.Count > 0 || _selectionErrors is { Count: > 0 };

        public bool ImagesDelayLoad => HasSelections
            || _inFlight.Exists(static load => HtmlImageElements.IsActive(load.Request) && !IsLazy(load.Request.Element));

        /// <summary>True while an update waits to run or a fetch that holds the
        /// load event is in flight. Deferred lazy images do not count.</summary>
        public bool HasPendingWork => !_detached
            && (HasSelections || HasAutoSizeChanges || _inFlight.Count > 0 || _cssInFlight.Count > 0 || !_owner._missedCssUrls.IsEmpty
                || Media is { HasPendingWork: true } || _owner._frames is { HasPendingWork: true });

        /// <summary>True while a media fetch of the document or a frame's document still streams to an element
        /// before its <c>canplaythrough</c>. A live page's settle waits for it after <c>load</c>, as for
        /// <c>fetch()</c>.</summary>
        public bool HasStreamingMedia => !_detached
            && (Media is { HasStreamBelowPlayThrough: true } || _owner._frames is { HasStreamingMedia: true });

        /// <summary>True when the next <see cref="Pump"/> would start a load: an update waits to run, or a paint
        /// found a CSS image it has not fetched.</summary>
        public bool HasLoadsToStart => !_detached && (HasSelections || HasAutoSizeChanges || !_owner._missedCssUrls.IsEmpty || Media is { HasWorkToStart: true }
            || _owner._frames is { HasLoadsToStart: true });

        public void Schedule(Element image)
        {
            if (_detached)
            {
                return;
            }
            HasResponsiveImages |= HtmlImageElements.UsesSrcsetOrPicture(image);
            if (_scheduledSet.Add(image))
            {
                _scheduled.Enqueue(image);
            }
            if (_document.QueueDomMicrotask is { } queue)
            {
                ScheduleAtStableState(image, queue);
            }
        }

        // Each relevant mutation waits for a stable state. An intervening
        // mutation supersedes it, even between two queued script callbacks.
        private void ScheduleAtStableState(Element image, Action<Action> queue)
        {
            var generation = HtmlImageElements.UpdateGeneration(image);
            queue(() =>
            {
                if (_detached || generation != HtmlImageElements.UpdateGeneration(image)
                    || !_scheduledSet.Remove(image))
                {
                    return;
                }
                if (_scheduledSet.Count == 0)
                {
                    _scheduled.Clear();
                }
                else if (_scheduled.TryPeek(out var first) && ReferenceEquals(first, image))
                {
                    _scheduled.Dequeue();
                }
                RefreshViewport?.Invoke();
                SelectSourceForUpdate(image, fire: null);
            });
        }

        /// <summary>
        /// Runs the scheduled updates and completes the finished fetches, firing
        /// each <c>load</c> and <c>error</c> through <paramref name="fire"/>.
        /// <paramref name="nearViewport"/> says whether a deferred lazy image may
        /// load now; null loads none. Returns true when an image changed.
        /// </summary>
        public bool Pump(Action<Element, string> fire, Func<Element, bool>? nearViewport)
        {
            if (_detached)
            {
                return false;
            }

            var changed = RunScheduled(fire);
            changed |= Media?.Pump(fire) ?? false;
            changed |= _owner._frames?.Pump(fire) ?? false;
            changed |= ResumeLazy(nearViewport);
            changed |= PumpCssImages();
            for (var i = 0; i < _inFlight.Count;)
            {
                var (request, fetch, density) = _inFlight[i];
                if (!fetch.IsCompleted)
                {
                    i++;
                    continue;
                }

                _inFlight.RemoveAt(i);
                var fetched = fetch.IsCompletedSuccessfully ? fetch.Result : null;
                var loaded = fetched is null ? null : new LoadedImage(fetched.Image, density, fetched.CorsSameOrigin);
                if (fetched is not null)
                {
                    _owner.Claim(fetched.Image, request.Element);
                }

                if (HtmlImageElements.Finish(request, loaded) is { } type)
                {
                    // The layout can change while this image is fetching.
                    _autoSizeVersion = -1;
                    // No box shows an image outside the document. Inserting it later builds its box from its
                    // current state.
                    if (request.Element.IsConnected)
                    {
                        Interlocked.Increment(ref _owner._version);
                    }

                    changed = true;
                    fire(request.Element, type);
                }

                // Listeners may have changed images again.
                changed |= RunScheduled(fire);
            }

            // Reselection belongs to a rendering update. Even a cached result
            // must give resize observers a turn before it can fire load.
            if (!changed && HasAutoSizeChanges)
            {
                _awaitingResize = true;
                HtmlImageElements.RefreshAfterResize(_document, _refreshAutoSizes ??= RefreshAutoSizes);
            }
            return changed;
        }

        /// <summary>Device pixels per CSS px of the page's display.</summary>
        public double DeviceScale => _context.DeviceScale;

        public double InitialFontSize => _context.FontSize;

        /// <summary>The viewport, device scale or media changed: each image whose
        /// <c>srcset</c> or <c>&lt;picture&gt;</c> now selects another source fetches it.</summary>
        public void EnvironmentChanged(ImageSourceContext context)
        {
            if (_detached)
            {
                return;
            }

            _context = context;

            // A lazy image has not fetched yet, so it selects its source again before it does.
            foreach (var (image, deferred) in _lazy)
            {
                if (HtmlImageElements.IsActive(deferred.Request))
                {
                    HtmlImageElements.RequestUpdate(image);
                }
            }

            foreach (var node in _document.ShadowIncludingDescendants())
            {
                if (node is Element image && HtmlImageElements.IsImage(image) && !_scheduledSet.Contains(image)
                    && HtmlImageElements.ReactToEnvironmentChange(image, _environment) is ImageUpdate.Fetch fetch)
                {
                    Start(fetch);
                }
            }
        }

        /// <summary>HTML "abort a document": cancels the image and media loads in flight, those of the frames' documents too, and the scheduled updates whose
        /// fetches HTML would already have started. They fire no event and no longer delay <c>load</c>. Lazy images
        /// and later updates load as before.</summary>
        public void CancelInFlight()
        {
            _owner.CancelLiveFetches();
            _owner._frames?.CancelInFlight();
            _scheduled.Clear();
            _scheduledSet.Clear();
            _selectionErrors?.Clear();
            _inFlight.Clear();
            _cssInFlight.Clear();
        }

        /// <summary>Moves media playback of the document and its frames' documents to the frame clock time
        /// <paramref name="nowMs"/> and fires the media events it queues. Returns true when a media element changed.</summary>
        public bool AdvanceMedia(double nowMs, Action<Element, string> fire)
            => !_detached && (_owner.AdvanceImages(nowMs) | (Media?.Advance(nowMs, fire) ?? false)
                | (_owner._frames?.AdvanceMedia(nowMs, fire) ?? false));

        /// <summary>Stops scheduling and completing loads for the document.</summary>
        public void Detach()
        {
            _detached = true;
            Layout = null;
            RefreshViewport = null;
            _selectionErrors?.Clear();
            HtmlImageElements.Attach(_document, null);
            HtmlEmbeddedImages.Attach(_document, null);
            Media?.Detach();
            _scheduled.Clear();
            _scheduledSet.Clear();
            _inFlight.Clear();
            _lazy.Clear();
            _autoSizes = null;
            _cssInFlight.Clear();
        }

        // A snapshot has no paint between parsing and load. Start its network
        // images here so the event and the performance timeline see them.
        public void StartSnapshotBackgrounds()
        {
            foreach (var (raw, baseUrl) in BackgroundUrls(_document, _sheets(), _context.DeviceScale))
            {
                var absolute = ResolveAbsolute(raw, baseUrl);
                if (absolute is not ({ IsHttp: true } or { IsHttps: true }))
                {
                    continue;
                }

                lock (_owner._cacheLock)
                {
                    if (_owner._byUrl.ContainsKey(raw) || !_owner._requestedCssUrls.Add(raw))
                    {
                        continue;
                    }
                }
                StartCssImage(raw, absolute);
            }
        }

        private void StartCssImage(string raw, StarlingUrl absolute)
        {
            var fetch = _owner.FetchCssImageAsync(absolute, _owner._liveScope.Token);
            PageLoop.SignalWhenDone(_workQueued, fetch);
            _cssInFlight.Add((raw, fetch));
        }

        // Starts the CSS images layout asked for and stores the ones that arrived
        // under their url() text, which is how layout and paint look them up.
        private bool PumpCssImages()
        {
            if (!_owner._missedCssUrls.IsEmpty)
            {
                Dictionary<string, StarlingUrl?>? bases = null;
                while (_owner._missedCssUrls.TryDequeue(out var raw))
                {
                    bases ??= SheetBases();
                    var baseUrl = bases.TryGetValue(raw, out var sheetBase) ? sheetBase ?? _document.BaseUrl : _document.BaseUrl;
                    if (ResolveAbsolute(raw, baseUrl) is { } absolute)
                    {
                        StartCssImage(raw, absolute);
                    }
                }
            }

            var arrived = false;
            for (var i = 0; i < _cssInFlight.Count;)
            {
                var (raw, fetch) = _cssInFlight[i];
                if (!fetch.IsCompleted)
                {
                    i++;
                    continue;
                }

                _cssInFlight.RemoveAt(i);
                if (fetch.IsCompletedSuccessfully && fetch.Result is { } fetched)
                {
                    _owner.Settle(raw, fetched.Image, fromCss: true);
                    Interlocked.Increment(ref _owner._version);
                    arrived = true;
                }
            }

            return arrived;
        }

        // A url() in an external sheet resolves against that sheet; any other
        // resolves against the document.
        private Dictionary<string, StarlingUrl?> SheetBases()
        {
            var bases = new Dictionary<string, StarlingUrl?>(StringComparer.Ordinal);
            foreach (var (sheet, sheetBase) in _sheets())
            {
                CollectBackgroundUrls(sheet, bases, sheetBase, _context.DeviceScale);
            }

            return bases;
        }

        // Leave errors, synchronous data URLs and event dispatch to Pump. RunUpdate consumes the
        // generation, so the queued update only starts another request if the source changes.
        public void StartNetworkImages()
        {
            foreach (var image in _scheduled)
            {
                if (!IsLazy(image) && SelectSource(image) is { } source
                    && ResolveUrl(source.Url) is { IsHttp: true } or { IsHttps: true }
                    && HtmlImageElements.RunUpdate(image, _environment) is ImageUpdate.Fetch fetch)
                {
                    Start(fetch);
                }
            }
        }

        // A parser can create images before its document has a realm. The
        // script following them observes selected URLs, but no load events.
        public void SelectPendingSources() => RunScheduled(fire: null);

        private bool RunScheduled(Action<Element, string>? fire)
        {
            var changed = false;
            if (fire is not null && _selectionErrors is { } errors)
            {
                while (errors.TryDequeue(out var error))
                {
                    if (ReferenceEquals(error.Image.OwnerDocument, _document)
                        && HtmlImageElements.UpdateGeneration(error.Image) == error.Generation)
                    {
                        fire(error.Image, "error");
                        changed = true;
                    }
                }
            }
            while (_scheduled.TryDequeue(out var image))
            {
                if (_scheduledSet.Remove(image))
                {
                    changed |= SelectSourceForUpdate(image, fire);
                }
            }
            return changed;
        }

        private bool SelectSourceForUpdate(Element image, Action<Element, string>? fire)
        {
            // An image adopted into an inert document does not load.
            if (!ReferenceEquals(image.OwnerDocument, _document))
            {
                return false;
            }
            switch (HtmlImageElements.RunUpdate(image, _environment))
            {
                case ImageUpdate.FireError:
                    if (image.IsConnected)
                    {
                        Interlocked.Increment(ref _owner._version);
                    }
                    if (fire is null)
                    {
                        (_selectionErrors ??= []).Enqueue((image, HtmlImageElements.UpdateGeneration(image)));
                    }
                    else
                    {
                        fire(image, "error");
                    }
                    return true;
                case ImageUpdate.Fetch fetch when _honorLazy && IsLazy(image):
                    _lazy.AddOrUpdate(image, fetch);
                    return true;
                case ImageUpdate.Fetch fetch:
                    Start(fetch);
                    return true;
                default:
                    return false;
            }
        }

        internal bool ResumeLazy(Func<Element, bool>? nearViewport)
        {
            var resumed = false;
            foreach (var (image, fetch) in _lazy)
            {
                if (!HtmlImageElements.IsActive(fetch.Request))
                {
                    _lazy.Remove(image);
                    continue;
                }

                if (IsLazy(image) && (nearViewport is null || !nearViewport(image)))
                {
                    continue;
                }

                _lazy.Remove(image);
                Start(fetch);
                resumed = true;
            }

            return resumed;
        }

        private void Start(ImageUpdate.Fetch fetch)
        {
            var load = _owner.FetchElementImageAsync(
                fetch.Request.Element, fetch.Url, fetch.Cors, Js.Hosting.DocumentReferrers.ForElement(fetch.Request.Element), _owner._liveScope.Token);
            PageLoop.SignalWhenDone(_workQueued, load);
            _inFlight.Add((fetch.Request, load, fetch.Density));
        }

        /// <summary>Completes when the fetches in flight now have finished, whatever their outcome.</summary>
        public Task WhenFetchesSettle()
        {
            var pending = new PageLoop.PendingLoads();
            foreach (var load in _inFlight)
            {
                pending.Add(load.Fetch);
            }

            foreach (var load in _cssInFlight)
            {
                pending.Add(load.Fetch);
            }

            if (Media is { } media)
            {
                pending.Add(media.WhenFetchesSettle());
            }

            if (_owner._frames is { } frames)
            {
                pending.Add(frames.WhenLoadsSettle());
            }

            return pending.WhenSettled();
        }

        /// <summary>Starts the style sheet, font and image loads of the frame documents shown now, and completes when
        /// they have finished.</summary>
        public Task WhenFrameLoadsSettle() => _owner._frames?.WhenLoadsSettle() ?? Task.CompletedTask;

        /// <summary>True when a lazy image waits to near the viewport.</summary>
        public bool HasDeferred => _lazy.Any();

        // HTML §2.5.7 "will lazy load element steps": scripting is enabled here.
        private static bool IsLazy(Element image) =>
            !HtmlImageElements.IsImageButton(image) && image.GetAttribute("loading") is { } loading
            && loading.Equals("lazy", StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether a box at <paramref name="top"/>..<paramref name="bottom"/>
        /// (document CSS pixels) is within the lazy-load margin of a viewport.</summary>
        public static bool IsNear(double top, double bottom, double viewportTop, double viewportHeight) =>
            bottom >= viewportTop - LazyMarginPx && top <= viewportTop + viewportHeight + LazyMarginPx;

        private StarlingUrl? ResolveUrl(string value) => _document.ResolveUrl(value);

        // HTML §4.8.4.3.5 "select an image source".
        private ImageSourceSelection? SelectSource(Element image)
        {
            if (HtmlImageElements.IsImageButton(image))
            {
                return image.GetAttributeNS(null, "src") is { Length: > 0 } url
                    ? new ImageSourceSelection(url, 1)
                    : null;
            }

            if (image is Dom.Svg.SvgImageElement svg)
            {
                var href = svg.Href.BaseVal;
                return string.IsNullOrWhiteSpace(href) ? null : new ImageSourceSelection(href, 1);
            }

            var context = _context;
            var sizes = image.GetAttribute("sizes");
            var autoSize = AutoSize(image, sizes);
            if (image.ParentNode is Element { LocalName: "picture", Namespace: Element.HtmlNamespace } picture)
            {
                for (var child = picture.FirstChild; child is not null && child != image; child = child.NextSibling)
                {
                    if (child is not Element { LocalName: "source", Namespace: Element.HtmlNamespace } source
                        || source.GetAttribute("srcset") is not { } sourceSet
                        || (source.GetAttribute("media") is { } media && !MatchesMedia(media, context.Media))
                        || (source.GetAttribute("type") is { } type && !ImageTypes.IsSupported(type)))
                    {
                        continue;
                    }

                    var (url, density) = Srcset.Select(sourceSet, source.GetAttribute("sizes") ?? sizes, null,
                        context.ViewportWidth, context.FontSize, context.DeviceScale, context.Media, autoSize,
                        source.HasAttribute("width") || source.HasAttribute("height") ? source : image);
                    if (url.Length > 0)
                    {
                        return new ImageSourceSelection(url, density);
                    }
                }
            }

            var src = image.GetAttribute("src");
            var srcset = image.GetAttribute("srcset");
            if (srcset is null && string.IsNullOrEmpty(src))
            {
                return null;
            }

            var (selected, selectedDensity) = Srcset.Select(srcset, sizes, src,
                context.ViewportWidth, context.FontSize, context.DeviceScale, context.Media, autoSize, image);
            return selected.Length == 0 ? null : new ImageSourceSelection(selected, selectedDensity);
        }

        // The literal attribute value determines eligibility, before CSS parsing.
        private static bool AllowsAutoSizes(Element image, string? sizes) =>
            sizes is not null && IsLazy(image) && (sizes.Equals("auto", StringComparison.OrdinalIgnoreCase)
                || sizes.StartsWith("auto,", StringComparison.OrdinalIgnoreCase));

        internal static bool MatchesMedia(string query, MediaContext? media)
        {
            if (media is null)
            {
                return true;
            }

            var sheet = CssParser.ParseStyleSheet($"@media {query} {{ }}");
            return sheet.Rules.Count > 0 && sheet.Rules[0] is AtRule at
                && MediaQueryEvaluator.Evaluate(MediaQueryParser.ParseList(at.Prelude), media);
        }
    }
}
