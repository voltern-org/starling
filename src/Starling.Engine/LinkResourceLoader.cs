// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Starling.Codecs;
using Starling.Common.Text;
using Starling.Css.Cssom;
using Starling.Css.FontLoading;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;
using Relationships = Starling.Dom.HtmlLinkElements.Relationships;

namespace Starling.Engine;

/// <summary>
/// HTML §4.2.4 "fetch and process the linked resource" for the
/// <c>&lt;link&gt;</c> types that fire <c>load</c> and <c>error</c> while a page
/// runs script: "stylesheet", "preload" (§4.6.7.15) and "modulepreload" (§4.6.8). A link
/// is processed when it becomes connected or the relevant attributes change.
/// Parser links get their event the same way.
/// </summary>
/// <remarks>
/// The DOM hooks only queue requests. The engine's pump completes them, so
/// sheets, modules and events change the document on the thread that runs
/// script. A link with both types is processed as a stylesheet.
/// </remarks>
internal sealed partial class LinkResourceLoader
{
    /// <summary>One fetch for one link. <see cref="Complete"/> runs on the
    /// script thread after <see cref="Fetch"/> finishes and returns true for
    /// <c>load</c>, false for <c>error</c>. <see cref="Cancel"/>, when set,
    /// aborts the fetch once the request is replaced or its link leaves the
    /// document.</summary>
    private sealed record Request(Element? Link, Task Fetch, Func<bool> Complete, CancellationTokenSource? Cancel, bool DelaysLoad = false);

    /// <summary>The imports a sheet gained after it loaded, from an inserted
    /// <c>&lt;style&gt;</c>, new text or <c>insertRule</c>. <see cref="Cancel"/>
    /// aborts the fetches when the sheet leaves the document.</summary>
    private sealed record ImportLoad(CssomStyleSheet Sheet, Task<LoadedImports> Fetch, CancellationTokenSource Cancel);

    // Unknown as values default to script. Only known states outside the
    // module preload destinations reject a modulepreload request.
    private static readonly FrozenSet<string> NonModuleDestinations = FrozenSet.ToFrozenSet(
    [
        "audio", "document", "embed", "fetch", "font", "frame", "iframe", "image", "manifest", "object",
        "report", "track", "video", "webidentity", "xslt",
    ], StringComparer.OrdinalIgnoreCase);

    private readonly StylesheetFetcher _stylesheets;
    private readonly ScriptFetcherDelegate _fetchScript;
    private readonly StarlingHttpClient _http;
    private readonly FetchClient _client;
    private readonly IScriptSession _session;
    // Ends with the navigation or with the page, whichever comes first.
    private readonly CancellationTokenSource _lifetime;

    // The fetches a document stop cancels, under the lifetime. Cancelled scopes are not disposed, because a
    // fetch still registering on its token would fail.
    private CancellationTokenSource _fetchScope;

    private CancellationToken FetchToken => _fetchScope.Token;
    // Guarded by _pending: the live pump and an off-thread script continuation
    // can both reach the DOM hooks.
    private readonly List<Request> _pending = [];
    // The current request of each link. A request it replaced completes
    // without an effect or an event (HTML §4.6.8 "process the linked resource" step 2).
    private readonly Dictionary<Element, Request> _current = new(ReferenceEqualityComparer.Instance);
    private readonly ConditionalWeakTable<Element, object> _deferredPreloads = new();
    // Guarded by _pending.
    private readonly List<ImportLoad> _imports = [];
    // The import rules already loaded or loading. Touched on the script thread only.
    private readonly ConditionalWeakTable<CssomImportRule, object> _requestedImports = new();
    // The sheet of each <style> element at the last scan, and the sheets
    // whose load or error event is still due. Touched on the script thread only.
    private readonly ConditionalWeakTable<Element, CssomStyleSheet> _styleSheets = new();
    private readonly List<(Element Style, CssomStyleSheet Sheet)> _styleEvents = [];
    private int _queuedStyleEvents;
    private Document? _document;
    private long _scannedVersion = -1;
    private readonly Action? _workQueued;
    private readonly double _initialFontSize;

