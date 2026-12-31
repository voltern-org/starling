using System.Collections.Frozen;
using System.Diagnostics;
using System.Text;
using Starling.Common.Diagnostics;
using Starling.Dom;
using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

/// <summary>
/// WHATWG HTML §13.2.6 tree construction. A faithful implementation of the
/// insertion-mode state machine: the document/head/body modes, the full table
/// mode family with foster parenting, select, template, frameset, the list of
/// active formatting elements with the adoption agency algorithm, and SVG/MathML
/// foreign content. Drives the html5lib tree-construction conformance corpus.
/// </summary>
public sealed partial class HtmlTreeBuilder
{
    internal const string HtmlNs = Element.HtmlNamespace;
    internal const string MathMlNs = "http://www.w3.org/1998/Math/MathML";
    internal const string SvgNs = "http://www.w3.org/2000/svg";
    internal const string XLinkNs = "http://www.w3.org/1999/xlink";
    internal const string XmlNs = "http://www.w3.org/XML/1998/namespace";
    internal const string XmlNsNs = "http://www.w3.org/2000/xmlns/";

    private readonly HtmlTokenizer _tokenizer;
    private readonly Document _document;
    private readonly StackOfOpenElements _openElements = new();
    private readonly ActiveFormattingElements _activeFormatting = new();
    private readonly CountingParseErrorSink? _errorCounter;
    private readonly bool _scriptingEnabled;

    // Coalesced character insertion. Characters accumulate here and flush to a
    // single Text node when a non-character token (or EOF) arrives, so a run of
    // character tokens becomes one DOM write rather than O(n²) string growth.
    private readonly StringBuilder _pending = new();
    private Node? _pendingParent;
    private Node? _pendingBefore;

    private Element? _headElement;
    private Element? _formElement;
    private InsertionMode _mode = InsertionMode.Initial;
    private InsertionMode _originalMode = InsertionMode.Initial;
    private readonly Stack<InsertionMode> _templateInsertionModes = new();
    private bool _framesetOk = true;
    private bool _fosterParenting;
    private bool _ignoreLf;
    private int _tokenCount;

    // InTableText buffering (§13.2.6.4.10). Collected separately from _pending
    // because the whole run is reclassified (whitespace vs not) on flush.
    private readonly StringBuilder _pendingTableText = new();
    private bool _pendingTableTextHasNonWhitespace;

    private readonly Element? _fragmentContext;

    // False for a fragment parser whose caller removes template elements
    // from the result, as the parser sanitizer configuration of HTML does.
    private bool _contentPatchingAllowed = true;

    // Dynamic markup insertion (HTML §8.4). Set for a parser that document.write
    // feeds: it reports each parsed script end tag and guards custom element
    // creation with the throw-on-dynamic-markup-insertion counter.
    private readonly DynamicMarkupInsertion? _dynamic;
    private Element? _scriptReady;

    // A parser resumed after a script the page parser already ran. Each
    // element that existed before the resume maps to the child that new
    // content goes in front of, so written nodes land where the parser would
    // have put them rather than after content it parsed later.
    private readonly Dictionary<Node, Node?>? _resumeAnchors;

    public HtmlTreeBuilder(HtmlTokenizer tokenizer,
        CountingParseErrorSink? errorCounter = null, bool scriptingEnabled = false)
        : this(tokenizer, new Document(), errorCounter, scriptingEnabled)
    {
    }

