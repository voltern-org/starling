using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Bytecode;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using StarlingUrl = global::Starling.Url.Url;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Net.Fetch;

namespace Starling.Bindings.Backend;

/// <summary>
/// HTML §4.12.1 "prepare the script element" and "execute the script element"
/// for scripts that page script inserts or points at a new <c>src</c>.
/// </summary>
/// <remarks>
/// Every member runs on the thread that holds the session. A script is
/// prepared when the session next pumps or waits, after the page script that
/// inserted it has set its other attributes. Preparing starts its fetch. The fetch finishes on another thread, and its finished
/// task is the queued task: the session's pump finds it there and runs the
/// script. No continuation of a fetch touches the realm or the document.
/// </remarks>
internal sealed class StarlingDynamicScriptRunner
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly ILogger _jsConsoleLog;
    private readonly JsRuntime _runtime;
    private readonly ScriptFetcherDelegate _fetch;
    private readonly Func<Net.Csp.CspList> _documentCsp;
    private readonly Func<Net.LocalFileGuard> _localFiles;
    private readonly Func<Element, ModuleEntry, PendingModuleScript?> _startModule;
    private readonly ModuleLoader _modules;
    private readonly CancellationToken _lifetime;

    // The script fetches a document stop cancels. Cancelled scopes are not disposed, because a fetch still
    // registering on its token would fail.
    private CancellationTokenSource _fetchScope;

    // HTML "list of scripts that will execute in order as soon as possible".
    private readonly Queue<PreparedScript> _inOrder = new();

    // HTML "set of scripts that will execute as soon as possible", in preparation order.
    private readonly List<PreparedScript> _asSoonAsPossible = [];

    // Started scripts not prepared yet, in the order they started.
    private readonly List<Started> _unprepared = [];

    // HTML "list of scripts that will execute when the document has finished
    // parsing", for the scripts that document.write inserted, each with the
    // page parser script that wrote it, or null for a script-created parser.
    private readonly List<(Element? Writer, PreparedScript Script)> _afterParsing = [];

    // A script-created parser has finished: the steps that follow its deferred scripts.
    private Action? _afterParsingDone;

    // HTML "list of scripts that will execute when the document has finished parsing" of each HTML stream that
    // still parses. A fragment parser has its own Document, so each stream has its own list.
    private readonly Dictionary<Html.HtmlFragmentStream, Queue<PreparedScript>> _streamDeferred = [];

    // The lists of the streams that finished parsing. None is empty. Their scripts run in order, each once ready.
    private readonly List<Queue<PreparedScript>> _finishedStreamDeferred = [];

    // The parsing-blocking scripts that parsers wait for, prepared once each.
    // A null entry is a script that does not run.
    private readonly Dictionary<Element, PreparedScript?> _parsingBlocking = [];

    // Each parser paused until its parsing-blocking script arrives, and the
    // step that resumes it. The page parser and every HTML stream can wait at
    // the same time.
    private readonly List<(PreparedScript Script, Action Resume)> _blockedParsers = [];

    // Module scripts whose document load waits for them, each with the step that continues the load.
    private readonly List<(PreparedScript.Module Script, Action Then)> _loadWaits = [];
    private readonly List<(Task Fetch, Action Then)> _fetchWaits = [];
    private readonly Action? _workQueued;

    public StarlingDynamicScriptRunner(
        ILoggerFactory loggerFactory, JsRuntime runtime,
        ScriptFetcherDelegate fetch,
        Func<Net.Csp.CspList> documentCsp,
        Func<Net.LocalFileGuard> localFiles,
        Func<Element, ModuleEntry, PendingModuleScript?> startModule,
        ModuleLoader modules,
        Action? workQueued,
        CancellationToken lifetime)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<StarlingDynamicScriptRunner>();
        _jsConsoleLog = _loggerFactory.CreateLogger("Starling.engine.js");
        _runtime = runtime;
        _fetch = fetch;
        _documentCsp = documentCsp;
        _localFiles = localFiles;
        _startModule = startModule;
        _modules = modules;
        _workQueued = workQueued;
        _lifetime = lifetime;
        _fetchScope = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    }

    /// <summary>HTML "abort a document": cancels the fetches of inserted scripts in flight. A cancelled script
    /// fires no event and never runs. Later inserted scripts fetch as before.</summary>
    public void CancelFetches()
    {
        var cancelled = _fetchScope;
        _fetchScope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        cancelled.Cancel();
    }

    /// <summary>True while a prepared script has not run yet, whether its
    /// fetch is still in flight or has finished. The scripts that the page
    /// parser's writes deferred wait for <see cref="RunWrittenDeferredAsync"/>
    /// instead and do not count.</summary>
    public bool HasPending =>
        _unprepared.Count > 0 || _inOrder.Count > 0 || _asSoonAsPossible.Count > 0 || _afterParsingDone is not null
        || _finishedStreamDeferred.Count > 0 || _blockedParsers.Count > 0 || _loadWaits.Count > 0 || _fetchWaits.Count > 0;

    /// <summary>Queue a script-inserted external classic script or module
    /// script that the session has marked started. Its async state, read when
    /// it is prepared, picks its queue.</summary>
    public void StartInserted(Element script) => _unprepared.Add(new Started.Inserted(script));

    /// <summary>Queue a parser-inserted script for the set of scripts that will
    /// execute as soon as possible.</summary>
    public void StartParserAsync(Element script) => _unprepared.Add(new Started.ParserAsync(script));

    /// <summary>Queue a parser-inserted script for the list of scripts that will
    /// execute when the document has finished parsing.</summary>
    public void StartParserDeferred(Element script, Element? writer) => _unprepared.Add(new Started.ParserDeferred(script, writer));

    /// <summary>HTML §13.2.7 "the end" for a script-created parser: run its
    /// deferred scripts in order, each once ready, then <paramref name="then"/>.
    /// With none, <paramref name="then"/> runs now.</summary>
    public void FinishScriptCreatedParsing(Action then)
    {
        PrepareStarted();
        if (_afterParsing.Exists(static entry => entry.Writer is null))
        {
            _afterParsingDone = then;
            return;
        }

        then();
    }

    /// <summary>Queue a script for the list of scripts that will execute when
    /// <paramref name="stream"/> has finished parsing.</summary>
    public void StartStreamDeferred(Html.HtmlFragmentStream stream, Element script) =>
        _unprepared.Add(new Started.StreamDeferred(script, stream));

    /// <summary>HTML §13.2.7 "the end" for the fragment parser of an HTML
    /// stream: queues a task, after which the deferred scripts of
    /// <paramref name="stream"/> run in order, each once ready. The promise
    /// that the stream's close returned so settles before they run.</summary>
    public void FinishStream(Html.HtmlFragmentStream stream)
    {
        PrepareStarted();
        if (_streamDeferred.Remove(stream, out var scripts))
        {
            PopoverBindings.QueueTask(_runtime.Realm, () =>
            {
                _finishedStreamDeferred.Add(scripts);
                _workQueued?.Invoke();
            });
        }
    }

    /// <summary>HTML §13.2.7 "abort a parser" for the fragment parser of an
    /// HTML stream: the deferred scripts of <paramref name="stream"/> never
    /// run, and neither does <paramref name="blocking"/>, the
    /// parsing-blocking script it waited for.</summary>
    public void AbandonStream(Html.HtmlFragmentStream stream, Element? blocking)
    {
        _unprepared.RemoveAll(started => started is Started.StreamDeferred deferred && ReferenceEquals(deferred.Stream, stream));
        _streamDeferred.Remove(stream);
        if (blocking is not null && _parsingBlocking.Remove(blocking, out var prepared) && prepared is not null)
        {
            _blockedParsers.RemoveAll(blocked => ReferenceEquals(blocked.Script, prepared));
        }
    }

    /// <summary>Run, in order and each once its fetch finishes, the deferred
    /// scripts that <paramref name="writer"/>'s writes inserted. The page
    /// parser's list reaches them at the writer's place.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled first.</exception>
    public async Task RunWrittenDeferredAsync(Element writer, CancellationToken ct)
    {
        PrepareStarted();
        while (_afterParsing.FindIndex(entry => ReferenceEquals(entry.Writer, writer)) is var index and >= 0)
        {
            var script = _afterParsing[index].Script;
            while (!script.IsReady)
            {
                await Task.WhenAny(script.Fetch, _modules.WhenFetchCompletes()).WaitAsync(ct).ConfigureAwait(false);
                RunModuleFetches();
            }

            ct.ThrowIfCancellationRequested();
            _afterParsing.RemoveAt(index);
            Execute(script);
        }
    }

    /// <summary>HTML §13.2.6.4.8 for a parser's pending parsing-blocking
    /// script: prepares and fetches it once, and returns true when it is ready
    /// to run. Otherwise <paramref name="resume"/> runs from
    /// <see cref="RunReady"/> once the fetch finishes.</summary>
    public bool ParsingBlockingReady(Element script, Action resume)
    {
        if (!_parsingBlocking.TryGetValue(script, out var prepared))
        {
            prepared = Prepare(script, ScriptSource.ClassicFallback(script));
            _parsingBlocking[script] = prepared;
        }

        if (prepared is null || prepared.IsReady)
        {
            return true;
        }

        if (!_blockedParsers.Exists(blocked => ReferenceEquals(blocked.Script, prepared)))
        {
            _blockedParsers.Add((prepared, resume));
        }

        return false;
    }

    /// <summary>Run the module script of <paramref name="pending"/> once its
    /// graph has loaded, then <paramref name="then"/>, from
    /// <see cref="RunReady"/>.</summary>
    public void RunModuleThen(Element script, PendingModuleScript pending, Action then) =>
        _loadWaits.Add((new PreparedScript.Module(script, pending), then));

    /// <summary>Run <paramref name="then"/> from <see cref="RunReady"/> once
    /// <paramref name="fetch"/> has completed.</summary>
    public void RunAfterFetch(Task fetch, Action then)
    {
        _fetchWaits.Add((fetch, then));
        SignalWhenDone(fetch);
    }

    /// <summary>True when <see cref="RunReady"/> would run or prepare a script now.</summary>
    public bool HasRunnable =>
        _unprepared.Count > 0 || HasReady || _modules.HasCompletedFetches || _blockedParsers.Exists(static blocked => blocked.Script.IsReady)
        || _loadWaits.Exists(static wait => wait.Script.IsReady) || _fetchWaits.Exists(static wait => wait.Fetch.IsCompleted);

    // The work a finished fetch makes ready runs in the next pump, which the host runs when told.
    private void SignalWhenDone(Task fetch)
    {
        if (_workQueued is { } workQueued)
        {
            fetch.ContinueWith(static (_, state) => ((Action)state!)(), workQueued, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>Run the module script of <paramref name="pending"/>, whose
    /// graph has loaded, and log an uncaught error.</summary>
    public void RunModuleNow(Element script, PendingModuleScript pending) =>
        RunModule(new PreparedScript.Module(script, pending));

    /// <summary>Run a parsing-blocking script that
    /// <see cref="ParsingBlockingReady"/> reported ready.</summary>
    /// <exception cref="InvalidOperationException">The script is not ready.</exception>
    public void RunBlocking(Element script)
    {
        if (!_parsingBlocking.Remove(script, out var prepared))
        {
            throw new InvalidOperationException("A parser ran a blocking script it had not reported ready.");
        }

        if (prepared is null)
        {
            return;
        }

        if (!prepared.IsReady)
        {
            throw new InvalidOperationException("A parser ran a blocking script before its fetch completed.");
        }

        Execute(prepared);
    }

    /// <summary>Run every prepared script whose turn has come: the ready head of
    /// the in-order list, repeatedly, and each ready script of the
    /// as-soon-as-possible set. A script that runs can prepare more, and those
    /// run here too once ready. Returns true when a script ran or fired an event.</summary>
    public bool RunReady()
    {
        PrepareStarted();
        var ran = RunModuleFetches();
        while (_blockedParsers.FindIndex(static blocked => blocked.Script.IsReady) is var blockedIndex and >= 0)
        {
            var resume = _blockedParsers[blockedIndex].Resume;
            _blockedParsers.RemoveAt(blockedIndex);
            resume();
            ran = true;
        }

        while (_loadWaits.FindIndex(static wait => wait.Script.IsReady) is var waitIndex and >= 0)
        {
            var (module, then) = _loadWaits[waitIndex];
            _loadWaits.RemoveAt(waitIndex);
            RunModule(module);
            then();
            ran = true;
        }

        while (_fetchWaits.FindIndex(static wait => wait.Fetch.IsCompleted) is var fetchIndex and >= 0)
        {
            var then = _fetchWaits[fetchIndex].Then;
            _fetchWaits.RemoveAt(fetchIndex);
            then();
            ran = true;
        }

        while (TakeReady() is { } next)
        {
            Execute(next);
            ran = true;
        }

        while (_finishedStreamDeferred.Find(static scripts => scripts.Peek().IsReady) is { } scripts)
        {
            var next = scripts.Dequeue();
            if (scripts.Count == 0)
            {
                _finishedStreamDeferred.Remove(scripts);
            }

            Execute(next);
            ran = true;
        }

        return RunScriptCreatedDeferred() || ran;
    }

    private bool RunScriptCreatedDeferred()
    {
        if (_afterParsingDone is not { } done)
        {
            return false;
        }

        var ran = false;
        while (_afterParsing.FindIndex(static entry => entry.Writer is null) is var index and >= 0)
        {
            var script = _afterParsing[index].Script;
            if (!script.IsReady)
            {
                return ran;
            }

            _afterParsing.RemoveAt(index);
            Execute(script);
            ran = true;
        }

        _afterParsingDone = null;
        done();
        return true;
    }

    /// <summary>Completes when the fetches in flight now have finished. Their
    /// scripts then wait for the next pump.</summary>
    public Task WhenFetchesSettle()
    {
        PrepareStarted();
        if (_modules.HasCompletedFetches)
        {
            return Task.CompletedTask;
        }

        List<Task>? fetches = null;
        foreach (var script in _inOrder)
        {
            AddInFlight(ref fetches, script);
        }

        foreach (var script in _asSoonAsPossible)
        {
            AddInFlight(ref fetches, script);
        }

        foreach (var (_, script) in _afterParsing)
        {
            AddInFlight(ref fetches, script);
        }

        foreach (var (script, _) in _blockedParsers)
        {
            AddInFlight(ref fetches, script);
        }

        foreach (var script in StreamDeferred)
        {
            AddInFlight(ref fetches, script);
        }

        foreach (var (fetch, _) in _fetchWaits)
        {
            if (!fetch.IsCompleted)
            {
                (fetches ??= []).Add(fetch);
            }
        }

        if (_modules.HasFetchesInFlight)
        {
            (fetches ??= []).Add(_modules.WhenFetchesSettle());
        }

        return fetches is null
            ? Task.CompletedTask
            : Task.WhenAll(fetches).ContinueWith(static _ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        static void AddInFlight(ref List<Task>? fetches, PreparedScript script)
        {
            // The loader's own fetches stand for a module script's readiness.
            if (script is not PreparedScript.Module && script.Fetch is { IsCompleted: false } fetch)
            {
                (fetches ??= []).Add(fetch);
            }
        }
    }

    /// <summary>True while a prepared script waits for the network, or a
    /// module fetch waits to be taken up.</summary>
    public bool HasFetchesInFlight =>
        _modules.HasFetchesInFlight || _modules.HasCompletedFetches
        || _inOrder.Any(static script => !script.IsReady) || _asSoonAsPossible.Exists(static script => !script.IsReady)
        || _afterParsing.Exists(static entry => !entry.Script.IsReady)
        || StreamDeferred.Any(static script => !script.IsReady)
        || _blockedParsers.Exists(static blocked => !blocked.Script.IsReady)
        || _loadWaits.Exists(static wait => !wait.Script.IsReady)
        || _fetchWaits.Exists(static wait => !wait.Fetch.IsCompleted);

    private bool HasReady =>
        (_inOrder.TryPeek(out var head) && head.IsReady) || _asSoonAsPossible.Exists(static script => script.IsReady)
        || _finishedStreamDeferred.Exists(static scripts => scripts.Peek().IsReady)
        || (_afterParsingDone is not null && _afterParsing.Find(static entry => entry.Writer is null) is not { Script.IsReady: false });

    // The deferred scripts of every HTML stream that have not run yet.
    private IEnumerable<PreparedScript> StreamDeferred =>
        _streamDeferred.Values.Concat(_finishedStreamDeferred).SelectMany(static scripts => scripts);

    private PreparedScript? TakeReady()
    {
        if (_inOrder.TryPeek(out var head) && head.IsReady)
        {
            return _inOrder.Dequeue();
        }

        for (var i = 0; i < _asSoonAsPossible.Count; i++)
        {
            var script = _asSoonAsPossible[i];
            if (script.IsReady)
            {
                _asSoonAsPossible.RemoveAt(i);
                return script;
            }
        }

        return null;
    }

    private void PrepareStarted()
    {
        if (_unprepared.Count == 0)
        {
            return;
        }

        foreach (var started in _unprepared)
        {
            if (Prepare(started.Script, started.FallbackEncoding) is not { } prepared)
            {
                continue;
            }

            switch (started)
            {
                // HTML "prepare the script element": a script-inserted script whose
                // "force async" flag and async attribute are both clear runs in order.
                case Started.Inserted when !started.Script.Async:
                    _inOrder.Enqueue(prepared);
                    break;
                case Started.Inserted or Started.ParserAsync:
                    _asSoonAsPossible.Add(prepared);
                    break;
                case Started.ParserDeferred deferred:
                    _afterParsing.Add((deferred.Writer, prepared));
                    break;
                case Started.StreamDeferred deferred:
                    if (!_streamDeferred.TryGetValue(deferred.Stream, out var scripts))
                    {
                        scripts = new Queue<PreparedScript>();
                        _streamDeferred.Add(deferred.Stream, scripts);
                    }

                    scripts.Enqueue(prepared);
                    break;
            }
        }

        _unprepared.Clear();
    }

    // The parts of "prepare the script element" that read the element: its
    // type, URL, CORS mode, nonce and policy. The fetch starts here.
    private PreparedScript? Prepare(Element script, string fallbackEncoding)
    {
        if (StarlingScriptSession.IsModuleType(script))
        {
            return PrepareModule(script);
        }

        if (!StarlingScriptSession.IsClassicJavascriptType(script))
        {
            return null;
        }

        var src = ScriptElementType.SourceAttribute(script);
        if (string.IsNullOrWhiteSpace(src))
        {
            return new PreparedScript.Failed(script);
        }

        var absolute = script.OwnerDocument?.ResolveUrl(src);
        if (absolute is null)
        {
            StarlingDynamicScriptRunnerLog.UnresolvableSrc(_log, src);
            return new PreparedScript.Failed(script);
        }

        var cors = CorsSettingsAttribute.Parse(script.GetAttribute("crossorigin"));
        var fetch = DecodeClassicAsync(StartFetch(absolute, cors, script), fallbackEncoding);
        SignalWhenDone(fetch);
        return new PreparedScript.Classic(script, absolute, fetch, CompileWhenFetched(fetch));

        static async Task<ScriptSource?> DecodeClassicAsync(Task<ScriptSource?> response, string fallback) =>
            (await response.ConfigureAwait(false))?.ForClassic(fallback);
    }

    // HTML "prepare the script element" for a module script: starts fetching
    // its graph, which is ready once nothing in it is left to fetch.
    private PreparedScript? PrepareModule(Element script)
    {
        var src = ScriptElementType.SourceAttribute(script);
        if (src is null)
        {
            var inline = script.ChildText;
            if (string.IsNullOrWhiteSpace(inline) || script.OwnerDocument is not { } document)
            {
                return null;
            }

            // HTML "prepare the script element": an inline script's base URL is
            // the document base URL when it is prepared.
            return _startModule(script, new ModuleEntry.Inline(document.BaseUrl, inline)) is { } inlineModule
                ? new PreparedScript.Module(script, inlineModule)
                : null;
        }

        var absolute = string.IsNullOrEmpty(src) ? null : script.OwnerDocument?.ResolveUrl(src);
        if (absolute is null)
        {
            StarlingDynamicScriptRunnerLog.UnresolvableSrc(_log, src);
            return new PreparedScript.Failed(script);
        }

        // HTML §4.12.1: a module script is fetched in cors mode even without crossorigin.
        var cors = CorsSettingsAttribute.Parse(script.GetAttribute("crossorigin")) is CorsSettings.UseCredentials
            ? CorsSettings.UseCredentials
            : CorsSettings.Anonymous;
        var fetch = StartFetch(absolute, cors, script);
        SignalWhenDone(fetch);
        var entry = new ModuleEntry.External(absolute, SourceText(fetch, _runtime.SourceCache, _lifetime));
        return _startModule(script, entry) is { } module ? new PreparedScript.Module(script, module) : null;

        static async Task<string?> SourceText(Task<ScriptSource?> fetch, ParsedSourceCache cache, CancellationToken lifetime)
        {
            var text = await fetch.ConfigureAwait(false) is { HasJavaScriptMimeType: true } source ? source.ModuleText : null;
            if (text is not null)
            {
                BackgroundCompile.ParseModule(cache, text, lifetime);
            }

            return text;
        }
    }

    // The networking task for module fetches that finished; true when one was taken up.
    private bool RunModuleFetches()
    {
        if (!_modules.HasCompletedFetches)
        {
            return false;
        }

        var ran = false;
        _runtime.WithActiveVm(() => ran = _modules.RunCompletedFetches());
        return ran;
    }

    private Task<ScriptSource?> StartFetch(StarlingUrl url, CorsSettings cors, Element script)
    {
        try
        {
            return _fetch(url, cors, Metadata(script), CspFor(script), DocumentReferrers.ForElement(script), _localFiles(), _fetchScope.Token);
        }
        catch (OperationCanceledException)
        {
            return Task.FromCanceled<ScriptSource?>(new CancellationToken(canceled: true));
        }
        catch (Exception ex)
        {
            return Task.FromException<ScriptSource?>(ex);
        }
    }

    // The compile starts on the fetch's thread as soon as the text arrives.
    private Task<PendingCompile<Chunk>?> CompileWhenFetched(Task<ScriptSource?> fetch)
    {
        var cache = _runtime.SourceCache;
        var lifetime = _lifetime;
        return fetch.ContinueWith(
            done => done.IsCompletedSuccessfully && done.Result is { } source
                ? BackgroundCompile.Script(cache, source.Text, DynamicScriptName, lifetime)
                : null,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // The chunk name of an inserted classic script, as in error stacks.
    private const string DynamicScriptName = "<script>";

    private void Execute(PreparedScript prepared)
    {
        switch (prepared)
        {
            case PreparedScript.Failed failed:
                FireEvent(failed.Script, "error");
                break;
            case PreparedScript.Classic classic:
                if (Fetched(classic) is { } source)
                {
                    RunClassic(classic.Script, classic.Url, source, classic.Compile);
                }

                break;
            case PreparedScript.Module module:
                RunModule(module);
                break;
        }
    }

    // The fetched source, or null after firing error. A fetch cancelled because
    // the window ended fires nothing.
    private ScriptSource? Fetched(PreparedScript.External script)
    {
        var fetch = script.Source;
        if (fetch.IsCanceled)
        {
            return null;
        }

        if (fetch.IsFaulted)
        {
            StarlingDynamicScriptRunnerLog.DynamicScriptFetchFailed(_log, fetch.Exception.GetBaseException(), script.Url);
        }
        else if (fetch.Result is { } source)
        {
            return source;
        }

        FireEvent(script.Script, "error");
        return null;
    }

    private void RunClassic(Element script, StarlingUrl url, ScriptSource source, Task<PendingCompile<Chunk>?> compile)
    {
        var label = url.ToString();
        var document = script.OwnerDocument;
        _runtime.WithActiveVm(() =>
        {
            var previousScript = document?.CurrentScript;
            try
            {
                if (document is not null)
                {
                    // HTML "execute the script element": null for a script in a shadow tree.
                    document.CurrentScript = script.IsInShadowTree ? null : script;
                }

                // The continuation that sets the compile runs with the fetch, so it has finished.
                var chunk = compile.Result is { } pending && ReferenceEquals(pending.Source, source.Text)
                    ? pending.Take()
                    : JsCompiler.Compile(_runtime.SourceCache.ParseScript(source.Text), DynamicScriptName);
                if (document is null)
                {
                    new JsVm(_runtime).Run(chunk);
                }
                else
                {
                    using var external = Html.DynamicMarkupInsertion.For(document).EnterExternalScript();
                    new JsVm(_runtime).Run(chunk);
                }
                StarlingTelemetry.Counter("engine.script.dynamic.ok", 1);
            }
            catch (JsThrow ex)
            {
                StarlingTelemetry.Counter("engine.script.dynamic.failed", 1);
                var canceled = source.MutedErrors ? ErrorReporting.FireMutedError(_runtime.Realm) : ErrorReporting.FireError(_runtime.Realm, ex.Value, ex);
                if (!canceled)
                {
                    StarlingDynamicScriptRunnerLog.UncaughtDynamicScriptError(
                        _jsConsoleLog, label, StarlingScriptSession.DescribeThrow(ex.Value));
                }
            }
            catch (Starling.Js.Parse.JsParseException ex)
            {
                StarlingTelemetry.Counter("engine.script.dynamic.failed", 1);
                var canceled = source.MutedErrors ? ErrorReporting.FireMutedError(_runtime.Realm) : ErrorReporting.FireParseError(_runtime.Realm, ex, label);
                if (!canceled)
                {
                    StarlingDynamicScriptRunnerLog.UncaughtDynamicScriptError(_jsConsoleLog, label, "SyntaxError: " + ex.Message);
                }
            }
            catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
            {
                StarlingTelemetry.Counter("engine.script.dynamic.failed", 1);
                StarlingDynamicScriptRunnerLog.DynamicScriptRunFailed(_jsConsoleLog, ex, label);
            }
            finally
            {
                if (document is not null)
                {
                    document.CurrentScript = previousScript;
                }
            }
        });

        // HTML §4.12.1.1: load follows the run even when the script threw.
        FireEvent(script, "load");
    }

    // HTML §4.12.1.1 for a script-inserted module script, which runs as soon
    // as its graph is ready. The session fires error when the graph cannot be
    // fetched and load after an external module runs.
    private void RunModule(PreparedScript.Module module)
    {
        try
        {
            module.Pending.Run();
        }
        catch (ScriptThrow ex)
        {
            StarlingTelemetry.Counter("engine.script.dynamic.failed", 1);
            StarlingDynamicScriptRunnerLog.UncaughtDynamicScriptError(_jsConsoleLog,
                ScriptElementType.SourceAttribute(module.Script) ?? "<inserted inline module>", ex.Message);
        }
    }

    private void FireEvent(Element script, string type)
    {
        _runtime.WithActiveVm(() =>
        {
            try
            {
                script.DispatchEvent(new Event(type));
            }
            catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
            {
                StarlingDynamicScriptRunnerLog.DynamicScriptEventHandlerThrew(_jsConsoleLog, ex, type);
            }
        });
    }

    // HTML "prepare the script element": a script-inserted element's request carries its nonce.
    private static Net.Csp.RequestMetadata Metadata(Element script) =>
        new(Net.Csp.RequestDestination.Script, ReflectedAttributes.GetNonce(script), Net.Csp.ParserMetadata.NotParserInserted)
        {
            IntegrityMetadata = script.GetAttribute("integrity"),
            RenderBlocking = HtmlLinkElements.BlocksRendering(script),
        };

    private Net.Csp.CspList CspFor(Element script) => DocumentCsp.ForElement(script) ?? _documentCsp();

    /// <summary>A started script, by the way it entered the runner.</summary>
    private abstract record Started(Element Script)
    {
        // Script can change charset before the next pump starts the fetch.
        public string FallbackEncoding { get; } = ScriptSource.ClassicFallback(Script);

        public sealed record Inserted(Element Script) : Started(Script);

        public sealed record ParserAsync(Element Script) : Started(Script);

        public sealed record ParserDeferred(Element Script, Element? Writer) : Started(Script);

        public sealed record StreamDeferred(Element Script, Html.HtmlFragmentStream Stream) : Started(Script);
    }

    /// <summary>A prepared script waiting for its turn to run.</summary>
    private abstract record PreparedScript(Element Script)
    {
        /// <summary>The fetch in flight or finished. A script with nothing to fetch has a completed one.</summary>
        public virtual Task Fetch => Task.CompletedTask;

        public bool IsReady => Fetch.IsCompleted;

        /// <summary>A script whose preparation failed. It fires error when its turn comes.</summary>
        public sealed record Failed(Element Script) : PreparedScript(Script);

        /// <summary>A module script, ready once its graph has loaded.</summary>
        public sealed record Module(Element Script, PendingModuleScript Pending) : PreparedScript(Script)
        {
            public override Task Fetch => Pending.Ready;
        }

        public abstract record External(Element Script, StarlingUrl Url, Task<ScriptSource?> Source) : PreparedScript(Script)
        {
            public override Task Fetch => Source;
        }

        /// <summary>An external classic script. <paramref name="Compile"/> completes with the
        /// compile of the fetched text, or null when the fetch failed.</summary>
        public sealed record Classic(Element Script, StarlingUrl Url, Task<ScriptSource?> Source, Task<PendingCompile<Chunk>?> Compile)
            : External(Script, Url, Source);
    }
}

internal static partial class StarlingDynamicScriptRunnerLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "could not resolve dynamic <script src='{Src}'>")]
    public static partial void UnresolvableSrc(ILogger logger, string src);

    [LoggerMessage(Level = LogLevel.Warning, Message = "dynamic script fetch failed: {Absolute}")]
    public static partial void DynamicScriptFetchFailed(ILogger logger, Exception ex, object absolute);

    [LoggerMessage(Level = LogLevel.Warning, Message = "uncaught dynamic script error ({Label}): {JsMessage}")]
    public static partial void UncaughtDynamicScriptError(ILogger logger, string label, string jsMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "dynamic script compile/run failure ({Label})")]
    public static partial void DynamicScriptRunFailed(ILogger logger, Exception ex, string label);

    [LoggerMessage(Level = LogLevel.Warning, Message = "dynamic script '{EventType}' handler threw")]
    public static partial void DynamicScriptEventHandlerThrew(ILogger logger, Exception ex, string eventType);
}
