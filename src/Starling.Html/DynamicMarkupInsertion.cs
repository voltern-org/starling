// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Html.Tokenizer;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

/// <summary>
/// The script host that runs the scripts a dynamic markup parser finds. A
/// document without one has no scripting: written scripts are inserted but
/// never run.
/// </summary>
public sealed class DynamicMarkupScriptHost
{
    /// <summary>Runs a parser-inserted classic inline script now. The host
    /// ignores scripts that are not classic JavaScript.</summary>
    public required Action<Element> RunInlineScript { get; init; }

    /// <summary>Runs a parser-blocking external script, then fires
    /// <c>load</c> or <c>error</c> at it. <see cref="ParsingBlockingScriptReady"/>
    /// has reported its fetch finished.</summary>
    public required Action<Element> RunBlockingExternalScript { get; init; }

    /// <summary>HTML §13.2.6.4.8: true when a parser's pending
    /// parsing-blocking script is ready to be parser-executed, fetching it
    /// first if needed. Otherwise false: the host calls the second argument
    /// from a task of the event loop once the script is ready, and the parser
    /// stays paused until then.</summary>
    public required Func<Element, Action, bool> ParsingBlockingScriptReady { get; init; }

    /// <summary>Adds a parser-inserted script to the set of scripts that will
    /// execute as soon as possible: an external classic script with
    /// <c>async</c>, or a module script with <c>async</c>.</summary>
    public required Action<Element> QueueAsyncScript { get; init; }

    /// <summary>Adds a parser-inserted script to the list of scripts that will
    /// execute when the document has finished parsing: an external classic
    /// script with <c>defer</c> and no <c>async</c>, or a module script without
    /// <c>async</c>. The second argument is the page parser script whose write
    /// inserted it, which fixes its place among the scripts the page parser
    /// found, or null for a script-created parser.</summary>
    public required Action<Element, Element?> QueueDeferredScript { get; init; }

    /// <summary>Adds a script to the list of scripts that will execute when
    /// the fragment parser of an HTML stream has finished parsing. Each
    /// stream has its own list.</summary>
    public required Action<HtmlFragmentStream, Element> QueueStreamedDeferredScript { get; init; }

    /// <summary>HTML §13.2.7 "the end" for the fragment parser of an HTML
    /// stream: queues a task that runs the scripts that
    /// <see cref="QueueStreamedDeferredScript"/> received for the stream, in
    /// order, each once it is ready.</summary>
    public required Action<HtmlFragmentStream> RunStreamedDeferredScripts { get; init; }

    /// <summary>HTML §13.2.7 "abort a parser" for the fragment parser of an
    /// HTML stream: the stream's deferred scripts never run, and neither does
    /// the pending parsing-blocking script in the second argument.</summary>
    public required Action<HtmlFragmentStream, Element?> AbandonStreamedScripts { get; init; }

    /// <summary>HTML "perform a microtask checkpoint", when the JavaScript
    /// execution context stack is empty. With script on the stack it does
    /// nothing.</summary>
    public required Action PerformMicrotaskCheckpoint { get; init; }

    /// <summary>Prepares a parser-inserted import map.</summary>
    public required Action<Element> PrepareImportMap { get; init; }

    /// <summary>HTML §8.4.1 step 4. Check the origin of the entry document.</summary>
    public Action? ValidateOpenOrigin { get; init; }

    /// <summary>HTML §8.4.1 step 8: stop a pending navigation before replacing the document.</summary>
    public Action? StopPendingNavigation { get; init; }

    /// <summary>Abandons the response whose parser open() replaces.</summary>
    public Action? DiscardNavigationInput { get; init; }

    /// <summary>HTML §8.4.1 steps 9 and 10: erases the event listeners and
    /// event handlers of each target, and of the document's global object.</summary>
    public required Action<IReadOnlyList<EventTarget>> EraseEventListenersAndHandlers { get; init; }