    private HtmlTreeBuilder(HtmlTokenizer tokenizer, Document document,
        CountingParseErrorSink? errorCounter, bool scriptingEnabled)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);
        _tokenizer = tokenizer;
        _document = document;
        _errorCounter = errorCounter;
        _scriptingEnabled = scriptingEnabled;
    }

    private HtmlTreeBuilder(HtmlTokenizer tokenizer, Element fragmentContext, Document fragmentDocument,
        CountingParseErrorSink? errorCounter, bool scriptingEnabled)
        : this(tokenizer, fragmentDocument, errorCounter, scriptingEnabled)
    {
        _fragmentContext = fragmentContext;
    }

    private HtmlTreeBuilder(HtmlTokenizer tokenizer, Document document, DynamicMarkupInsertion dynamic,
        Dictionary<Node, Node?>? resumeAnchors)
        : this(tokenizer, document, errorCounter: null, scriptingEnabled: true)
    {
        _dynamic = dynamic;
        _resumeAnchors = resumeAnchors;
    }

    /// <summary>A navigation or script-created parser in the initial insertion mode.</summary>
    internal static HtmlTreeBuilder ForDocument(Document document, HtmlTokenizer tokenizer,
        DynamicMarkupInsertion dynamic)
    {
        var builder = new HtmlTreeBuilder(tokenizer, document, dynamic, resumeAnchors: null);
        tokenizer.CdataAllowed = builder.AdjustedCurrentNodeIsForeign;
        return builder;
    }

    /// <summary>
    /// A parser positioned just after <paramref name="script"/>, as the page
    /// parser stood when it ran that script. The stack of open elements is the
    /// script's ancestors and the insertion mode is reset from it. The page
    /// parser has already consumed the rest of the source, so the formatting
    /// list starts empty and written markup cannot close or wrap content the
    /// page parser placed after the script.
    /// </summary>
    internal static HtmlTreeBuilder ResumeAfter(Element script, HtmlTokenizer tokenizer,
        DynamicMarkupInsertion dynamic)
    {
        var document = script.OwnerDocument ?? throw new InvalidOperationException("The script has no document.");
        var anchors = new Dictionary<Node, Node?>(ReferenceEqualityComparer.Instance);
        var ancestors = new List<Element>();
        Node child = script;
        for (var parent = script.ParentNode; parent is Element element; parent = element.ParentNode)
        {
            anchors[element] = child.NextSibling;
            ancestors.Add(element);
            child = element;
        }

        var builder = new HtmlTreeBuilder(tokenizer, document, dynamic, anchors);
        for (var i = ancestors.Count - 1; i >= 0; i--)
        {
            builder._openElements.Push(ancestors[i]);
        }

        builder._headElement = document.Head;
        builder._formElement = FindFormAncestor(script);
        builder._framesetOk = false;
        if (document.Body is { } body && !anchors.ContainsKey(body))
        {
            anchors[body] = body.FirstChild;
        }

        builder.ResetInsertionModeAppropriately();
        tokenizer.CdataAllowed = builder.AdjustedCurrentNodeIsForeign;
        return builder;
    }

    /// <summary>True once the parser has processed the end-of-file token.</summary>
    internal bool IsFinished { get; private set; }

    /// <summary>
    /// Processes tokens until the tokenizer needs more input, reaches the
    /// insertion point, or emits the end tag of an HTML <c>script</c>. Returns
    /// that script, which the caller prepares (HTML §13.2.6.4.8), or null.
    /// Pending text is flushed, so script sees every node parsed so far.
    /// </summary>
    internal Element? PumpUntilScript()
    {
        while (!IsFinished && _tokenizer.ReadToken() is { } token)
        {
            _tokenCount++;
            HandleToken(token);
            if (token is EndOfFileToken)
            {
                IsFinished = true;
                break;
            }

            if (_scriptReady is { } script)
            {
                _scriptReady = null;
                FlushText();
                return script;
            }
        }

        FlushText();
        return null;
    }

    public static Document Parse(string html, bool scriptingEnabled, bool allowDeclarativeShadowRoots) =>
        Parse(html, scriptingEnabled, new Document { AllowDeclarativeShadowRoots = allowDeclarativeShadowRoots });

    /// <summary>Parses an iframe srcdoc document, which allows declarative shadow roots.</summary>
    public static Document ParseIframeSrcdoc(string html, bool scriptingEnabled) =>
        Parse(html, scriptingEnabled, new Document { AllowDeclarativeShadowRoots = true, IsIframeSrcdocDocument = true });

    private static Document Parse(string html, bool scriptingEnabled, Document document)
    {
        ArgumentNullException.ThrowIfNull(html);
        var errorCounter = new CountingParseErrorSink();
        var tokenizer = new HtmlTokenizer(errorCounter);
        tokenizer.Feed(html);
        tokenizer.EndOfInput();
        var builder = new HtmlTreeBuilder(tokenizer, document, errorCounter, scriptingEnabled);
        tokenizer.CdataAllowed = builder.AdjustedCurrentNodeIsForeign;
        return builder.Run();
    }

    /// <summary>Tokenizer seam (§13.2.5.42): a <c>&lt;![CDATA[</c> is a real CDATA
    /// section only when the adjusted current node is a non-HTML element.</summary>
    private bool AdjustedCurrentNodeIsForeign()
        => AdjustedCurrentNode is { } acn && ParserNamespace(acn) != HtmlNs;

    /// <summary>
    /// HTML fragment parsing algorithm (§13.4). Parses <paramref name="markup"/>
    /// in the context of <paramref name="contextElement"/> and returns the
    /// resulting nodes as a detached <see cref="DocumentFragment"/>. When
    /// <paramref name="allowContentPatching"/> is false, a <c>template</c> with
    /// a <c>for</c> attribute patches nothing: the caller has a sanitizer that
    /// removes <c>template</c> elements from the result.
    /// </summary>
    public static DocumentFragment ParseFragment(string markup, Element contextElement,
        Document ownerDocument, bool scriptingEnabled, bool allowDeclarativeShadowRoots, bool allowContentPatching)
        => ParseFragment(markup, contextElement, ownerDocument, scriptingEnabled, allowDeclarativeShadowRoots,
            allowContentPatching, contextElement);

    internal static DocumentFragment ParseFragment(string markup, Element contextElement,
        Document ownerDocument, bool scriptingEnabled, bool allowDeclarativeShadowRoots, bool allowContentPatching, Node registryContext)
    {
        ArgumentNullException.ThrowIfNull(markup);
        ArgumentNullException.ThrowIfNull(contextElement);
        ArgumentNullException.ThrowIfNull(ownerDocument);

        var errorCounter = new CountingParseErrorSink();
        var tokenizer = new HtmlTokenizer(errorCounter);
        // §13.4 step 4: tokenizer state implied by the context element.
        if (contextElement.Namespace == HtmlNs)
        {
            tokenizer.SetState(InitialTokenizerStateFor(contextElement.LocalName, scriptingEnabled));
        }

        tokenizer.Feed(markup);
        tokenizer.EndOfInput();

        // §13.4: the fragment parser's own document carries its "allow declarative
        // shadow roots", and takes the mode of the context element's document.
        var fragmentDocument = new Document
        {
            AllowDeclarativeShadowRoots = allowDeclarativeShadowRoots,
            IsFragmentParserDocument = true,
            Mode = contextElement.OwnerDocument?.Mode ?? QuirksMode.NoQuirks,
        };
        var builder = new HtmlTreeBuilder(tokenizer, contextElement, fragmentDocument, errorCounter, scriptingEnabled)
        {
            _contentPatchingAllowed = allowContentPatching,
        };
        tokenizer.CdataAllowed = builder.AdjustedCurrentNodeIsForeign;
        return builder.RunFragment(ownerDocument, registryContext);
    }

    private DocumentFragment RunFragment(Document ownerDocument, Node registryContext)
    {
        using var _ = StarlingTelemetry.Span("html", "parse-fragment");

        // §13.4 steps 5-9: synthetic <html> root, push it, set up template mode
        // stack if the context is a template, then reset the insertion mode.
        var root = _document.CreateElement("html");
        root.RegistryMode = CustomElementRegistries.Inherited(registryContext);
        _document.AppendChild(root);
        _openElements.Push(root);
        if (_fragmentContext is { Namespace: HtmlNs, LocalName: "template" })
        {
            _templateInsertionModes.Push(InsertionMode.InTemplate);
        }

        _formElement = FindFormAncestor(_fragmentContext);
        ResetInsertionModeAppropriately();

        while (_tokenizer.ReadToken() is { } token)
        {
            _tokenCount++;
            HandleToken(token);
            if (token is EndOfFileToken)
            {
                break;
            }
        }
        FlushText();

        var fragment = ownerDocument.CreateDocumentFragment();
        var child = root.FirstChild;
        while (child is not null)
        {
            var next = child.NextSibling;
            fragment.AppendChild(child);
            child = next;
        }
        return fragment;
    }

    private static Element? FindFormAncestor(Element? context)
    {
        for (Node? n = context; n is not null; n = n.ParentNode)
        {
            if (n is Element { Namespace: HtmlNs, LocalName: "form" } form)
            {
                return form;
            }
        }

        return null;
    }

    private static TokenizerState InitialTokenizerStateFor(string contextLocalName, bool scriptingEnabled)
        => contextLocalName switch
        {
            "title" or "textarea" => TokenizerState.Rcdata,
            "style" or "xmp" or "iframe" or "noembed" or "noframes" => TokenizerState.Rawtext,
            "script" => TokenizerState.ScriptData,
            "noscript" when scriptingEnabled => TokenizerState.Rawtext,
            "plaintext" => TokenizerState.Plaintext,
            _ => TokenizerState.Data,
        };

    public Document Run()
    {
        using var _ = StarlingTelemetry.Span("html", "parse");
        try
        {
            while (_tokenizer.ReadToken() is { } token)
            {
                _tokenCount++;
                HandleToken(token);
                if (token is EndOfFileToken)
                {
                    break;
                }
            }
            FlushText();

            var errorCount = _errorCounter?.Count ?? 0;
            Activity.Current?.SetTag("html.tokens", _tokenCount);
            Activity.Current?.SetTag("html.parse_errors", errorCount);
            StarlingTelemetry.Counter("html.parses", 1);
            if (errorCount > 0)
            {
                StarlingTelemetry.Counter("html.parse_errors", errorCount);
            }

            return _document;
        }
        catch (Exception ex)
        {
            Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    // ------------------------------------------------------------ dispatcher

    private Element? AdjustedCurrentNode =>
        _fragmentContext is not null && _openElements.Count == 1
            ? _fragmentContext
            : _openElements.IsEmpty ? null : _openElements.Current;

    /// <summary>§13.2.4.4 "parsing template contents".</summary>
    private bool IsParsingTemplateContents =>
        _openElements.ContainsNamed("template") || _fragmentContext is { Namespace: HtmlNs, LocalName: "template" };

    private void HandleToken(HtmlToken token)
    {
        // "ignore the next token if it is a U+000A LINE FEED" — set after a
        // <pre>/<listing>/<textarea> start tag (§13.2.6.4.7).
        if (_ignoreLf)
        {
            _ignoreLf = false;
            if (token is CharacterToken { CodePoint: '\n' })
            {
                return;
            }
        }

        // §13.2.6 tree construction dispatcher. Decide between the current
        // insertion mode and the foreign-content rules.
        // acn is null exactly when the stack is empty (no adjusted current node);
        // the `is null` short-circuit also tells the compiler acn is non-null in
        // the operands below.
        var acn = AdjustedCurrentNode;
        var useHtml =
            acn is null ||
            ParserNamespace(acn) == HtmlNs ||
            (IsMathMlTextIntegrationPoint(acn) && token is StartTagToken stMi && stMi.Name is not "mglyph" and not "malignmark") ||
            (IsMathMlTextIntegrationPoint(acn) && token is CharacterToken) ||
            (acn.Namespace == MathMlNs && acn.LocalName == "annotation-xml" && token is StartTagToken { Name: "svg" }) ||
            (IsHtmlIntegrationPoint(acn) && token is StartTagToken) ||
            (IsHtmlIntegrationPoint(acn) && token is CharacterToken) ||
            token is EndOfFileToken;

        if (token is not CharacterToken)
        {
            FlushText();
        }

        if (useHtml)
        {
            ProcessUsingInsertionMode(token);
        }
        else
        {
            HandleForeignContent(token);
        }
    }

    private void ProcessUsingInsertionMode(HtmlToken token)
    {
        switch (_mode)
        {
            case InsertionMode.Initial: HandleInitial(token); break;
            case InsertionMode.BeforeHtml: HandleBeforeHtml(token); break;
            case InsertionMode.BeforeHead: HandleBeforeHead(token); break;
            case InsertionMode.InHead: HandleInHead(token); break;
            case InsertionMode.InHeadNoscript: HandleInHeadNoscript(token); break;
            case InsertionMode.AfterHead: HandleAfterHead(token); break;
            case InsertionMode.InBody: HandleInBody(token); break;
            case InsertionMode.Text: HandleText(token); break;
            case InsertionMode.InTable: HandleInTable(token); break;
            case InsertionMode.InTableText: HandleInTableText(token); break;
            case InsertionMode.InCaption: HandleInCaption(token); break;
            case InsertionMode.InColumnGroup: HandleInColumnGroup(token); break;
            case InsertionMode.InTableBody: HandleInTableBody(token); break;
            case InsertionMode.InRow: HandleInRow(token); break;
            case InsertionMode.InCell: HandleInCell(token); break;
            case InsertionMode.InTemplate: HandleInTemplate(token); break;
            case InsertionMode.AfterBody: HandleAfterBody(token); break;
            case InsertionMode.InFrameset: HandleInFrameset(token); break;
            case InsertionMode.AfterFrameset: HandleAfterFrameset(token); break;
            case InsertionMode.AfterAfterBody: HandleAfterAfterBody(token); break;
            case InsertionMode.AfterAfterFrameset: HandleAfterAfterFrameset(token); break;
        }
    }

    // ------------------------------------------------- element construction

    private Element CreateElementForToken(StartTagToken token, string @namespace)
    {
        Element element = @namespace == HtmlNs
            ? _document.CreateElement(token.Name)
            : _document.CreateElementNS(@namespace, token.Name);
        foreach (var attr in token.Attributes)
        {
            if (_adjusted?.Sanitizer is { } sanitizer
                && !sanitizer.AllowsAttribute(attr.Name, attributeNamespace: null, attr.Value, token.Name, @namespace))
            {
                continue;
            }

            if (attr.Name == "is" && element.IsValue is null)
            {
                element.SetIsValue(attr.Value);
            }

            element.SetAttribute(attr.Name, attr.Value);
        }

        if (@namespace == HtmlNs && element.HasAttribute("customelementregistry"))
        {
            element.RegistryMode = CustomElementRegistryMode.KeepNull;
        }

        if (@namespace == HtmlNs && token.Name is "style" or "link")
        {
            if (_fragmentContext is null)
            {
                HtmlLinkElements.MarkParserStyle(element, _document, token.Name == "style" && _dynamic?.WritesAfterParserStyle == true);
            }
            _dynamic?.NoteParserStyle(element);
        }

        // HTML §4.2.6: the style block of a parsed style element updates when
        // the parser pops the element, not when it inserts the empty element.
        if (@namespace == HtmlNs && token.Name == "style")
        {
            HtmlStyleElements.BeginParsing(element);
        }

        // A script of a parser whose fragment runs scripts is not connected at
        // its end tag. HTML "prepare the script element" then leaves it not
        // parser-inserted, with "force async" set: it runs when it is connected.
        if (@namespace == HtmlNs && token.Name == "script" && _adjusted is not { ScriptsRunWhenInserted: true })
        {
            HtmlElementMembers.ClearForceAsync(element);

            // A parser-inserted script runs when its end tag is parsed, never on
            // connection (HTML §4.12.1.1).
            if (_dynamic is not null || _adjusted is not null)
            {
                element.ScriptAlreadyStarted = true;
            }
        }

        return element;
    }

    /// <summary>§13.2.6.1 "appropriate place for inserting a node", including
    /// foster parenting and template-content redirection.</summary>
    private (Node parent, Node? before) AppropriatePlaceForInserting(Node? overrideTarget = null, bool forceFoster = false)
    {
        var target = overrideTarget ?? _openElements.Current;

        Node parent;
        Node? before = null;
        if ((_fosterParenting || forceFoster) && target is Element te && IsFosterParentTarget(te))
        {
            // Foster parenting: find the last <template>/<table> on the stack.
            Element? lastTemplate = null;
            int lastTemplateIdx = -1, lastTableIdx = -1;
            Element? lastTable = null;
            for (var i = _openElements.Count - 1; i >= 0; i--)
            {
                var e = _openElements[i];
                if (lastTemplate is null && e is HtmlTemplateElement) { lastTemplate = e; lastTemplateIdx = i; }
                if (lastTable is null && e.Namespace == HtmlNs && e.LocalName == "table") { lastTable = e; lastTableIdx = i; }
            }

            if (lastTemplate is not null && (lastTable is null || lastTemplateIdx > lastTableIdx))
            {
                parent = lastTemplate;
            }
            else if (lastTable is null)
            {
                parent = _openElements[0]; // fragment case: the html element.
            }
            else if (lastTable.ParentNode is not null)
            {
                parent = lastTable.ParentNode;
                before = lastTable;
            }
            else
            {
                parent = _openElements[lastTableIdx - 1];
            }
        }
        else
        {
            parent = target;
        }

        if (parent is HtmlTemplateElement tmpl)
        {
            if (tmpl.ContentPatch is { } patch)
            {
                // A script can move or remove the end marker. New nodes then
                // go to the end of the insertion target.
                var end = patch.EndMarker;
                return (patch.InsertionTarget, end is not null && ReferenceEquals(end.ParentNode, patch.InsertionTarget) ? end : null);
            }

            parent = tmpl.Content;
        }

        if (before is null && _resumeAnchors is not null
            && _resumeAnchors.TryGetValue(parent, out var anchor)
            && anchor is not null && ReferenceEquals(anchor.ParentNode, parent))
        {
            before = anchor;
        }

        return _adjusted is null ? (parent, before) : AdjustedInsertionLocation(parent, before);
    }

    private static bool IsFosterParentTarget(Element e)
        => e.Namespace == HtmlNs && e.LocalName is "table" or "tbody" or "tfoot" or "thead" or "tr";

    private Element InsertHtmlElement(StartTagToken token)
    {
        var element = CreateElementForToken(token, HtmlNs);
        InsertElementAtAppropriatePlace(element);
        _openElements.Push(element);
        return element;
    }

    private void InsertElementAtAppropriatePlace(Element element)
    {
        var (parent, before) = AppropriatePlaceForInserting();
        if (element.RegistryMode != CustomElementRegistryMode.KeepNull)
        {
            var source = parent is DocumentFragment and not ShadowRoot && _fragmentContext is not null ? _fragmentContext : parent;
            element.RegistryMode = CustomElementRegistries.Inherited(source);
        }

        if (_adjusted is not null)
        {
            InsertSanitizedElement(element, parent, before, alreadySanitized: false);
            return;
        }

        // A script can move a table directly under the document. Fostered
        // elements still go on the stack, but cannot become a second root.
        if (parent is Document { DocumentElement: not null })
        {
            return;
        }

        if (_dynamic is null || !MayRunCustomElementConstructor(element))
        {
            parent.InsertBefore(element, before);
            return;
        }

        // HTML §13.2.6.1 "create an element for the token": script that a
        // custom element constructor runs synchronously here must not insert
        // markup into this parser.
        _dynamic.ThrowOnDynamicMarkupInsertionCounter++;
        try
        {
            if (_document.CustomElementHost is { } host)
            {
                host.RunIsolated(() => parent.InsertBefore(element, before));
            }
            else
            {
                parent.InsertBefore(element, before);
            }
        }
        finally
        {
            _dynamic.ThrowOnDynamicMarkupInsertionCounter--;
        }
    }

    private static bool MayRunCustomElementConstructor(Element element)
        => element.LocalName.Contains('-') || element.HasAttribute("is");

    private void InsertCharacter(int codePoint)
    {
        if (PendingTextBuffer() is { } buffer)
        {
            CharacterToken.AppendCodePoint(buffer, codePoint);
        }
    }

    private StringBuilder? PendingTextBuffer()
    {
        var (parent, before) = AppropriatePlaceForInserting();
        // Never create a text node directly under the Document.
        if (parent is Document || IsDroppedLocation(parent, before))
        {
            return null;
        }

        if (_pending.Length > 0 && (!ReferenceEquals(_pendingParent, parent) || !ReferenceEquals(_pendingBefore, before)))
        {
            FlushText();
        }

        if (_pending.Length == 0) { _pendingParent = parent; _pendingBefore = before; }
        return _pending;
    }

    private void FlushText()
    {
        if (_pending.Length == 0 || _pendingParent is null)
        {
            return;
        }

        var parent = _pendingParent;
        var before = _pendingBefore;
        var data = _pending.ToString();
        _pending.Clear();
        _pendingParent = null;
        _pendingBefore = null;
        if (IsDroppedLocation(parent, before))
        {
            return;
        }

        var prevNode = before is null ? parent.LastChild : before.PreviousSibling;
        if (prevNode is Text t)
        {
            t.AppendData(data);
        }
        else
        {
            parent.InsertBefore(_document.CreateText(data), before);
        }
    }

    private void InsertComment(CommentToken token, Node? overrideParent = null)
    {
        if (_adjusted is not null)
        {
            InsertSanitizedComment(token, overrideParent);
            return;
        }

        if (overrideParent is not null)
        {
            overrideParent.AppendChild(_document.CreateComment(token.Data));
            return;
        }
        var (parent, before) = AppropriatePlaceForInserting();
        parent.InsertBefore(_document.CreateComment(token.Data), before);
    }

    /// <summary>§13.2.6.1 "insert a processing instruction". A non-null
    /// <paramref name="overrideParent"/> receives the node as its last child.</summary>
    private void InsertProcessingInstruction(ProcessingInstructionToken token, Node? overrideParent = null)
    {
        if (_adjusted is not null)
        {
            InsertSanitizedProcessingInstruction(token, overrideParent);
            return;
        }

        var instruction = _document.CreateProcessingInstruction(token.Target, token.Data);
        if (overrideParent is not null)
        {
            overrideParent.AppendChild(instruction);
            return;
        }

        var (parent, before) = AppropriatePlaceForInserting();
        parent.InsertBefore(instruction, before);
    }

    private static bool IsWhitespaceChar(int c)
        => c is '\t' or '\n' or '\f' or '\r' or ' ';

    // ------------------------------------------------------- shared algorithms

    private static readonly FrozenSet<string> ImpliedEndTagNames =
        new[] { "dd", "dt", "li", "optgroup", "option", "p", "rb", "rp", "rt", "rtc" }
            .ToFrozenSet(StringComparer.Ordinal);

    private void GenerateImpliedEndTags(string? except = null)
    {
        while (!_openElements.IsEmpty)
        {
            var cur = _openElements.Current;
            if (cur.Namespace != HtmlNs)
            {
                return;
            }

            var name = cur.LocalName;
            if (except is not null && name == except)
            {
                return;
            }

            if (ImpliedEndTagNames.Contains(name))
            {
                _openElements.Pop();
            }
            else
            {
                return;
            }
        }
    }

    private void GenerateImpliedEndTagsThoroughly()
    {
        while (!_openElements.IsEmpty)
        {
            var cur = _openElements.Current;
            if (cur.Namespace != HtmlNs)
            {
                return;
            }

            if (cur.LocalName is "caption" or "colgroup" or "dd" or "dt" or "li"
                or "optgroup" or "option" or "p" or "rb" or "rp" or "rt" or "rtc"
                or "tbody" or "td" or "tfoot" or "th" or "thead" or "tr")
            {
                _openElements.Pop();
            }
            else
            {
                return;
            }
        }
    }

    private void ClosePIfInButtonScope()
    {
        if (_openElements.HasInButtonScope("p"))
        {
            ClosePElement();
        }
    }

    private void ClosePElement()
    {
        GenerateImpliedEndTags(except: "p");
        _openElements.PopUntilNamed("p");
    }

    /// <summary>§13.2.6.3 "reset the insertion mode appropriately".</summary>
    private void ResetInsertionModeAppropriately()
    {
        for (var i = _openElements.Count - 1; i >= 0; i--)
        {
            var node = _openElements[i];
            var last = i == 0;
            if (last && _fragmentContext is not null)
            {
                node = _fragmentContext;
            }

            if (node.Namespace == HtmlNs)
            {
                switch (node.LocalName)
                {
                    case "td":
                    case "th":
                        if (!last) { _mode = InsertionMode.InCell; return; }
                        break;
                    case "tr":
                        _mode = InsertionMode.InRow;
                        return;
                    case "tbody":
                    case "thead":
                    case "tfoot":
                        _mode = InsertionMode.InTableBody;
                        return;
                    case "caption":
                        _mode = InsertionMode.InCaption;
                        return;
                    case "colgroup":
                        _mode = InsertionMode.InColumnGroup;
                        return;
                    case "table":
                        _mode = InsertionMode.InTable;
                        return;
                    case "template":
                        _mode = _templateInsertionModes.Count > 0 ? _templateInsertionModes.Peek() : InsertionMode.InBody;
                        return;
                    case "head":
                        if (!last) { _mode = InsertionMode.InHead; return; }
                        break;
                    case "body":
                        _mode = InsertionMode.InBody;
                        return;
                    case "frameset":
                        _mode = InsertionMode.InFrameset;
                        return;
                    case "html":
                        _mode = _headElement is null ? InsertionMode.BeforeHead : InsertionMode.AfterHead;
                        return;
                }
            }

            if (last)
            {
                _mode = InsertionMode.InBody;
                return;
            }
        }
    }

    /// <summary>§13.2.6.2 — quirks / limited-quirks / no-quirks from a DOCTYPE.</summary>
    private static QuirksMode DetermineQuirksMode(DoctypeToken d)
    {
        var name = d.Name ?? "";
        var pub = d.PublicId;
        var sys = d.SystemId;

        bool PubIs(string v) => pub is not null && pub.Equals(v, StringComparison.OrdinalIgnoreCase);
        bool PubStarts(string v) => pub is not null && pub.StartsWith(v, StringComparison.OrdinalIgnoreCase);

        if (d.ForceQuirks
            || !name.Equals("html", StringComparison.Ordinal)
            || PubIs("-//W3O//DTD W3 HTML Strict 3.0//EN//")
            || PubIs("-/W3C/DTD HTML 4.0 Transitional/EN")
            || PubIs("HTML")
            || (sys is not null && sys.Equals("http://www.ibm.com/data/dtd/v11/ibmxhtml1-transitional.dtd", StringComparison.OrdinalIgnoreCase))
            || PubStarts("+//Silmaril//dtd html Pro v0r11 19970101//")
            || PubStarts("-//AS//DTD HTML 3.0 asWedit + extensions//")
            || PubStarts("-//AdvaSoft Ltd//DTD HTML 3.0 asWedit + extensions//")
            || PubStarts("-//IETF//DTD HTML 2.0 Level 1//")
            || PubStarts("-//IETF//DTD HTML 2.0 Level 2//")
            || PubStarts("-//IETF//DTD HTML 2.0 Strict Level 1//")
            || PubStarts("-//IETF//DTD HTML 2.0 Strict Level 2//")
            || PubStarts("-//IETF//DTD HTML 2.0 Strict//")
            || PubStarts("-//IETF//DTD HTML 2.0//")
            || PubStarts("-//IETF//DTD HTML 2.1E//")
            || PubStarts("-//IETF//DTD HTML 3.0//")
            || PubStarts("-//IETF//DTD HTML 3.2 Final//")
            || PubStarts("-//IETF//DTD HTML 3.2//")
            || PubStarts("-//IETF//DTD HTML 3//")
            || PubStarts("-//IETF//DTD HTML Level 0//")
            || PubStarts("-//IETF//DTD HTML Level 1//")
            || PubStarts("-//IETF//DTD HTML Level 2//")
            || PubStarts("-//IETF//DTD HTML Level 3//")
            || PubStarts("-//IETF//DTD HTML Strict Level 0//")
            || PubStarts("-//IETF//DTD HTML Strict Level 1//")
            || PubStarts("-//IETF//DTD HTML Strict Level 2//")
            || PubStarts("-//IETF//DTD HTML Strict Level 3//")
            || PubStarts("-//IETF//DTD HTML Strict//")
            || PubStarts("-//IETF//DTD HTML//")
            || PubStarts("-//Metrius//DTD Metrius Presentational//")
            || PubStarts("-//Microsoft//DTD Internet Explorer 2.0 HTML Strict//")
            || PubStarts("-//Microsoft//DTD Internet Explorer 2.0 HTML//")
            || PubStarts("-//Microsoft//DTD Internet Explorer 2.0 Tables//")
            || PubStarts("-//Microsoft//DTD Internet Explorer 3.0 HTML Strict//")
            || PubStarts("-//Microsoft//DTD Internet Explorer 3.0 HTML//")
            || PubStarts("-//Microsoft//DTD Internet Explorer 3.0 Tables//")
            || PubStarts("-//Netscape Comm. Corp.//DTD HTML//")
            || PubStarts("-//Netscape Comm. Corp.//DTD Strict HTML//")
            || PubStarts("-//O'Reilly and Associates//DTD HTML 2.0//")
            || PubStarts("-//O'Reilly and Associates//DTD HTML Extended 1.0//")
            || PubStarts("-//O'Reilly and Associates//DTD HTML Extended Relaxed 1.0//")
            || PubStarts("-//SQ//DTD HTML 2.0 HoTMetaL + extensions//")
            || PubStarts("-//SoftQuad Software//DTD HoTMetaL PRO 6.0::19990601::extensions to HTML 4.0//")
            || PubStarts("-//SoftQuad//DTD HoTMetaL PRO 4.0::19971010::extensions to HTML 4.0//")
            || PubStarts("-//Spyglass//DTD HTML 2.0 Extended//")
            || PubStarts("-//Sun Microsystems Corp.//DTD HotJava HTML//")
            || PubStarts("-//Sun Microsystems Corp.//DTD HotJava Strict HTML//")
            || PubStarts("-//W3C//DTD HTML 3 1995-03-24//")
            || PubStarts("-//W3C//DTD HTML 3.2 Draft//")
            || PubStarts("-//W3C//DTD HTML 3.2 Final//")
            || PubStarts("-//W3C//DTD HTML 3.2//")
            || PubStarts("-//W3C//DTD HTML 3.2S Draft//")
            || PubStarts("-//W3C//DTD HTML 4.0 Frameset//")
            || PubStarts("-//W3C//DTD HTML 4.0 Transitional//")
            || PubStarts("-//W3C//DTD HTML Experimental 19960712//")
            || PubStarts("-//W3C//DTD HTML Experimental 970421//")
            || PubStarts("-//W3C//DTD W3 HTML//")
            || PubStarts("-//W3O//DTD W3 HTML 3.0//")
            || PubStarts("-//WebTechs//DTD Mozilla HTML 2.0//")
            || PubStarts("-//WebTechs//DTD Mozilla HTML//")
            || (sys is null && PubStarts("-//W3C//DTD HTML 4.01 Frameset//"))
            || (sys is null && PubStarts("-//W3C//DTD HTML 4.01 Transitional//")))
        {
            return QuirksMode.Quirks;
        }

        if (PubStarts("-//W3C//DTD XHTML 1.0 Frameset//")
            || PubStarts("-//W3C//DTD XHTML 1.0 Transitional//")
            || (sys is not null && PubStarts("-//W3C//DTD HTML 4.01 Frameset//"))
            || (sys is not null && PubStarts("-//W3C//DTD HTML 4.01 Transitional//")))
        {
            return QuirksMode.LimitedQuirks;
        }

        return QuirksMode.NoQuirks;
    }

    private void MergeAttributesInto(Element? target, StartTagToken start)
    {
        if (target is null)
        {
            return;
        }

        var sanitizer = _adjusted?.Sanitizer;
        foreach (var attr in start.Attributes)
        {
            if (!target.HasAttribute(attr.Name)
                && sanitizer?.AllowsAttribute(attr.Name, attributeNamespace: null, attr.Value, target.LocalName, target.Namespace) != false)
            {
                target.SetAttribute(attr.Name, attr.Value);
            }
        }
    }

    private static StartTagToken Synthetic(string name)
        => new(name, [], SelfClosing: false);
}