    public LinkResourceLoader(
        StylesheetFetcher stylesheets, ScriptFetcherDelegate fetchScript, StarlingHttpClient http, FetchClient client, IScriptSession session,
        Action? workQueued, double initialFontSize, CancellationToken ct)
    {
        _workQueued = workQueued;
        _initialFontSize = initialFontSize;
        _stylesheets = stylesheets;
        _fetchScript = fetchScript;
        _http = http;
        _client = client;
        _session = session;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _fetchScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (client.Preloads?.HeaderFetches is { IsCompleted: false } loading)
        {
            PageLoop.SignalWhenDone(workQueued, loading);
        }
    }

    internal sealed record ParserPreload(Task<bool>? Resource = null, Task<ScriptSource?>? Module = null,
        RequestDestination? ModuleDestination = null, string? ModuleUrl = null);

    // Style links start in the stylesheet scan, other resources alongside
    // scripts. The realm alone updates the module map and dispatches events.
    internal static void StartParserPreload(Element link, ScriptFetcher scripts, CancellationToken ct, bool styleOnly = false)
    {
        var rel = HtmlLinkElements.Rel(link);
        if ((rel & Relationships.StyleSheet) != 0 || (rel & (Relationships.Preload | Relationships.ModulePreload)) == 0
            || scripts.ParserPreloads?.ContainsKey(link) == true || !MatchesMedia(link))
        {
            return;
        }

        if ((rel & Relationships.Preload) != 0)
        {
            var destination = DestinationOf(link);
            if (destination != Preload.None && (!styleOnly || destination == Preload.Style)
                && PreloadUrl(link, destination, scripts.InitialFontSize) is { } url)
            {
                var fetch = FetchPreloadAsync(scripts.Http, scripts.Client, url, destination, link, ct);
                (scripts.ParserPreloads ??= [])[link] = new ParserPreload(Resource: fetch);
            }
        }
        else if (!styleOnly && ModuleDestination(link.GetAttribute("as")) is { } moduleDestination
            && link.GetAttribute("href") is { Length: > 0 } href && link.OwnerDocument?.ResolveUrl(href) is { } url)
        {
            var module = FetchModule(link, url, moduleDestination, scripts.FetchSourceAsync, scripts.Client, ct);
            (scripts.ParserPreloads ??= [])[link] = new ParserPreload(Module: module, ModuleDestination: moduleDestination, ModuleUrl: url.ToString());
        }
    }

    /// <summary>Queues the links the parser inserted, so they fire their events.</summary>
    public void QueueParserLinks(Document document, Dictionary<Element, ParserPreload>? preloads)
    {
        _document = document;
        foreach (var node in document.ShadowIncludingDescendants())
        {
            if (node is Element { LocalName: "link" } link)
            {
                Process(link, preloads?.GetValueOrDefault(link));
            }
            else if (node is Element { LocalName: "style" } style)
            {
                OnStyleBlockUpdated(style);
            }
        }
    }

    /// <summary>Takes over the links of a document that has completely loaded. Their sheets have loaded and
    /// fired their events, so only later changes start loads.</summary>
    public void AdoptLoadedDocument(Document document) => _document = document;

    public void OnConnected(Node node)
    {
        if (node is Element { LocalName: "link" } link)
        {
            Process(link);
        }
    }

    public void OnAttributeChanged(Element element, string name)
    {
        if (element.LocalName != "link" || !element.IsConnected)
        {
            return;
        }

        if (name == "type" && HtmlLinkElements.HasRelationship(element, Relationships.StyleSheet))
        {
            if (SupportsStyleType(element))
            {
                lock (_pending)
                {
                    if (_current.ContainsKey(element) || element.Sheet is not null)
                    {
                        return;
                    }
                }
            }
            Process(element);
            return;
        }

        if (name is "href" or "rel" or "disabled"
            || name == "crossorigin" && HtmlLinkElements.HasRelationship(element, Relationships.StyleSheet)
            || name == "as" && (HtmlLinkElements.Rel(element) & (Relationships.Preload | Relationships.StyleSheet)) == Relationships.Preload
            || name is "type" or "media" && _deferredPreloads.TryGetValue(element, out _))
        {
            Process(element);
        }
    }