    /// <summary>HTML §8.4.1 step 13: when the document is fully active, runs
    /// the URL and history update steps with the entry document's URL.</summary>
    public required Action UpdateUrlAndHistory { get; init; }

    /// <summary>HTML §13.2.7 "the end" for a script-created parser: the host
    /// moves the readiness to interactive and complete and fires
    /// <c>DOMContentLoaded</c> and <c>load</c> as tasks.</summary>
    public required Action ScriptCreatedParserFinished { get; init; }
}

/// <summary>
/// HTML §8.4 dynamic markup insertion for one document: <c>document.open()</c>,
/// <c>write()</c>, <c>writeln()</c> and <c>close()</c>, with the
/// ignore-destructive-writes and throw-on-dynamic-markup-insertion counters.
/// </summary>
public sealed class DynamicMarkupInsertion
{
    /// <summary>The deepest nesting of parser-executed scripts. A write from a
    /// script deeper than this is ignored, so script that writes a script that
    /// writes itself ends instead of exhausting the stack.</summary>
    public const int MaxScriptNestingLevel = 32;

    private static readonly ConditionalWeakTable<Document, DynamicMarkupInsertion> States = new();

    private readonly Document _document;
    private ActiveParser? _parser;
    private List<Element>? _parserStyles;
    private Element? _pageParserScript;
    private Element? _pendingParsingBlockingScript;
    private int _scriptNestingLevel;
    private bool _runningSvgScript;
    private bool _activeParserWasAborted;

    // Nested calls to open(), write() and close(), made by script that one
    // of them runs: an event listener, or a custom element reaction of the
    // [CEReactions] scope each call holds. Past MaxScriptNestingLevel they do
    // nothing, so script that reopens or rewrites the document from its own
    // callbacks cannot exhaust the stack.
    private int _callDepth;

    private DynamicMarkupInsertion(Document document) => _document = document;

    /// <summary>After a blocking script or a handoff for paint, the host advances the parser one script at a time.</summary>
    public bool HostDrivesParser { get; private set; }

    /// <summary>At a script barrier, buffered markup can remain even after the response ended.</summary>
    public bool HasUnreadPageInput => _parser is { Kind: ParserKind.Navigation, Tokenizer.HasUnreadInput: true };

    /// <summary>Feeds decoded navigation input. After a blocking script, more input
    /// stays in the tokenizer until the host resumes the parser.</summary>
    public void FeedPageParser(ReadOnlySpan<char> text, bool final)
    {
        if (_activeParserWasAborted)
        {
            return;
        }

        if (HostDrivesParser)
        {
            if (_parser is { Kind: ParserKind.Navigation } parser)
            {
                parser.Tokenizer.Feed(text);
            }
            return;
        }

        if (_parser is null)
        {
            var tokenizer = new HtmlTokenizer();
            _parser = new ActiveParser(tokenizer, HtmlTreeBuilder.ForDocument(_document, tokenizer, this), ParserKind.Navigation);
            if (_document.ContentType == "text/plain")
            {
                // HTML §7.5.3. Consume a synthetic LF so the first real LF survives.
                tokenizer.Feed("<pre>\n");
                ReadPageScript(final: false);
                tokenizer.SetState(TokenizerState.Plaintext);
                _document.Mode = QuirksMode.NoQuirks;
            }
        }

        _parser.Tokenizer.Feed(text);
        while (ReadPageScript(final) is { } script)
        {
            if (ScriptElementType.KindOf(script) == ScriptElementKind.Classic
                && !ScriptElementType.StopsAfterStart(script, ScriptElementKind.Classic)
                && (ScriptElementType.SourceAttribute(script) is not null ? !script.HasAttribute("async") && !script.HasAttribute("defer") : script.FirstChild is not null))
            {
                HostDrivesParser = true;
                return;
            }
        }
    }

