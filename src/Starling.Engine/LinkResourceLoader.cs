// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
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
/// is processed when it becomes connected or its <c>href</c>, <c>rel</c> or
/// <c>disabled</c> changes. Parser links get their event the
/// same way; their fetch is often already cached.
/// </summary>
/// <remarks>
/// The DOM hooks only queue requests. The engine's pump completes them, so
/// sheets, modules and events change the document on the thread that runs
/// script. A link with both types is processed as a stylesheet.
/// </remarks>
internal sealed class LinkResourceLoader
{
    /// <summary>One fetch for one link. <see cref="Complete"/> runs on the
    /// script thread after <see cref="Fetch"/> finishes and returns true for
    /// <c>load</c>, false for <c>error</c>. <see cref="Cancel"/>, when set,
    /// aborts the fetch once the request is replaced or its link leaves the
    /// document.</summary>
    private sealed record Request(Element Link, Task Fetch, Func<bool> Complete, CancellationTokenSource? Cancel);

    /// <summary>The imports a sheet gained after it loaded, from an inserted
    /// <c>&lt;style&gt;</c>, new text or <c>insertRule</c>. <see cref="Cancel"/>
    /// aborts the fetches when the sheet leaves the document.</summary>
    private sealed record ImportLoad(CssomStyleSheet Sheet, Task<LoadedImports> Fetch, CancellationTokenSource Cancel);

    // Fetch destinations the `as` attribute maps to a state. A value outside
    // this set maps to no state, which modulepreload treats as "script".
    private static readonly FrozenSet<string> Destinations = FrozenSet.ToFrozenSet(
    [
        "audio", "audioworklet", "document", "embed", "fetch", "font", "frame", "iframe", "image", "json",
        "manifest", "object", "paintworklet", "report", "script", "serviceworker", "sharedworker", "style",
        "text", "track", "video", "webidentity", "worker", "xslt",
    ], StringComparer.OrdinalIgnoreCase);