    internal static bool SupportsStyleType(Element link) =>
        link.GetAttribute("type") is not { Length: > 0 } hint
        || MimeTypeRecord.Parse(hint) is { } mime && MatchType(mime) == Preload.Style;

    internal static bool IsBlockingSheet(Element element) =>
        HtmlLinkElements.BlocksRendering(element) && !element.HasAttribute("disabled")
        && (element.LocalName == "style" || HtmlLinkElements.HasRelationship(element, Relationships.StyleSheet)
            && SupportsStyleType(element) && !HtmlLinkElements.IsAlternateStyleSheet(element))
        && MatchesMedia(element);

    internal static MediaContext? BlockingMedia(Node? owner) =>
        owner is Element element && IsBlockingSheet(element) ? element.OwnerDocument?.Fonts.Media : null;

    private static bool MatchesMedia(Element element) =>
        element.GetAttribute("media") is not { Length: > 0 } media
        || MediaQueryEvaluator.Evaluate(MediaQueryParser.ParseList(new CssParser(media).ParseComponentValueList()), element.OwnerDocument!.Fonts.Media);

    // HTML §4.2.8: only matching parser sheets block script. In particular,
    // waiting for every link here could deadlock on an unrelated preload.
    public Task PendingParserStyles(IReadOnlyList<Element> elements)
    {
        StartImports();
        var pending = new PageLoop.PendingLoads();
        foreach (var element in elements)
        {
            if (!element.IsConnected || element.HasAttribute("disabled") || !MatchesMedia(element))
            {
                continue;
            }

            lock (_pending)
            {
                if (HtmlLinkElements.HasRelationship(element, Relationships.StyleSheet) && _current.TryGetValue(element, out var request))
                {
                    pending.Add(request.Fetch);
                }

                foreach (var import in _imports)
                {
                    if (import.Sheet.OwnerNode == element)
                    {
                        pending.Add(import.Fetch);
                    }
                }
            }
        }

        return pending.WhenSettled();
    }

    /// <summary>Before load, wait only for sheets and imports. A snapshot
    /// can still wait for preload events after load.</summary>
    public async Task<bool> DrainAsync(CancellationToken ct, bool includePreloads)
    {
        if (includePreloads)
        {
            await WaitForHeaderPreloadsAsync(_client, ct).ConfigureAwait(false);
            _lifetime.Token.ThrowIfCancellationRequested();
        }
        if (!includePreloads && CompleteFinished())
        {
            return true;
        }
        StartImports();
        Request[] batch;
        ImportLoad[] imports;
        lock (_pending)
        {
            if (_imports.Count == 0 && (includePreloads ? _pending.Count == 0 : !_pending.Exists(static r => r.DelaysLoad)))
            {
                return FireStyleEvents();
            }

            if (includePreloads)
            {
                batch = [.. _pending];
                _pending.Clear();
            }
            else
            {
                batch = [.. _pending.Where(static r => r.DelaysLoad)];
                _pending.RemoveAll(static r => r.DelaysLoad);
            }
            imports = [.. _imports];
            _imports.Clear();
        }

        foreach (var request in batch)
        {
            await request.Fetch.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
            _lifetime.Token.ThrowIfCancellationRequested();
            Complete(request);
        }

        foreach (var import in imports)
        {
            await ((Task)import.Fetch).WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
            _lifetime.Token.ThrowIfCancellationRequested();
            CompleteImport(import);
        }

        FireStyleEvents();
        return true;
    }

    /// <summary>HTML "abort a document": cancels the loads in flight. They fire no event, and later loads
    /// start as before.</summary>
    public void CancelInFlight()
    {
        var cancelled = _fetchScope;
        _fetchScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cancelled.Cancel();
        lock (_pending)
        {
            _pending.Clear();
            _current.Clear();
            foreach (var import in _imports)
            {
                import.Cancel.Cancel();
            }

            _imports.Clear();
        }
    }