    /// <summary>HTML §7.5.11. A stopped parser cannot restart through open or write.</summary>
    public void AbortActiveParser()
    {
        if (_activeParserWasAborted || (_parser is null && _pageParserScript is null))
        {
            return;
        }

        _activeParserWasAborted = true;
        DiscardParser();
        _document.UpdateReadiness(DocumentReadyState.Interactive);
        _document.UpdateReadiness(DocumentReadyState.Complete);
    }

    private void DiscardParser()
    {
        _parser = null;
        _pendingParsingBlockingScript = null;
        _parserStyles = null;
    }

    /// <summary>Returns the next script, or null when input is exhausted or the parser was aborted.</summary>
    public Element? ContinuePageParser(bool final)
    {
        if (_parser is { Kind: ParserKind.Navigation })
        {
            HostDrivesParser = true;
        }

        return ReadPageScript(final);
    }

    // A style block written while a previous parser stylesheet is pending
    // joins that script barrier. TakeParserStyles ends the group.
    internal bool WritesAfterParserStyle => _callDepth > 0 && _parserStyles is { } styles
        && styles.Exists(static element => element.LocalName == "style"
            || HtmlLinkElements.HasRelationship(element, HtmlLinkElements.Relationships.StyleSheet) && !element.HasAttribute("disabled"));

    internal void NoteParserStyle(Element element)
    {
        // The initial resource pass already handles the tree before the first pause.
        if (HostDrivesParser && _parser is { Kind: ParserKind.Navigation })
        {
            (_parserStyles ??= []).Add(element);
        }
    }

    /// <summary>Returns the style and link elements parsed since the last script barrier.</summary>
    public IReadOnlyList<Element> TakeParserStyles()
    {
        var styles = _parserStyles;
        _parserStyles = null;
        return styles is null ? Array.Empty<Element>() : styles;
    }

    /// <summary>HTML §13.2.8: returns a detached fetch candidate for an adjacent
    /// script. Stops at other markup that could change the parsing or request context.</summary>
    public Element? NextSpeculativeScript()
    {
        if (_parser is not { Kind: ParserKind.Navigation } parser)
        {
            return null;
        }

        var scan = parser.Tokenizer.SpeculativeScanner();
        HtmlToken? token;
        do
        {
            token = scan.ReadToken();
        }
        while (token is CommentToken or CharacterToken { CodePoint: ' ' or '\t' or '\n' or '\f' });

        if (token is not StartTagToken { Name: "script" } start)
        {
            return null;
        }

        scan.SetState(TokenizerState.ScriptData);
        if (scan.ReadToken() is not EndTagToken { Name: "script" })
        {
            return null;
        }

        var script = _document.CreateElement("script");
        foreach (var attr in start.Attributes)
        {
            script.SetAttribute(attr.Name, attr.Value);
        }

        return script;
    }

    private Element? ReadPageScript(bool final)
    {
        if (_parser is not { Kind: ParserKind.Navigation } parser)
        {
            return null;
        }

        while (!parser.Builder.IsFinished)
        {
            var next = parser.Builder.PumpUntilScript();
            if (!ReferenceEquals(parser, _parser))
            {
                return null;
            }

            if (next is { } script)
            {
                // The parser suppressed connection-time preparation. The host
                // now applies the normal preparation steps at the end tag.
                script.ScriptAlreadyStarted = false;
                if (script.IsConnected)
                {
                    return script;
                }
            }
            else if (!final)
            {
                return null;
            }
            else if (!parser.Builder.IsFinished)
            {
                // EOF must not terminate a write at the last script in the input.
                parser.Tokenizer.EndOfInput();
            }
        }

        _parser = null;
        return null;
    }

    /// <summary>The state of <paramref name="document"/>, created on first use.</summary>
    public static DynamicMarkupInsertion For(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return States.GetValue(document, static d => new DynamicMarkupInsertion(d));
    }

    /// <summary>HTML "scripting is enabled" for <paramref name="document"/>: a
    /// window runs its scripts and its sandbox does not block them. A null
    /// document has no scripting.</summary>
    public static bool ScriptingEnabledFor(Document? document) =>
        document is not null && States.TryGetValue(document, out var state) && state.ScriptHost is not null
        && !document.ActiveSandboxingFlags.Has(SandboxingFlag.Scripts);