    // The script-like module preload destinations. "json", "style" and "text"
    // are module preload destinations too, but the module map holds only
    // JavaScript modules, so those links fire error.
    private static readonly FrozenSet<string> ScriptLikeDestinations = FrozenSet.ToFrozenSet(
    [
        "script", "audioworklet", "paintworklet", "serviceworker", "sharedworker", "worker",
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
    // Guarded by _pending.
    private readonly List<ImportLoad> _imports = [];
    // The import rules already loaded or loading. Touched on the script thread only.
    private readonly ConditionalWeakTable<CssomImportRule, object> _requestedImports = new();
    // The sheet of each <style> element at the last scan, and the sheets
    // whose load or error event is still due. Touched on the script thread only.
    private readonly ConditionalWeakTable<Element, CssomStyleSheet> _styleSheets = new();
    private readonly List<(Element Style, CssomStyleSheet Sheet)> _styleEvents = [];
    private Document? _document;
    private long _scannedVersion = -1;
    private readonly Action? _workQueued;

    public LinkResourceLoader(
        StylesheetFetcher stylesheets, ScriptFetcherDelegate fetchScript, StarlingHttpClient http, FetchClient client, IScriptSession session,
        Action? workQueued, CancellationToken ct)
    {
        _workQueued = workQueued;
        _stylesheets = stylesheets;
        _fetchScript = fetchScript;
        _http = http;
        _client = client;
        _session = session;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _fetchScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    }

    // Start each parser preload in tree order so a following script consumes
    // the link's fetch. The realm alone updates its module map and fires events.
    internal static void StartParserPreload(Element link, ScriptFetcher scripts, CancellationToken ct)
    {
        var rel = HtmlLinkElements.Rel(link);
        if ((rel & Relationships.StyleSheet) != 0 || (rel & (Relationships.Preload | Relationships.ModulePreload)) == 0
            || link.GetAttribute("href") is not { Length: > 0 } href
            || link.OwnerDocument?.ResolveUrl(href) is not { } url)
        {
            return;
        }

        if ((rel & Relationships.Preload) != 0)
        {
            if (string.Equals(link.GetAttribute("as"), "script", StringComparison.OrdinalIgnoreCase))
            {
                (scripts.ParserPreloads ??= [])[link] = FetchScriptPreload(link, url, scripts.FetchSourceAsync, scripts.Client, ct);
            }
        }
        else if (ValidModuleDestination(link))
        {
            (scripts.ParserPreloads ??= [])[link] = FetchModule(link, url, scripts.FetchSourceAsync, scripts.Client, ct);
        }
    }

    private static Task<ScriptSource?> FetchScriptPreload(Element link, StarlingUrl url, ScriptFetcherDelegate fetch,
        FetchClient client, CancellationToken ct) =>
        fetch(url, SubresourceFetch.ModeOf(link), SubresourceFetch.MetadataOf(link, RequestDestination.Script),
            SubresourceFetch.ClientFor(client, link).Csp, Js.Hosting.DocumentReferrers.ForElement(link), client.LocalFiles, ct);

    /// <summary>Queues the links the parser inserted, so they fire their events.</summary>
    public void QueueParserLinks(Document document, Dictionary<Element, Task<ScriptSource?>>? preloads)
    {
        _document = document;
        foreach (var link in document.ElementsByTagName("link"))
        {
            Process(link, preloads?.GetValueOrDefault(link));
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
        if (element.LocalName == "link" && element.IsConnected && name is "href" or "rel" or "disabled")
        {
            Process(element);
        }
    }

    internal static bool IsBlockingSheet(Element element) =>
        HtmlLinkElements.BlocksRendering(element) && !element.HasAttribute("disabled")
        && (element.LocalName == "style" || HtmlLinkElements.HasRelationship(element, Relationships.StyleSheet) && !HtmlLinkElements.IsAlternateStyleSheet(element))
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

    /// <summary>Waits for every queued fetch, then completes them in request
    /// order. Returns false when nothing was queued. A cancelled wait drops the
    /// fetches it took from the queue without completing them.</summary>
    public async Task<bool> DrainAsync(CancellationToken ct)
    {
        StartImports();
        Request[] batch;
        ImportLoad[] imports;
        lock (_pending)
        {
            if (_pending.Count == 0 && _imports.Count == 0)
            {
                return FireStyleEvents();
            }

            batch = [.. _pending];
            _pending.Clear();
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

    /// <summary>True while a queued fetch has not completed. Each one delays the document's <c>load</c>.</summary>
    public bool HasPendingFetches
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count > 0 || _imports.Count > 0;
            }
        }
    }

    /// <summary>Completes the queued requests whose fetch has finished, without
    /// waiting. Returns true when one completed.</summary>
    public bool CompleteFinished()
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
                if (_pending[i].Fetch.IsCompleted)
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

        var fired = FireStyleEvents();
        return done is not null || imported is not null || fired;
    }

    // HTML §4.2.6 "update a style block": each new sheet of a <style> element
    // fires load once its imports settle, or error when one failed. An
    // ignored import, such as a cycle, is not a failure.
    private void ScanStyles(Document document)
    {
        foreach (var style in document.ElementsByTagName("style"))
        {
            if (style.Sheet is not { } sheet || (_styleSheets.TryGetValue(style, out var seen) && ReferenceEquals(seen, sheet)))
            {
                continue;
            }

            _styleSheets.AddOrUpdate(style, sheet);
            _styleEvents.Add((style, sheet));
        }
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
                if (!superseded)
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
            _session.DispatchEvent(style, new Event(CssImportLoader.HasFailedImport(sheet) ? "error" : "load"));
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

    private void Process(Element link, Task<ScriptSource?>? parserPreload = null)
    {
        Request? replaced;
        lock (_pending)
        {
            _current.Remove(link, out replaced);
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
                _current.Remove(request.Link);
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

    private Request? CreateRequest(Element link, Task<ScriptSource?>? parserPreload)
    {
        if (link.IsConnected && _stylesheets.TryGetSheetUrl(link) is { } sheetUrl)
        {
            // HTML §4.6.7.17: the link's load waits for its critical
            // subresources, the imported sheets. A failed import does not fail
            // the link, as CSSOM gives it no effect on the importing sheet.
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(FetchToken);
            var sheetFetch = _stylesheets.LoadLinkSheetAsync(sheetUrl, link, cancel.Token);
            return new Request(link, sheetFetch, () =>
            {
                var loaded = sheetFetch.IsCompletedSuccessfully ? sheetFetch.Result : null;
                DocumentStyleSheets.SetLinkSheet(link, loaded?.Fetched.Sheet, sheetUrl.ToString(), loaded?.Fetched.CorsSameOrigin ?? true);
                if (loaded is not null && link.Sheet is { } sheet)
                {
                    CssImportLoader.Attach(sheet, loaded.Imports);
                    MarkImportsRequested(sheet);
                }

                return loaded is not null;
            }, cancel);
        }

        DocumentStyleSheets.SetLinkSheet(link, null, null, originClean: true);
        var rel = HtmlLinkElements.Rel(link);
        if (link.IsConnected && (rel & Relationships.Preload) != 0)
        {
            return CreatePreload(link, parserPreload);
        }

        if (!link.IsConnected || (rel & Relationships.ModulePreload) == 0 || link.GetAttribute("href") is not { Length: > 0 } href)
        {
            return null;
        }

        // HTML §4.6.8 modulepreload step 3: a destination that is not a module
        // preload destination fires error without a fetch.
        if (!ValidModuleDestination(link))
        {
            return new Request(link, Task.CompletedTask, static () => false, null);
        }

        if (link.OwnerDocument?.ResolveUrl(href) is not { } url)
        {
            return null;
        }

        var moduleFetch = parserPreload ?? FetchModule(link, url, _fetchScript, _client, FetchToken);
        return new Request(link, moduleFetch, () =>
            moduleFetch.IsCompletedSuccessfully && moduleFetch.Result is { HasJavaScriptMimeType: true } fetched && _session.PreloadModule(url, fetched.ModuleText), null);
    }

    private static bool ValidModuleDestination(Element link) => link.GetAttribute("as") is not { } value
        || !Destinations.Contains(value) || ScriptLikeDestinations.Contains(value);

    private static Task<ScriptSource?> FetchModule(Element link, StarlingUrl url, ScriptFetcherDelegate fetch, FetchClient client, CancellationToken ct) =>
        fetch(url, SubresourceFetch.ModeOf(link) is CorsSettings.UseCredentials ? CorsSettings.UseCredentials : CorsSettings.Anonymous,
            SubresourceFetch.MetadataOf(link, RequestDestination.Script), SubresourceFetch.ClientFor(client, link).Csp,
            Js.Hosting.DocumentReferrers.ForElement(link), client.LocalFiles, ct);

    // HTML §4.6.7.15: a preload with a valid destination fetches its resource.
    // Style sheets and scripts land in the caches their fetchers keep.
    private Request? CreatePreload(Element link, Task<ScriptSource?>? parserPreload)
    {
        var asValue = link.GetAttribute("as");
        if (asValue is null || !Destinations.Contains(asValue)
            || link.GetAttribute("href") is not { Length: > 0 } href || link.OwnerDocument?.ResolveUrl(href) is not { } url)
        {
            return null;
        }

        var fetch = asValue.ToLowerInvariant() switch
        {
            "style" => Succeeded(_stylesheets.FetchSheetAsync(url, SubresourceFetch.ModeOf(link), link, FetchToken)),
            "script" => Succeeded(parserPreload ?? FetchScriptPreload(link, url, _fetchScript, _client, FetchToken)),
            var destination => FetchPreloadAsync(url, destination, SubresourceFetch.ModeOf(link), link),
        };
        return new Request(link, fetch, () => fetch.IsCompletedSuccessfully && fetch.Result, null);

        static async Task<bool> Succeeded<T>(Task<T?> fetch) where T : class =>
            await fetch.ConfigureAwait(false) is not null;
    }

    // [Fetch] the destination of a preload request is its "as" keyword.
    private static RequestDestination PreloadDestination(string destination) => destination.ToLowerInvariant() switch
    {
        "audio" => RequestDestination.Audio,
        "embed" => RequestDestination.Embed,
        "frame" => RequestDestination.Frame,
        "iframe" => RequestDestination.IFrame,
        "font" => RequestDestination.Font,
        "image" => RequestDestination.Image,
        "manifest" => RequestDestination.Manifest,
        "object" => RequestDestination.Object,
        "track" => RequestDestination.Track,
        "video" => RequestDestination.Video,
        "worker" => RequestDestination.Worker,
        "sharedworker" => RequestDestination.SharedWorker,
        _ => RequestDestination.Empty,
    };

    private async Task<bool> FetchPreloadAsync(StarlingUrl url, string destination, CorsSettings cors, Element link)
    {
        // HTML §2.5.4 "create a potential-CORS request": fonts and fetches are always CORS.
        if (cors == CorsSettings.NoCors
            && (destination.Equals("font", StringComparison.OrdinalIgnoreCase) || destination.Equals("fetch", StringComparison.OrdinalIgnoreCase)))
        {
            cors = CorsSettings.Anonymous;
        }

        var fetched = await GuardedFetch.FetchSubresourceAsync(() => _http, url, SubresourceFetch.ClientFor(_client, link), cors, "*/*",
            SubresourceFetch.MetadataOf(link, PreloadDestination(destination)), RequestCache.Default, FetchToken).ConfigureAwait(false);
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
        ScanStyles(document);
        var rules = CssImportLoader.ImportRules(document.StyleSheets).ToList();
        CancelDetachedImports([.. document.StyleSheets, .. rules.Select(static r => r.Sheet)]);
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