    /// <summary>Aborts the fetches in flight. The page that owned them is gone.</summary>
    public void Stop()
    {
        _lifetime.Cancel();
        lock (_pending)
        {
            _pending.Clear();
            _current.Clear();
            foreach (var import in _imports)
            {
                import.Cancel.Dispose();
            }

            _imports.Clear();
        }
    }

    /// <summary>Completes when the fetches queued now have finished, whatever their outcome.</summary>
    public Task WhenFetchesSettle()
    {
        var pending = new PageLoop.PendingLoads();
        if (_client.Preloads?.HeaderFetches is { IsCompleted: false } loading)
        {
            pending.Add(loading);
        }
        lock (_pending)
        {
            foreach (var request in _pending)
            {
                pending.Add(request.Fetch);
            }

            foreach (var import in _imports)
            {
                pending.Add(import.Fetch);
            }
        }

        return pending.WhenSettled();
    }

    /// <summary>Preloads can finish after the window's load event. Their consumers
    /// decide independently whether to delay it.</summary>
    public bool DelaysLoad
    {
        get
        {
            lock (_pending)
            {
                return _imports.Count > 0 || Volatile.Read(ref _queuedStyleEvents) > 0 || _pending.Exists(static r => r.DelaysLoad);
            }
        }
    }

    /// <summary>True while a queued fetch has not completed.</summary>
    public bool HasPendingFetches
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count > 0 || _imports.Count > 0 || _client.Preloads?.HeaderFetches is { IsCompleted: false };
            }
        }
    }

    /// <summary>Completes the queued requests whose fetch has finished, without
    /// waiting. Returns true when one completed.</summary>
    public bool CompleteFinished(bool includePreloads = true)
    {
        StartImports();
        List<Request>? done = null;
        List<ImportLoad>? imported = null;
        lock (_pending)
        {
            for (var i = 0; i < _imports.Count;)
            {
                if (_imports[i].Fetch.IsCompleted)
                {
                    (imported ??= []).Add(_imports[i]);
                    _imports.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }

            for (var i = 0; i < _pending.Count;)
            {
                if ((includePreloads || _pending[i].DelaysLoad) && _pending[i].Fetch.IsCompleted)
                {
                    (done ??= []).Add(_pending[i]);
                    _pending.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
        }

        foreach (var import in imported ?? [])
        {
            CompleteImport(import);
        }

        foreach (var request in done ?? [])
        {
            Complete(request);
        }

        var fired = includePreloads && FireStyleEvents();
        return done is not null || imported is not null || fired;
    }

    // HTML §4.2.6 "update a style block": each new sheet of a <style> element
    // fires load once its imports settle, or error when one failed. An
    // ignored import, such as a cycle, is not a failure.
    internal void OnStyleBlockUpdated(Element style)
    {
        if (style.IsConnected && style.Sheet is { } sheet)
        {
            ObserveSheet(style, sheet);
        }
    }

    private void ObserveSheet(Element style, CssomStyleSheet sheet)
    {
        if (_styleSheets.TryGetValue(style, out var seen) && ReferenceEquals(seen, sheet))
        {
            return;
        }

        _styleSheets.AddOrUpdate(style, sheet);
        if (_document is not null && style.OwnerDocument != _document)
        {
            // A document without a browsing context has no fetch client.
            // Its style block can finish without loading subresources.
            QueueStyleEvent(style, failed: false);
            return;
        }

        _styleEvents.Add((style, sheet));
    }

    private bool FireStyleEvents()
    {
        if (_styleEvents.Count == 0)
        {
            return false;
        }

        HashSet<CssomStyleSheet> loading;
        lock (_pending)
        {
            loading = new HashSet<CssomStyleSheet>(_imports.Select(static i => Root(i.Sheet)), ReferenceEqualityComparer.Instance);
        }

        var due = new List<(Element Style, CssomStyleSheet Sheet)>();
        for (var i = 0; i < _styleEvents.Count;)
        {
            var (style, sheet) = _styleEvents[i];
            var superseded = !style.IsConnected || !ReferenceEquals(style.Sheet, sheet);
            if (superseded || !loading.Contains(sheet))
            {
                _styleEvents.RemoveAt(i);
                // A change cancels unfinished imports. Events for sheets that
                // finished before the change still belong to their element.
                if (!superseded || !CssImportLoader.ImportRules([sheet]).Any(static pair =>
                    pair.Rule.StyleSheet is null && !pair.Rule.LoadFailed))
                {
                    due.Add((style, sheet));
                }
            }
            else
            {
                i++;
            }
        }

        foreach (var (style, sheet) in due)
        {
            QueueStyleEvent(style, CssImportLoader.HasFailedImport(sheet));
        }

        return due.Count > 0;

        static CssomStyleSheet Root(CssomStyleSheet sheet)
        {
            while (sheet.ParentStyleSheet is { } parent)
            {
                sheet = parent;
            }

            return sheet;
        }
    }

    private void QueueStyleEvent(Element style, bool failed)
    {
        var token = FetchToken;
        Interlocked.Increment(ref _queuedStyleEvents);
        if (_document is null || !HtmlPopover.TryQueueElementTask(_document, Dispatch))
        {
            Dispatch();
        }

        void Dispatch()
        {
            try
            {
                if (!token.IsCancellationRequested)
                {
                    _session.DispatchEvent(style, new Event(failed ? "error" : "load") { IsTrusted = true });
                }
            }
            finally
            {
                Interlocked.Decrement(ref _queuedStyleEvents);
            }
        }
    }

    private void Process(Element link, ParserPreload? parserPreload = null)
    {
        Request? replaced;
        lock (_pending)
        {
            _current.Remove(link, out replaced);
            _deferredPreloads.Remove(link);
            if (CreateRequest(link, parserPreload) is { } request)
            {
                _current[link] = request;
                _pending.Add(request);
                PageLoop.SignalWhenDone(_workQueued, request.Fetch);
            }
        }

        Abort(replaced);
    }

    // HTML §4.6.7: a link that left the document no longer processes its
    // resource, so its fetches stop.
    private void AbortDisconnectedLinks()
    {
        List<Request>? gone = null;
        lock (_pending)
        {
            foreach (var (link, request) in _current)
            {
                if (!link.IsConnected)
                {
                    (gone ??= []).Add(request);
                }
            }

            foreach (var request in gone ?? [])
            {
                _current.Remove(request.Link!);
            }
        }

        foreach (var request in gone ?? [])
        {
            Abort(request);
        }
    }

    private static void Abort(Request? request)
    {
        if (request?.Cancel is { } cancel)
        {
            cancel.Cancel();
        }
    }

    private Request? CreateRequest(Element link, ParserPreload? parserPreload)
    {
        if (link.IsConnected && _stylesheets.TryGetSheetUrl(link) is { } sheetUrl)
        {
            // HTML §4.6.7.17: the link's load waits for its critical
            // subresources, the imported sheets. A failed import does not fail
            // the link, as CSSOM gives it no effect on the importing sheet.
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(FetchToken);
            var sheetFetch = _stylesheets.LoadLinkSheetAsync(sheetUrl, link, cancel.Token);
            // A cached response, including its imports, can already apply to
            // the new owner. Its event still runs in a later task.
            if (sheetFetch.IsCompletedSuccessfully && sheetFetch.Result is not null)
            {
                Attach();
                return new Request(link, sheetFetch, static () => true, cancel, DelaysLoad: true);
            }

            return new Request(link, sheetFetch, Attach, cancel, DelaysLoad: true);

            bool Attach()
            {
                var loaded = sheetFetch.IsCompletedSuccessfully ? sheetFetch.Result : null;
                DocumentStyleSheets.SetLinkSheet(link, loaded?.Fetched.Sheet, sheetUrl.ToString(), loaded?.Fetched.CorsSameOrigin ?? true);
                if (loaded is not null && link.Sheet is { } sheet)
                {
                    CssImportLoader.Attach(sheet, loaded.Imports);
                    MarkImportsRequested(sheet);
                }

                return loaded is not null;
            }
        }

        DocumentStyleSheets.SetLinkSheet(link, null, null, originClean: true);
        var rel = HtmlLinkElements.Rel(link);
        if (link.IsConnected && (rel & Relationships.Preload) != 0)
        {
            return CreatePreload(link, parserPreload);
        }

        if (!link.IsConnected || (rel & Relationships.ModulePreload) == 0
            || link.GetAttribute("href") is not { Length: > 0 } href || !MatchesMedia(link))
        {
            return null;
        }

        // HTML §4.6.8 modulepreload step 3: a destination that is not a module
        // preload destination fires error without a fetch.
        if (ModuleDestination(link.GetAttribute("as")) is not { } destination)
        {
            return new Request(link, Task.CompletedTask, static () => false, null);
        }

        if (link.OwnerDocument?.ResolveUrl(href) is not { } url)
        {
            return null;
        }

        var moduleFetch = parserPreload is { Module: { } preload } && parserPreload.ModuleDestination == destination
            && parserPreload.ModuleUrl == url.ToString() ? preload : FetchModule(link, url, destination, _fetchScript, _client, FetchToken);
        return new Request(link, moduleFetch, () =>
            moduleFetch.IsCompletedSuccessfully && moduleFetch.Result is { } fetched && _session.PreloadModule(url, fetched, destination), null);
    }

    private static RequestDestination? ModuleDestination(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return RequestDestination.Script;
        }
#if STARLING_BLOOD_ENGINE
        if (BloodNative.HtmlResourceType(value, 8) is { } mode)
        {
            return mode switch
            {
                1 => RequestDestination.Script,
                2 => RequestDestination.Json,
                3 => RequestDestination.Style,
                4 => RequestDestination.Text,
                _ => null,
            };
        }
#endif
        return AsciiCase.EqualsIgnoreCase(value, "json") ? RequestDestination.Json
            : AsciiCase.EqualsIgnoreCase(value, "style") ? RequestDestination.Style
            : AsciiCase.EqualsIgnoreCase(value, "text") ? RequestDestination.Text
            : System.Text.Ascii.IsValid(value) && NonModuleDestinations.Contains(value) ? null : RequestDestination.Script;
    }

    private static Task<ScriptSource?> FetchModule(Element link, StarlingUrl url, RequestDestination destination,
        ScriptFetcherDelegate fetch, FetchClient client, CancellationToken ct) =>
        fetch(url, SubresourceFetch.ModeOf(link) is CorsSettings.UseCredentials ? CorsSettings.UseCredentials : CorsSettings.Anonymous,
            SubresourceFetch.MetadataOf(link, destination) with { RenderBlocking = false, InitiatorType = "script" },
            SubresourceFetch.ClientFor(client, link).Csp,
            Js.Hosting.DocumentReferrers.ForElement(link), client.LocalFiles, ct);

    // HTML "link type preload" recognizes fewer as keywords than modulepreload.
    private enum Preload { None, Fetch, Font, Image, Script, Style, Track }

    private static Preload DestinationOf(Element link) =>
        MatchPreloadType(ParseDestination(link.GetAttribute("as").AsSpan()), link.GetAttribute("type"));

    private static Preload MatchPreloadType(Preload destination, string? type)
    {
        if (destination is Preload.None or Preload.Fetch || string.IsNullOrEmpty(type))
        {
            return destination;
        }

        if (MimeTypeRecord.Parse(type) is not { } mime || MatchType(mime) != destination
            || destination == Preload.Image && !ImageTypes.IsSupported(mime.Essence))
        {
            return Preload.None;
        }
        return destination;
    }

    private static Preload ParseDestination(ReadOnlySpan<char> name)
    {
#if STARLING_BLOOD_ENGINE
        if (BloodNative.HtmlResourceType(name, mode: 3) is { } kind)
        {
            return (Preload)kind;
        }
#endif
        return AsciiCase.EqualsIgnoreCase(name, "fetch") ? Preload.Fetch
            : AsciiCase.EqualsIgnoreCase(name, "font") ? Preload.Font
            : AsciiCase.EqualsIgnoreCase(name, "image") ? Preload.Image
            : AsciiCase.EqualsIgnoreCase(name, "script") ? Preload.Script
            : AsciiCase.EqualsIgnoreCase(name, "style") ? Preload.Style
            : AsciiCase.EqualsIgnoreCase(name, "track") ? Preload.Track
            : Preload.None;
    }

    private static Preload MatchType(MimeTypeRecord mime)
    {
#if STARLING_BLOOD_ENGINE
        if (BloodNative.HtmlResourceType(mime.Essence, mode: 4) is { } kind)
        {
            return (Preload)kind;
        }
#endif
        return mime.Essence switch
        {
            "font/woff" or "font/woff2" or "font/ttf" or "font/otf" => Preload.Font,
            "text/css" => Preload.Style,
            "text/vtt" => Preload.Track,
            _ when mime.Essence.StartsWith("image/", StringComparison.Ordinal) => Preload.Image,
            _ when MimeSniffing.IsJavaScript(mime) => Preload.Script,
            _ => Preload.None,
        };
    }

    private static StarlingUrl? PreloadUrl(Element link, Preload destination, double initialFontSize)
    {
        var href = link.GetAttribute("href");
        if (destination == Preload.Image && link.GetAttribute("imagesrcset") is { Length: > 0 } sources
            && link.OwnerDocument?.Fonts.Media is { } media)
        {
            href = Srcset.Select(sources, link.GetAttribute("imagesizes"), href, media.ViewportWidthPx,
                initialFontSize, media.Resolution, media).Url;
        }

        return href is { Length: > 0 } ? link.OwnerDocument?.ResolveUrl(href) : null;
    }

    private Request? CreatePreload(Element link, ParserPreload? parserPreload)
    {
        var destination = DestinationOf(link);
        if (destination == Preload.None || !MatchesMedia(link))
        {
            // A later matching type or media can start a previously skipped request.
            _deferredPreloads.Add(link, link);
            return null;
        }
        if (PreloadUrl(link, destination, _initialFontSize) is not { } url)
        {
            return null;
        }

        var fetch = parserPreload?.Resource ?? FetchPreloadAsync(_http, _client, url, destination, link, FetchToken);
        return new Request(link, fetch, () => fetch.IsCompletedSuccessfully && fetch.Result, null);
    }

    private static RequestDestination RequestDestinationOf(Preload preload) =>
        preload switch
        {
            Preload.Style => RequestDestination.Style,
            Preload.Script => RequestDestination.Script,
            Preload.Image => RequestDestination.Image,
            Preload.Font => RequestDestination.Font,
            Preload.Track => RequestDestination.Track,
            _ => RequestDestination.Empty,
        };

    private static Task<bool> FetchPreloadAsync(StarlingHttpClient http, FetchClient owner, StarlingUrl url,
        Preload preload, Element link, CancellationToken ct) =>
        FetchPreloadAsync(http, SubresourceFetch.ClientFor(owner, link), url, SubresourceFetch.ModeOf(link),
            SubresourceFetch.MetadataOf(link, RequestDestinationOf(preload)), ct);

    private static async Task<bool> FetchPreloadAsync(StarlingHttpClient http, FetchClient client, StarlingUrl url,
        CorsSettings cors, RequestMetadata metadata, CancellationToken ct)
    {
        var destination = metadata.Destination;
        var accept = GuardedFetch.ScriptAccept(destination);
        if (url.IsHttp || url.IsHttps)
        {
            var request = GuardedFetch.Request(url, client, accept,
                cors == CorsSettings.NoCors ? RequestMode.NoCors : RequestMode.Cors,
                cors == CorsSettings.Anonymous ? RequestCredentials.SameOrigin : RequestCredentials.Include,
                metadata, RequestCache.Default);
            var result = await http.PreloadAsync(request, ct).ConfigureAwait(false);
            return result.IsOk && (destination == RequestDestination.Empty || result.Value is >= 200 and < 300);
        }

        var fetched = await GuardedFetch.FetchSubresourceAsync(() => http, url, client, cors, accept,
            metadata, RequestCache.Default, ct).ConfigureAwait(false);
        return fetched.IsOk;
    }

    // Starts the imports of sheets that gained import rules since they loaded:
    // an inserted or changed <style>, or insertRule. Runs on the script thread.
    private void StartImports()
    {
        // A frame parser owns its inline imports. Its live links still need cancellation.
        if (_document is not { } document)
        {
            AbortDisconnectedLinks();
            return;
        }

        if (document.MutationVersion == _scannedVersion)
        {
            return;
        }

        _scannedVersion = document.MutationVersion;
        AbortDisconnectedLinks();
        // A shadow tree has its own styleSheets list, but its imports use
        // the same fetch client and delay the same window's load.
        var sheets = new List<CssomStyleSheet>();
        foreach (var node in document.ShadowIncludingDescendants())
        {
            if (node is Element { LocalName: "style" or "link" } owner && owner.Sheet is { } sheet)
            {
                if (owner.LocalName == "style")
                {
                    ObserveSheet(owner, sheet);
                }

                sheets.Add(sheet);
            }
        }

        var rules = CssImportLoader.ImportRules(sheets).ToList();
        CancelDetachedImports([.. sheets, .. rules.Select(static r => r.Sheet)]);
        foreach (var (sheet, rule) in rules)
        {
            if (rule.StyleSheet is not null || _requestedImports.TryGetValue(rule, out _) || Chain(sheet) is not { } chain)
            {
                continue;
            }

            _requestedImports.Add(rule, rule);
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(FetchToken);
            var load = new ImportLoad(sheet, _stylesheets.Imports.LoadRuleAsync(rule, chain, BlockingMedia(sheet.OwnerNode), cancel.Token), cancel);
            lock (_pending)
            {
                _imports.Add(load);
            }

            PageLoop.SignalWhenDone(_workQueued, load.Fetch);
        }
    }

    // CSSOM §6.1: a sheet whose owner left the document is no longer in
    // the document's sheets, so the imports it is loading are aborted.
    private void CancelDetachedImports(IReadOnlyCollection<CssomStyleSheet> live)
    {
        var liveSet = new HashSet<CssomStyleSheet>(live, ReferenceEqualityComparer.Instance);
        List<ImportLoad>? detached = null;
        lock (_pending)
        {
            for (var i = 0; i < _imports.Count;)
            {
                if (liveSet.Contains(_imports[i].Sheet))
                {
                    i++;
                }
                else
                {
                    (detached ??= []).Add(_imports[i]);
                    _imports.RemoveAt(i);
                }
            }
        }

        foreach (var import in detached ?? [])
        {
            import.Cancel.Cancel();
            import.Cancel.Dispose();
        }
    }

    // The URLs of the sheet and its ancestors, outermost first. An inline
    // sheet has the document base URL.
    private List<StarlingUrl>? Chain(CssomStyleSheet sheet)
    {
        var chain = new List<StarlingUrl>();
        for (CssomStyleSheet? current = sheet; current is not null; current = current.ParentStyleSheet)
        {
            if (current.Href is null)
            {
                if (_document is null)
                {
                    return null;
                }

                chain.Add(_document.BaseUrl);
            }
            else if (UrlParser.Parse(current.Href) is { IsOk: true } href)
            {
                chain.Add(href.Value);
            }
            else
            {
                return null;
            }
        }

        chain.Reverse();
        return chain;
    }

    private void MarkImportsRequested(CssomStyleSheet sheet)
    {
        foreach (var (_, rule) in CssImportLoader.ImportRules([sheet]))
        {
            _requestedImports.AddOrUpdate(rule, rule);
        }
    }

    private static void CompleteImport(ImportLoad import)
    {
        import.Cancel.Dispose();
        if (import.Fetch.IsCompletedSuccessfully)
        {
            CssImportLoader.Attach(import.Sheet, import.Fetch.Result);
        }
    }

    private void Complete(Request request)
    {
        request.Cancel?.Dispose();
        if (request.Link is null)
        {
            // A header can prepare a module without an event target.
            request.Complete();
            return;
        }
        lock (_pending)
        {
            if (!_current.TryGetValue(request.Link, out var current) || !ReferenceEquals(current, request))
            {
                return;
            }

            _current.Remove(request.Link);
        }

        _session.DispatchEvent(request.Link, new Event(request.Complete() ? "load" : "error"));
    }
}