    /// <summary>Runs the document's written scripts, or null when the document
    /// has no scripting.</summary>
    public DynamicMarkupScriptHost? ScriptHost { get; set; }

    /// <summary>HTML §8.4: greater than zero while an external or module
    /// script runs. <c>write()</c> without an insertion point then does nothing
    /// instead of opening the document.</summary>
    public int IgnoreDestructiveWritesCounter { get; private set; }

    /// <summary>HTML §8.4: greater than zero while the parser creates an
    /// element whose custom element constructor can run, or removes the
    /// nodes that a content patch replaces.</summary>
    internal int ThrowOnDynamicMarkupInsertionCounter { get; set; }

    private bool InsertionPointDefined => _parser is { Tokenizer.HasInsertionPoint: true } || _pageParserScript is not null;

    /// <summary>
    /// The page parser runs <paramref name="script"/>, a parser-blocking
    /// script (HTML §13.2.6.4.8). Until the scope ends, the insertion point is
    /// just after the script. When the outermost scope ends, the written markup
    /// is parsed to its end, or until a script it inserted waits for its fetch:
    /// <see cref="IsPageParserBlocked"/> then holds until the host's event loop
    /// has run that script and the rest of the markup.
    /// </summary>
    public ParserScriptScope EnterPageParserScript(Element script, bool external)
    {
        ArgumentNullException.ThrowIfNull(script);
        var previous = _pageParserScript;
        _pageParserScript = script;
        if (_parser is { Kind: ParserKind.Navigation } parser)
        {
            parser.Tokenizer.SaveAndSetInsertionPointAtCursor();
        }

        _scriptNestingLevel++;
        if (external)
        {
            IgnoreDestructiveWritesCounter++;
        }

        return new ParserScriptScope(this, previous, external);
    }

    /// <summary>True while markup that a parser-blocking script wrote waits for
    /// the fetch of a script it inserted (HTML §13.2.6.4.8). The host's page
    /// parser runs no further script until this is false.</summary>
    public bool IsPageParserBlocked => _parser is { IsScriptCreated: false } && _pendingParsingBlockingScript is not null && _scriptNestingLevel == 0;

    /// <summary>HTML §4.12.1.1 "execute the script element": an external or
    /// module script runs inside this scope.</summary>
    public ExternalScriptScope EnterExternalScript()
    {
        IgnoreDestructiveWritesCounter++;
        return new ExternalScriptScope(this);
    }

    private void LeavePageParserScript(Element? previous, bool external)
    {
        if (external)
        {
            IgnoreDestructiveWritesCounter--;
        }

        _scriptNestingLevel--;
        _pageParserScript = previous;
        if (_scriptNestingLevel > 0 || _parser is not { IsScriptCreated: false } resumed)
        {
            return;
        }

        if (resumed.Kind == ParserKind.Resumed)
        {
            resumed.Tokenizer.ClearInsertionPoint();
        }

        PumpPageParser(resumed);
    }

    private void PumpPageParser(ActiveParser resumed)
    {
        Pump(resumed);
        if (ReferenceEquals(_parser, resumed) && _pendingParsingBlockingScript is null)
        {
            if (resumed.Kind == ParserKind.Navigation)
            {
                resumed.Tokenizer.RestoreInsertionPoint();
            }
            else
            {
                _parser = null;
            }
        }
    }

    /// <summary>HTML §8.4.3 "document write steps". <paramref name="text"/> is
    /// the joined argument list, with a line feed for <c>writeln()</c>.</summary>
    /// <exception cref="DomException">InvalidStateError for an XML document
    /// or while a custom element constructor runs from the parser.</exception>
    public void Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var action = ActionFor(MarkupMethod.Write);
        if (action == MarkupAction.Ignore || _callDepth >= MaxScriptNestingLevel)
        {
            return;
        }

