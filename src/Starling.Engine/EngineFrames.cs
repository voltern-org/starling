// SPDX-License-Identifier: Apache-2.0
using Microsoft.Extensions.Logging;
using Starling.Bindings;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css.Cssom;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Net;
using Starling.Paint;
using Starling.Url;
using LayoutSize = Starling.Layout.Size;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

public sealed partial class StarlingEngine
{
    // Matches the frame nesting cap of the frame windows' scripts.
    private const int MaxFrameDepth = 8;

    /// <summary>
    /// The frames of one document at nesting <paramref name="depth"/>, or null past the
    /// nesting cap. <paramref name="rasterScale"/> is the device pixels per CSS pixel the
    /// page paints at. Frames paint at it so they are not upscaled.
    /// </summary>
    private LiveFrames? CreateLiveFrames(RenderOptions options, float rasterScale, StarlingHttpClient http, int depth, PixelBudget pixels)
        => depth >= MaxFrameDepth ? null : new LiveFrames(this, options.WithoutLoadHooks(), rasterScale, http, depth, pixels);

    private static bool HasFrames(Document document)
    {
        if (document.ElementsByTagName("iframe").Count != 0)
        {
            return true;
        }

        return HasEmbeddedDocument(document.ElementsByTagName("object"))
            || HasEmbeddedDocument(document.ElementsByTagName("embed"));

        static bool HasEmbeddedDocument(IReadOnlyList<Element> elements)
        {
            foreach (var element in elements)
            {
                if (HtmlIFrameElements.CanLoadEmbeddedResource(element))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Paints the documents that the <c>&lt;iframe&gt;</c> elements of one document show.
    /// The documents come from the frames' windows, so a frame shows its live DOM.
    /// Each frame lays out at its content box size with its own style sheets, fonts,
    /// images and nested frames, whatever its origin.
    /// </summary>
    internal sealed class LiveFrames : IDisposable
    {
        private readonly StarlingEngine _engine;
        private readonly RenderOptions _options;
        private readonly float _rasterScale;
        private readonly StarlingHttpClient _http;
        private readonly int _depth;
        private readonly PixelBudget _pixels;
        private readonly FrameSurfaceHost _host;
        private readonly Dictionary<Element, LiveFrame> _frames = new(ReferenceEqualityComparer.Instance);
        private readonly Lock _lock = new();
        private readonly Action<Element> _frameRemoved;
        private Document? _document;

        // A live collection refreshes only after a DOM mutation, so an unchanged frame does not walk the document.
        private (Document Document, IReadOnlyList<Element> Iframes, IReadOnlyList<Element> Objects, IReadOnlyList<Element> Embeds)? _containers;
        private bool _disposed;

        public LiveFrames(StarlingEngine engine, RenderOptions options, float rasterScale, StarlingHttpClient http, int depth, PixelBudget pixels)
        {
            _frameRemoved = Release;
            _engine = engine;
            _pixels = pixels;
            _options = options;
            _rasterScale = rasterScale;
            _http = http;
            _depth = depth;
            _host = new FrameSurfaceHost(Paint, ContentVersion) { PaintWithColorScheme = Paint };
        }

        /// <summary>Paints the frames of <paramref name="document"/> and loads the style
        /// sheets, fonts and images of every frame document it has now.</summary>
        public async Task LoadAllAsync(Document document, CancellationToken ct)
        {
            Show(document);
            foreach (var element in Containers(document))
            {
                ct.ThrowIfCancellationRequested();
                if (Frame(element) is { } frame)
                {
                    await frame.LoadAsync(ct).ConfigureAwait(false);
                }
            }

            Prune();
        }

        /// <summary>Loads the resources of the frame documents shown now, and completes
        /// when those loads have finished.</summary>
        public Task WhenLoadsSettle()
        {
            Document? document;
            lock (_lock)
            {
                document = _document;
            }

            if (document is null)
            {
                return Task.CompletedTask;
            }

            var loads = new PageLoop.PendingLoads();
            foreach (var element in Containers(document))
            {
                if (Frame(element) is { } frame)
                {
                    loads.Add(frame.LoadAsync(CancellationToken.None));
                    loads.Add(frame.Live.WhenFetchesSettle());
                    if (frame.Links is { } links)
                    {
                        loads.Add(links.WhenFetchesSettle());
                    }
                }
            }

            Prune();
            return loads.WhenAll();
        }

        public bool Pump(Action<Element, string> fire)
        {
            var worked = false;
            foreach (var frame in Snapshot())
            {
                worked |= frame.Pump(fire);
            }

            return worked;
        }

        /// <summary>Moves the media playback of the frame documents and their nested frames to the frame clock time
        /// <paramref name="nowMs"/>, then runs their media tasks. Returns true when a media element changed.</summary>
        public bool AdvanceMedia(double nowMs, Action<Element, string> fire)
        {
            var changed = false;
            foreach (var frame in Snapshot())
            {
                changed |= frame.Live.AdvanceMedia(nowMs, fire);
            }

            return changed;
        }

        public bool HasPendingWork => Any(static frame => frame.ViewportMayHaveChanged || frame.Live.HasPendingWork
            || frame.Links?.HasPendingFetches == true);

        /// <summary>True while a frame document's media fetch streams to an element before its
        /// <c>canplaythrough</c>.</summary>
        public bool HasStreamingMedia => Any(static frame => frame.Live.HasStreamingMedia);

        public void CancelInFlight()
        {
            foreach (var frame in Snapshot())
            {
                frame.Live.CancelInFlight();
                frame.Links?.CancelInFlight();
            }
        }

        private bool Any(Func<LiveFrame, bool> test)
        {
            foreach (var frame in Snapshot())
            {
                if (test(frame))
                {
                    return true;
                }
            }

            return false;
        }

        public bool HasLoadsToStart => Any(static frame => frame.ViewportMayHaveChanged || frame.Live.HasLoadsToStart);

        /// <summary>Adds the documents of the frames and their nested frames to <paramref name="documents"/>.
        /// Safe to call from any thread.</summary>
        public void AddDocuments(List<Document> documents)
        {
            lock (_lock)
            {
                foreach (var frame in _frames.Values)
                {
                    documents.Add(frame.Document);
                    frame.AddNestedDocuments(documents);
                }
            }
        }

        private LiveFrame[] Snapshot()
        {
            lock (_lock)
            {
                return _frames.Count == 0 ? [] : [.. _frames.Values];
            }
        }

        /// <summary>The frames whose documents this keeps resources and paints for.</summary>
        internal int Count
        {
            get
            {
                lock (_lock)
                {
                    return _frames.Count;
                }
            }
        }

        // HTML "destroy a child navigable": a frame removed from the document, or one
        // whose window ended, releases its layout, resources and painted surface.
        private void Prune()
        {
            List<LiveFrame>? removed = null;
            lock (_lock)
            {
                foreach (var (element, frame) in _frames)
                {
                    if (!element.IsConnected || (element.LocalName is "object" or "embed" && !element.ShowsEmbeddedDocument)
                        || !ReferenceEquals(element.OwnerDocument, _document)
                        || IFrameBinding.TryGetContext(element) is not { } context || !ReferenceEquals(context.Document, frame.Document))
                    {
                        (removed ??= []).Add(frame);
                    }
                }

                if (removed is null)
                {
                    return;
                }

                foreach (var frame in removed)
                {
                    _frames.Remove(frame.Element);
                }
            }

            foreach (var frame in removed)
            {
                frame.Dispose();
            }
        }

        private void Show(Document document)
        {
            lock (_lock)
            {
                if (_disposed || ReferenceEquals(_document, document))
                {
                    return;
                }

                if (_document is { } previous)
                {
                    FrameSurfaces.Detach(previous, _host);
                    previous.FrameElementRemoved -= _frameRemoved;
                }

                _document = document;
                FrameSurfaces.Attach(document, _host);
                document.FrameElementRemoved += _frameRemoved;
            }
        }

        // HTML "destroy a child navigable": a removed frame's document and its resources go with it.
        private void Release(Element element)
        {
            LiveFrame? frame;
            lock (_lock)
            {
                // Live collections retain their last enumeration until read again.
                // A removed child must be collectible even if the page never paints again.
                _containers = null;
                if (!_frames.Remove(element, out frame))
                {
                    return;
                }
            }

            frame.Dispose();
        }

        // The frame state of the document the frame element shows now. A navigated
        // frame shows a new document, which starts with no loaded resources.
        private LiveFrame? Frame(Element element)
        {
            if (!element.IsConnected || IFrameBinding.TryGetContext(element) is not { } context)
            {
                return null;
            }

            var url = UrlParser.Parse(context.DocumentUrl) is { IsOk: true } parsed ? parsed.Value : null;

            // Painting only, never script access: a file: frame paints inside a file: page.
            // The frame's load already logged a refusal, and this runs on every paint.
            if (url is { IsFile: true }
                && (element.OwnerDocument is not { } owner || Js.Hosting.DocumentLocalFiles.For(owner) is not { Reads: not LocalFileReads.None }))
            {
                return null;
            }
            lock (_lock)
            {
                if (_disposed)
                {
                    return null;
                }

                if (_frames.TryGetValue(element, out var frame) && ReferenceEquals(frame.Document, context.Document))
                {
                    return frame;
                }

                frame?.Dispose();
                frame = new LiveFrame(this, element, context.Document, url);
                context.Resources = frame.Resources;
                _frames[element] = frame;
                return frame;
            }
        }

        /// <summary>The layout that script in the window of <paramref name="document"/> reads, when
        /// <paramref name="element"/> shows that document. <paramref name="container"/> is the layout of the
        /// document that holds the element, which gives the frame its viewport.</summary>
        public BoxLayoutHost? LayoutHostFor(Element element, Document document, BoxLayoutHost container)
        {
            if (element.OwnerDocument is not { } owner)
            {
                return null;
            }

            // A frame window can exist before the first load or paint of its container's frames.
            Show(owner);
            return Frame(element) is { } frame && ReferenceEquals(frame.Document, document) ? frame.ScriptLayout(container) : null;
        }

        private DocumentImage? Paint(Element element, int width, int height, ScrollbarMode scrollbars)
            => Paint(element, width, height, scrollbars, default);

        private DocumentImage? Paint(Element element, int width, int height, ScrollbarMode scrollbars, FrameColorScheme scheme)
        {
            if (Frame(element) is not { } frame)
            {
                return null;
            }

            // A frame that navigated after load paints before its resources arrive.
            // Their arrival changes the frame's version, which repaints it.
            _ = frame.LoadAsync(CancellationToken.None);
            return frame.Paint(width, height, scrollbars, scheme);
        }

        private IEnumerable<Element> Containers(Document document)
        {
            lock (_lock)
            {
                if (_containers is not { } cached || !ReferenceEquals(cached.Document, document))
                {
                    cached = (document, document.GetElementsByTagName("iframe"), document.GetElementsByTagName("object"),
                        document.GetElementsByTagName("embed"));
                    _containers = cached;
                }

                return cached.Objects.Count == 0 && cached.Embeds.Count == 0 ? cached.Iframes
                    : cached.Iframes.Concat(cached.Objects.Concat(cached.Embeds).Where(static element => element.ShowsEmbeddedDocument));
            }
        }

        private int ContentVersion()
        {
            Document? document;
            lock (_lock)
            {
                document = _document;
            }

            if (document is null)
            {
                return 0;
            }

            var version = new HashCode();
            foreach (var element in Containers(document))
            {
                version.Add(Frame(element)?.ContentVersion ?? 0);
            }

            Prune();
            return version.ToHashCode();
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_document is { } document)
                {
                    FrameSurfaces.Detach(document, _host);
                    document.FrameElementRemoved -= _frameRemoved;
                }

                foreach (var frame in _frames.Values)
                {
                    frame.Dispose();
                }

                _frames.Clear();
            }
        }

        /// <summary>One document a frame shows, with the resources it paints with.</summary>
        private sealed class LiveFrame : IDisposable
        {
            private readonly LiveFrames _owner;
            private readonly StarlingUrl? _documentUrl;
            private readonly ImageFetcher _images;
            private readonly StylesheetFetcher _stylesheets;
            private readonly FontFaceRegistry _webFonts;
            private readonly FontFaceFetcher _fontFaces;
            private readonly Lock _loadLock = new();
            private readonly Starling.Layout.Scroll.ScrollStateStore _scrollState = new();
            private readonly BoxLayoutHost _layout;
            private ScriptFetcher? _scripts;
            private Starling.Layout.Incremental.LayoutSession? _layoutSession;
            private Task? _load;
            private Action? _resourcesReady;
            private int _loadedCount;
            private (int Version, int Width, int Height, ScrollbarMode Scrollbars, FrameColorScheme Scheme, DocumentImage Image)? _painted;

            // The layout of the container document, once the frame has a window.
            private BoxLayoutHost? _container;
            private (int Width, int Height) _viewport;
            private bool _prefersDark;
            private int _imageLayoutVersion = -1;
            private (int Width, int Height, bool Dark) _imageViewport;

            // The container's boxes are being painted, so its layout must not run.
            private bool _painting;

            public LiveFrame(LiveFrames owner, Element element, Document document, StarlingUrl? documentUrl)
            {
                _owner = owner;
                Element = element;
                Document = document;
                _documentUrl = documentUrl;
                var engine = owner._engine;
                // The frame document's own fetches are made by its origin.
                var url = documentUrl ?? UrlParser.Parse("about:blank").Value;
                var client = new FetchClient(url, Origin.Of(url), EnvironmentPolicies.ForFrameDocument(document, documentUrl),
                    Js.Hosting.DocumentLocalFiles.For(document) ?? new LocalFileGuard(LocalFileReads.None.Instance, engine.ReportConsoleError),
                    Js.Hosting.DocumentReferrers.LivePolicyOf(document))
                {
                    EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(document),
                    Timing = Bindings.PerformanceBinding.ResourceTimingsFor(document, "css"),
                    Preloads = Net.Fetch.ResourcePreloads.ForDocument(document),
                    ServiceWorker = Bindings.ServiceWorkerFetch.ForDocument(document),
                };
                _images = new ImageFetcher(engine._loggerFactory, owner._http, client, ImageLoadLimits.Default,
                    engine.CreateLiveFrames(owner._options, owner._rasterScale, owner._http, owner._depth + 1, owner._pixels), owner._pixels);
                _stylesheets = new StylesheetFetcher(engine._loggerFactory, owner._http, client, document);
                Resources = new IFrameBinding.FrameResources(StartSheet, DelayLoad, (session, fetchScript, ct) =>
                {
                    var headerModules = client.Preloads?.TakeLinkHeader() is { } header
                        ? LinkResourceLoader.StartHeaderPreloads(header, owner._http, _scripts?.Client ?? client,
                            fetchScript, Media(), owner._options.FontSize, ct)
                        : null;
                    Links = new LinkResourceLoader(_stylesheets, fetchScript, owner._http, client, session,
                        owner._options.WorkQueued, owner._options.FontSize, ct);
                    Links.QueueHeaderModules(headerModules);
                    document.NodeConnected += Links.OnConnected;
                    document.ResourceAttributeChanged += Links.OnAttributeChanged;
                })
                {
                    MeasureContent = MeasureContent,
                    CreateScriptFetcher = (window, ct) =>
                    {
                        _scripts ??= new ScriptFetcher(engine._loggerFactory, owner._http,
                            client with { Origin = window.Origin }, engine._scripting.ForWindow(window), ct)
                        {
                            InitialFontSize = owner._options.FontSize,
                        };
                        return _scripts.FetchSourceAsync;
                    },
                };
                _webFonts = new FontFaceRegistry();
                _webFonts.Track(document.Fonts);
                _fontFaces = new FontFaceFetcher(engine._loggerFactory, owner._http, client);
                // CSS 2 section 10.3.2: a replaced element without a size is 300px by 150px.
                _viewport = (AttributeSize(element, "width", 300), AttributeSize(element, "height", 150));
                _prefersDark = owner._options.PreferredColorScheme == Css.Media.ColorScheme.Dark;
                _imageViewport = (_viewport.Width, _viewport.Height, _prefersDark);
                Live = _images.AttachLive(document,
                    new ImageSourceContext(_viewport.Width, owner._options.FontSize, owner._options.DeviceScaleFactor, Media()),
                    () => engine.EnumerateAuthorSheets(document, _stylesheets), honorLazy: false, owner._options.WorkQueued);
                _layout = new BoxLayoutHost(document, _ => LayOut(), BuildCascade, _scrollState, _images.Frames, LayoutInputs);
                Live.Layout = _layout;
                Live.RefreshViewport = RefreshImageViewport;
            }

            private static int AttributeSize(Element frame, string attribute, int fallback) =>
                int.TryParse(frame.GetAttribute(attribute), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
                    ? value
                    : fallback;

            /// <summary>The layout that script in the frame's window reads. Paint shows the same boxes.</summary>
            public BoxLayoutHost ScriptLayout(BoxLayoutHost container)
            {
                _container = container;
                return _layout;
            }

            // Round the fitted viewport as paint rounds it. A frame without
            // a box keeps its last size.
            private (int Width, int Height) Viewport()
            {
                if (!_painting && _container is { } container && container.TryGetFrameViewport(Element, out var box, out var scheme))
                {
                    var zoom = container.FrameStyle(Element)?.EffectiveZoom ?? 1;
                    _viewport = ((int)Math.Ceiling(box.Width / zoom), (int)Math.Ceiling(box.Height / zoom));
                    _prefersDark = scheme.PrefersDark;
                }

                if (_initialViewport is { } initial)
                {
                    return _container?.FrameStyle(Element)?.FrameSizesWidth switch
                    {
                        true => (initial.Width, _viewport.Height),
                        false => (_viewport.Width, initial.Height),
                        null => _viewport,
                    };
                }
                return _viewport;
            }

            private (int Width, int Height)? _initialViewport;

            private (double Width, double Height) MeasureContent()
            {
                _initialViewport ??= Viewport();
                _layout.EnsureLaidOut();
                var size = _scrollState.DocumentExtent;
                return (size.Width, size.Height);
            }

            private HeldLayoutInputs LayoutInputs()
            {
                // As for paint, a script read starts the load, and the resources that arrive change the
                // inputs. The load runs once, and a document that is still being parsed has not named
                // all of its resources.
                if (_load is null && Document.ReadyState != DocumentReadyState.Loading)
                {
                    _ = LoadAsync(CancellationToken.None);
                }

                var (width, height) = Viewport();
                var (version, time) = Css.Animations.AnimationTimeline.For(Document).Animations.ScriptLayoutInputs;
                return new HeldLayoutInputs(version, time, _images.Version, _webFonts.Version,
                    new FrameLayoutInputs(width, height, Document.StyleSheetVersion, Volatile.Read(ref _loadedCount), _prefersDark));
            }

            private Starling.Css.Media.MediaContext Media()
            {
                var (width, height) = Viewport();
                return Media(width, height);
            }

            private Starling.Css.Media.MediaContext Media(int width, int height)
            {
                var media = _owner._options.MediaFor(new LayoutSize(width, height)) with
                {
                    ColorScheme = _prefersDark ? Css.Media.ColorScheme.Dark : Css.Media.ColorScheme.Light,
                };
                Document.Fonts.Media = media;
                return media;
            }

            // An iframe's content box, including any CSS sizing, determines
            // the source size and media conditions in its child document.
            public bool ViewportMayHaveChanged => Live.HasResponsiveImages && _container is not null
                && (_imageLayoutVersion != Element.OwnerDocument?.LayoutInvalidationVersion
                    || _imageViewport != (_viewport.Width, _viewport.Height, _prefersDark));

            private void RefreshImageViewport()
            {
                if (_painting || !Live.HasResponsiveImages || _container is null)
                {
                    return;
                }
                var (width, height) = Viewport();
                _imageLayoutVersion = Element.OwnerDocument?.LayoutInvalidationVersion ?? 0;
                if (_imageViewport != (width, height, _prefersDark))
                {
                    _imageViewport = (width, height, _prefersDark);
                    Live.EnvironmentChanged(new ImageSourceContext(width, _owner._options.FontSize,
                        _owner._options.DeviceScaleFactor, Media(width, height)));
                }
            }

            private Starling.Css.Cascade.StyleEngine BuildCascade()
                => _owner._engine._layout.BuildStyleEngine(Document, _owner._options.FontSize, _stylesheets.Resolve, Media(), _webFonts);

            private (Starling.Layout.Box.BlockBox Root, Starling.Css.Cascade.StyleEngine Style) LayOut()
            {
                using var span = StarlingTelemetry.Span("engine", "layout_frame");
                var (width, height) = Viewport();
                (var root, var style, _layoutSession) = _owner._engine._layout.LayoutDocumentForScript(
                    _layoutSession, Document, new LayoutSize(width, height), _owner._options.FontSize, _images, _stylesheets.Resolve, _webFonts,
                    Media(), _scrollState, CancellationToken.None);
                return (root, style);
            }

            public Element Element { get; }

            public Document Document { get; }

            public ImageFetcher.LiveImages Live { get; }

            public IFrameBinding.FrameResources Resources { get; }

            public LinkResourceLoader? Links { get; private set; }

            private bool DelaysLoad => Live.ImagesDelayLoad || Links?.HasPendingFetches == true;

            private bool DelayLoad(Action resume)
            {
                if (!DelaysLoad)
                {
                    return false;
                }

                _resourcesReady = resume;
                return true;
            }

            public bool Pump(Action<Element, string> fire)
            {
                var worked = Links?.CompleteFinished() == true;
                RefreshImageViewport();
                worked |= Live.Pump(fire, nearViewport: null);
                if (_resourcesReady is { } resume && !DelaysLoad)
                {
                    _resourcesReady = null;
                    resume();
                    return true;
                }

                return worked;
            }

            private IFrameBinding.PendingSheet? StartSheet(Element element, CancellationToken ct)
            {
                if (!element.IsConnected || element.HasAttribute("disabled"))
                {
                    return null;
                }

                bool BlocksScripts() => !HtmlLinkElements.HasRelationship(element, HtmlLinkElements.Relationships.Alternate)
                    && (element.GetAttribute("media") is not { Length: > 0 } query || ImageFetcher.LiveImages.MatchesMedia(query, Media()));

                if (element.LocalName == "style")
                {
                    if (element.Sheet is not { } inline || Document.BaseUrl is not { } baseUrl
                        || !CssImportLoader.LeadingImports(inline.CascadeSheet).Any())
                    {
                        return null;
                    }

                    var imports = _stylesheets.Imports.LoadAsync(inline.CascadeSheet, baseUrl, LinkResourceLoader.BlockingMedia(element), ct);
                    return new(imports, () => CssImportLoader.Attach(inline, imports.Result), BlocksScripts());
                }

                if (_stylesheets.TryGetSheetUrl(element) is not { } url)
                {
                    return null;
                }

                var fetch = _stylesheets.JoinLinkSheetAsync(url, element, ct);
                return new(fetch, () =>
                {
                    if (element.IsConnected && fetch.Result is { } loaded && _stylesheets.TryGetSheetUrl(element) == url)
                    {
                        DocumentStyleSheets.SetLinkSheet(element, loaded.Fetched.Sheet, url.ToString(), loaded.Fetched.CorsSameOrigin);
                        if (element.Sheet is { } sheet)
                        {
                            CssImportLoader.Attach(sheet, loaded.Imports);
                        }
                    }
                }, BlocksScripts());
            }

            public int ContentVersion => HashCode.Combine(
                Document.LayoutInvalidationVersion,
                Document.StyleSheetVersion,
                HashCode.Combine(CanvasElements.ContentVersion(Document), HtmlVideoFrames.ContentVersion(Document),
                    HtmlMediaControls.Version(Document), _images.AnimationVersion),
                FrameSurfaces.ContentVersion(Document),
                _images.Version,
                _webFonts.Version,
                _scrollState.OffsetVersion,
                Volatile.Read(ref _loadedCount));

            public void AddNestedDocuments(List<Document> documents) => _images.Frames?.AddDocuments(documents);

            /// <summary>Starts the initial resource pass once. The page loop handles later image and link changes.</summary>
            public Task LoadAsync(CancellationToken ct)
            {
                // The parser owns its links until it reaches the end. A paint must not expose later sheets early.
                if (Resources.HasPendingSheets || (_container is not null && Document.ReadyState == DocumentReadyState.Loading))
                {
                    return Task.CompletedTask;
                }

                lock (_loadLock)
                {
                    return _load ??= LoadCoreAsync(ct);
                }
            }

            private async Task LoadCoreAsync(CancellationToken ct)
            {
                using var span = StarlingTelemetry.Span("engine", "load_frame_resources");
                var options = _owner._options;
                try
                {
                    async Task FetchSheetsThenFontsAsync()
                    {
                        // A scripted frame already processes parser sheets and live links on the page thread.
                        if (Links is null)
                        {
                            await _stylesheets.FetchAllAsync(Document, ct).ConfigureAwait(false);
                        }

                        var outcomes = await _fontFaces
                            .FetchAllAsync(_owner._engine.EnumerateAuthorSheets(Document, _stylesheets), Document.Fonts.Media, _webFonts, _owner._engine.FontUsesOf(Document, _stylesheets, options), firstPaint: false, ct)
                            .ConfigureAwait(false);
                        FontFaceFetcher.RecordOutcomes(Document, outcomes);
                    }

                    await Task.WhenAll(
                        _images.FetchAllAsync(Document, options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, ct),
                        FetchSheetsThenFontsAsync()).ConfigureAwait(false);
                    await _images
                        .FetchBackgroundsAsync(Document, _owner._engine.EnumerateAuthorSheets(Document, _stylesheets), options.DeviceScaleFactor, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    StarlingEngineFrameLog.FrameLoadFailed(_owner._engine._log, _documentUrl?.ToString() ?? "", ex.Message);
                }
                finally
                {
                    Interlocked.Increment(ref _loadedCount);
                }
            }

            /// <summary>The document laid out with the frame's content box as its viewport, with the
            /// scrollbars of <paramref name="scrollbars"/>. A frame that has not changed since its last
            /// paint in the same mode reuses that paint.</summary>
            public DocumentImage Paint(int width, int height, ScrollbarMode scrollbars, FrameColorScheme scheme)
            {
                var version = ContentVersion;
                if (_painted is { } painted && painted.Version == version && painted.Width == width && painted.Height == height
                    && painted.Scrollbars == scrollbars && painted.Scheme == scheme)
                {
                    return painted.Image;
                }

                using var span = StarlingTelemetry.Span("engine", "paint_frame");
                _viewport = (width, height);
                _prefersDark = scheme.PrefersDark;
                _painting = true;
                try
                {
                    var (root, _) = _layout.MaterializeForPaint();
                    var scroll = _scrollState.Root;
                    var painter = _owner._engine._layout.Renderer;
                    var image = painter.PlanEmbeddedDocument(
                        root, new Starling.Layout.Rect(scroll.OffsetX, scroll.OffsetY, width, height), _owner._rasterScale,
                        _images, _webFonts, _scrollState, scrollbars, scheme.UsesDark);
                    _painted?.Image.Dispose();
                    _painted = (ContentVersion, width, height, scrollbars, scheme, image);
                    return image;
                }
                finally
                {
                    _painting = false;
                }
            }

            public void Dispose()
            {
                // Script can outlive the frame. Stop scheduling loads before cancelling in-flight requests.
                _layout.Detach();
                Live.Detach();
                if (Links is { } links)
                {
                    Document.NodeConnected -= links.OnConnected;
                    Document.ResourceAttributeChanged -= links.OnAttributeChanged;
                    links.Stop();
                }

                _painted?.Image.Dispose();
                _scripts?.Dispose();
                _images.Dispose();
                _stylesheets.Dispose();
                _webFonts.Dispose();
                _fontFaces.Dispose();
            }
        }
    }
}

internal static partial class StarlingEngineFrameLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "iframe load failed: {Url}: {Message}")]
    public static partial void FrameLoadFailed(ILogger logger, string url, string message);
}