        _callDepth++;
        try
        {
            using var reactions = new CustomElementReactionScope(_document);
            WriteCore(text, action);
        }
        finally
        {
            _callDepth--;
        }
    }

    private void WriteCore(string text, MarkupAction action)
    {
        if (action == MarkupAction.OpenFirst)
        {
            OpenCore();
            if (!InsertionPointDefined)
            {
                return;
            }
        }

        if (_scriptNestingLevel >= MaxScriptNestingLevel)
        {
            return;
        }

        var parser = _parser ??= ResumePageParser(_pageParserScript!);
        parser.Tokenizer.InsertAtInsertionPoint(text);
        if (_pendingParsingBlockingScript is null)
        {
            Pump(parser);
        }
    }

    /// <summary>HTML §8.4.1 "document open steps".</summary>
    /// <exception cref="DomException">InvalidStateError for an XML document
    /// or while a custom element constructor runs from the parser.</exception>
    public Document Open()
    {
        if (ActionFor(MarkupMethod.Open) == MarkupAction.Ignore || _callDepth >= MaxScriptNestingLevel)
        {
            return _document;
        }

        _callDepth++;
        try
        {
            using var reactions = new CustomElementReactionScope(_document);
            return OpenCore();
        }
        finally
        {
            _callDepth--;
        }
    }

    private Document OpenCore()
    {
        ScriptHost?.StopPendingNavigation?.Invoke();

        // Steps 9 and 10.
        var targets = new List<EventTarget> { _document };
        foreach (var node in _document.ShadowIncludingDescendants())
        {
            targets.Add(node);
        }

        if (ScriptHost is { } host)
        {
            host.EraseEventListenersAndHandlers(targets);
        }
        else
        {
            foreach (var target in targets)
            {
                target.RemoveAllEventListeners();
            }
        }

        // Replacing a parser through open does not complete the old load.
        if (_parser is { Kind: ParserKind.Navigation })
        {
            ScriptHost?.DiscardNavigationInput?.Invoke();
        }

        DiscardParser();

        // Step 12.
        _document.ReplaceChildren([]);

        // Step 13.
        ScriptHost?.UpdateUrlAndHistory();
        _document.IsInitialAboutBlank = false;

        // Step 16.
        _document.Mode = QuirksMode.NoQuirks;

        // Steps 17 and 18.
        var tokenizer = new HtmlTokenizer();
        tokenizer.SaveAndSetInsertionPointAtCursor();
        _parser = new ActiveParser(tokenizer, HtmlTreeBuilder.ForDocument(_document, tokenizer, this), ParserKind.ScriptCreated);

        // Step 19.
        _document.UpdateReadiness(DocumentReadyState.Loading);
        return _document;
    }

    /// <summary>HTML §8.4.2 <c>document.close()</c>.</summary>
    /// <exception cref="DomException">InvalidStateError for an XML document
    /// or while a custom element constructor runs from the parser.</exception>
    public void Close()
    {
        if (ActionFor(MarkupMethod.Close) == MarkupAction.Ignore || _callDepth >= MaxScriptNestingLevel)
        {
            return;
        }

        _callDepth++;
        try
        {
            using var reactions = new CustomElementReactionScope(_document);
            CloseCore();
        }
        finally
        {
            _callDepth--;
        }
    }

    private void CloseCore()
    {
        if (_parser is not { IsScriptCreated: true } parser)
        {
            return;
        }

        parser.Tokenizer.EndOfInput();
        if (_pendingParsingBlockingScript is not null)
        {
            return;
        }

        Pump(parser);
    }

    private enum MarkupMethod { Open, Write, Close }

    private enum MarkupAction { Proceed = 1, Ignore, OpenFirst, XmlError, ParserError }

    private MarkupAction ActionFor(MarkupMethod method)
    {
        var action = Decide(method);
        if ((method == MarkupMethod.Open && action is not (MarkupAction.XmlError or MarkupAction.ParserError))
            || action == MarkupAction.OpenFirst)
        {
            ScriptHost?.ValidateOpenOrigin?.Invoke();
        }

        return action switch
        {
            MarkupAction.XmlError => throw DomException.Create("InvalidStateError", "Dynamic markup insertion is not allowed in an XML document."),
            MarkupAction.ParserError => throw DomException.Create("InvalidStateError", "Dynamic markup insertion is not allowed while the parser creates a custom element or prepares a content patch."),
            _ => action,
        };
    }

    private MarkupAction Decide(MarkupMethod method)
    {
#if STARLING_BLOOD_ENGINE
        var flags = (!_document.IsHtml ? 1 : 0) | (ThrowOnDynamicMarkupInsertionCounter > 0 ? 2 : 0)
            | (_scriptNestingLevel > 0 ? 4 : 0) | (_document.UnloadCounter > 0 ? 8 : 0)
            | (_activeParserWasAborted ? 16 : 0) | (InsertionPointDefined ? 32 : 0)
            | (IgnoreDestructiveWritesCounter > 0 ? 64 : 0) | (_parser is { IsScriptCreated: true } ? 128 : 0);
        var action = Codecs.BloodNative.HtmlMarkupAction((int)method, flags);
        if (action is >= 1 and <= 5)
        {
            return (MarkupAction)action;
        }
#endif
        if (!_document.IsHtml)
        {
            return MarkupAction.XmlError;
        }
        if (ThrowOnDynamicMarkupInsertionCounter > 0)
        {
            return MarkupAction.ParserError;
        }
        if (method == MarkupMethod.Close)
        {
            return _parser is { IsScriptCreated: true } ? MarkupAction.Proceed : MarkupAction.Ignore;
        }
        if (_activeParserWasAborted)
        {
            return MarkupAction.Ignore;
        }
        if (method == MarkupMethod.Write && InsertionPointDefined)
        {
            return MarkupAction.Proceed;
        }
        if (_scriptNestingLevel > 0 || _document.UnloadCounter > 0)
        {
            return MarkupAction.Ignore;
        }
        if (method == MarkupMethod.Open)
        {
            return MarkupAction.Proceed;
        }
        return IgnoreDestructiveWritesCounter > 0 ? MarkupAction.Ignore : MarkupAction.OpenFirst;
    }

    private ActiveParser ResumePageParser(Element script)
    {
        var tokenizer = new HtmlTokenizer();
        tokenizer.SaveAndSetInsertionPointAtCursor();
        return new ActiveParser(tokenizer, HtmlTreeBuilder.ResumeAfter(script, tokenizer, this), ParserKind.Resumed);
    }

    // HTML §8.4.3 step 11 and the script end tag steps of §13.2.6.4.8: parse
    // until the insertion point, running each script the parser completes.
    private void Pump(ActiveParser parser)
    {
        // HTML §13.2.6.5. Writes from an SVG script insert the characters
        // now, but tokenization waits for the script to finish.
        if (_runningSvgScript || _pageParserScript is Starling.Dom.Svg.SvgScriptElement)
        {
            return;
        }
        while (ReferenceEquals(_parser, parser))
        {
            if (_pendingParsingBlockingScript is { } pending)
            {
                if (_scriptNestingLevel > 0)
                {
                    return;
                }

                // The parser leaves the event loop running while the script is
                // on the network, and the event loop resumes it.
                if (ScriptHost is { } blockingHost
                    && !blockingHost.ParsingBlockingScriptReady(pending, parser.IsScriptCreated ? () => Pump(parser) : () => PumpPageParser(parser)))
                {
                    return;
                }

                _pendingParsingBlockingScript = null;
                RunParserScript(parser, pending, external: true);
                continue;
            }

            var script = parser.Builder.PumpUntilScript();
            if (script is null)
            {
                if (parser.Builder.IsFinished)
                {
                    FinishScriptCreatedParser(parser);
                }

                return;
            }

            if (!ReferenceEquals(parser, _parser) || !script.IsConnected || ScriptHost is not { } host)
            {
                continue;
            }

            Prepare(parser, host, script);
        }
    }

    // HTML §4.12.1.1 "prepare the script element" for a parser-inserted script.
    private void Prepare(ActiveParser parser, DynamicMarkupScriptHost host, Element script)
    {
        var kind = ScriptElementType.KindOf(script);
        if (kind == ScriptElementKind.None || ScriptElementType.StopsAfterStart(script, kind))
        {
            return;
        }

        var external = ScriptElementType.SourceAttribute(script) is not null;
        switch (kind)
        {
            case ScriptElementKind.ImportMap:
                host.PrepareImportMap(script);
                return;
            case ScriptElementKind.Module when script.HasAttribute("async"):
                host.QueueAsyncScript(script);
                return;
            case ScriptElementKind.Module:
                host.QueueDeferredScript(script, _pageParserScript);
                return;
        }

        if (!external)
        {
            RunParserScript(parser, script, external: false);
        }
        else if (script.HasAttribute("async"))
        {
            host.QueueAsyncScript(script);
        }
        else if (script.HasAttribute("defer"))
        {
            host.QueueDeferredScript(script, _pageParserScript);
        }
        else
        {
            _pendingParsingBlockingScript = script;
        }
    }

    private void RunParserScript(ActiveParser parser, Element script, bool external)
    {
        if (ScriptHost is not { } host)
        {
            return;
        }

        parser.Tokenizer.SaveAndSetInsertionPointAtCursor();
        var previousSvg = _runningSvgScript;
        _runningSvgScript = script is Starling.Dom.Svg.SvgScriptElement;
        _scriptNestingLevel++;
        if (external)
        {
            IgnoreDestructiveWritesCounter++;
        }

        try
        {
            if (external)
            {
                host.RunBlockingExternalScript(script);
            }
            else
            {
                host.RunInlineScript(script);
            }
        }
        finally
        {
            _runningSvgScript = previousSvg;
            if (external)
            {
                IgnoreDestructiveWritesCounter--;
            }

            _scriptNestingLevel--;
            if (ReferenceEquals(_parser, parser))
            {
                parser.Tokenizer.RestoreInsertionPoint();
            }
        }
    }

    private void FinishScriptCreatedParser(ActiveParser parser)
    {
        if (!parser.IsScriptCreated || !ReferenceEquals(_parser, parser))
        {
            return;
        }

        _parser = null;
        if (ScriptHost is { } host)
        {
            host.ScriptCreatedParserFinished();
            return;
        }

        _document.UpdateReadiness(DocumentReadyState.Interactive);
        _document.UpdateReadiness(DocumentReadyState.Complete);
    }

    private enum ParserKind { Navigation, ScriptCreated, Resumed }

    private sealed record ActiveParser(HtmlTokenizer Tokenizer, HtmlTreeBuilder Builder, ParserKind Kind)
    {
        internal bool IsScriptCreated => Kind == ParserKind.ScriptCreated;
    }

    /// <summary>The run of one parser-blocking script by the page parser.</summary>
    public readonly struct ParserScriptScope : IDisposable
    {
        private readonly DynamicMarkupInsertion _owner;
        private readonly Element? _previous;
        private readonly bool _external;

        internal ParserScriptScope(DynamicMarkupInsertion owner, Element? previous, bool external)
        {
            _owner = owner;
            _previous = previous;
            _external = external;
        }

        public void Dispose() => _owner.LeavePageParserScript(_previous, _external);
    }

    /// <summary>The run of one external or module script.</summary>
    public readonly struct ExternalScriptScope : IDisposable
    {
        private readonly DynamicMarkupInsertion _owner;

        internal ExternalScriptScope(DynamicMarkupInsertion owner) => _owner = owner;

        public void Dispose() => _owner.IgnoreDestructiveWritesCounter--;
    }
}
