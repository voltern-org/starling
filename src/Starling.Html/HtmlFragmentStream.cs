// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.Sanitization;
using Starling.Html.Tokenizer;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

/// <summary>What <see cref="HtmlFragmentStream"/> parses into, and what it reports.</summary>
public sealed class HtmlFragmentStreamInit
{
    /// <summary>The element or document fragment that receives the parsed nodes.</summary>
    public required Node Target { get; init; }

    /// <summary>The child of <see cref="Target"/> that the parsed nodes go in
    /// front of. Null appends them.</summary>
    public required Node? ReferenceChild { get; init; }

    /// <summary>HTML "parser context element" of <see cref="Target"/>.</summary>
    public required Element Context { get; init; }

    /// <summary>The configuration that the parser sanitizes with as it
    /// parses. Null means no sanitization.</summary>
    public required ParserSanitizer? Sanitizer { get; init; }

    /// <summary>True when the parser runs the connected scripts it parses.</summary>
    public required bool RunScripts { get; init; }

    /// <summary>Runs once, when <see cref="ReferenceChild"/> is no longer a
    /// child of <see cref="Target"/>. The parser is then aborted.</summary>
    public required Action ReferenceChildInvalid { get; init; }

    /// <summary>Runs once, when the parser has processed the end of its input.</summary>
    public required Action Finished { get; init; }
}

/// <summary>
/// The fragment parser of the HTML streaming methods (HTML §8.5.3 "stream
/// HTML"). It parses the markup it receives in chunks, and inserts the nodes
/// into its target as it parses them.
/// </summary>
public sealed class HtmlFragmentStream
{
    private readonly HtmlTokenizer _tokenizer = new();
    private readonly HtmlTreeBuilder _builder;
    private readonly HtmlFragmentStreamInit _init;
    private readonly Document? _scriptDocument;
    private Element? _blockingScript;
    private bool _running;
    private bool _referenceChildReported;
    private bool _finishReported;

    public HtmlFragmentStream(HtmlFragmentStreamInit init)
    {
        ArgumentNullException.ThrowIfNull(init);
        _init = init;
        _scriptDocument = init.RunScripts ? init.Context.OwnerDocument : null;
        _builder = HtmlTreeBuilder.ForFragment(_tokenizer, init.Context, new InsertionLocation(init.Target, init.ReferenceChild),
            allowDeclarativeShadowRoots: true,
            new HtmlTreeBuilder.AdjustedInsertion
            {
                Sanitizer = init.Sanitizer,
                ScriptsRunWhenInserted = false,
                InvalidReferenceChild = init.ReferenceChild is null ? null : ReportInvalidReferenceChild,
            });
    }

    /// <summary>True once the parser makes no more changes to the DOM.</summary>
    public bool IsAborted { get; private set; }

    /// <summary>Appends <paramref name="chunk"/> to the input and parses it.
    /// A parser that waits for a parsing-blocking script parses it later.</summary>
    public void Write(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        // The reference child can leave the target while no parsing happens.
        if (_init.ReferenceChild is { } reference && !ReferenceEquals(reference.ParentNode, _init.Target))
        {
            ReportInvalidReferenceChild(reference);
        }

        if (IsAborted)
        {
            return;
        }

        _tokenizer.Feed(chunk);
        Run();
    }

    /// <summary>Ends the input. <see cref="HtmlFragmentStreamInit.Finished"/>
    /// runs when the parser has processed it.</summary>
    public void Close()
    {
        if (IsAborted)
        {
            return;
        }

        _tokenizer.EndOfInput();
        Run();
    }

    /// <summary>HTML "abort a fragment parser".</summary>
    public void Abort()
    {
        if (IsAborted)
        {
            return;
        }

        IsAborted = true;
        var pending = _blockingScript;
        _blockingScript = null;
        _builder.AbortFragment();

        // A parser that reached the end of its input has handed its deferred scripts to a task.
        if (!_finishReported)
        {
            ScriptHost?.AbandonStreamedScripts(this, pending);
        }
    }

    private DynamicMarkupScriptHost? ScriptHost =>
        _scriptDocument is { } document ? DynamicMarkupInsertion.For(document).ScriptHost : null;

    // HTML "run a fragment parser". Script that the parser runs can write to
    // the stream or close it; the run in progress then takes the new input.
    private void Run()
    {
        if (_running || IsAborted)
        {
            return;
        }

        _running = true;
        try
        {
            while (!IsAborted)
            {
                if (_blockingScript is { } pending)
                {
                    if (ScriptHost is not { } host)
                    {
                        _blockingScript = null;
                        continue;
                    }

                    // The event loop resumes the parser when the fetch finishes.
                    if (!host.ParsingBlockingScriptReady(pending, Run))
                    {
                        return;
                    }

                    _blockingScript = null;
                    host.RunBlockingExternalScript(pending);
                    continue;
                }

                if (_builder.PumpFragment() is not { } script)
                {
                    break;
                }

                // HTML §13.2.6.4.8, the script end tag: a microtask checkpoint comes before the parser
                // prepares the script. A microtask can abort the parser, and the script then does not run.
                ScriptHost?.PerformMicrotaskCheckpoint();
                if (IsAborted)
                {
                    break;
                }

                Prepare(script);
            }
        }
        finally
        {
            _running = false;
        }

        if (_builder.IsFinished && !IsAborted && !_finishReported)
        {
            _finishReported = true;
            _init.Finished();
            ScriptHost?.RunStreamedDeferredScripts(this);
        }
    }

    // HTML §4.12.1.1 "prepare the script element" for a parser-inserted script.
    private void Prepare(Element script)
    {
        if (ScriptHost is not { } host)
        {
            return;
        }

        // A script that is empty, not connected or of an unknown type is no
        // longer parser-inserted: it can run later, as an async script.
        var kind = ScriptElementType.KindOf(script);
        if (!script.IsConnected || kind == ScriptElementKind.None
            || (ScriptElementType.SourceAttribute(script) is null && script.ChildText.Length == 0))
        {
            script.ScriptAlreadyStarted = false;
            if (!script.HasAttribute("async"))
            {
                HtmlElementMembers.SetForceAsync(script);
            }

            return;
        }

        if (!ReferenceEquals(script.OwnerDocument, _scriptDocument))
        {
            return;
        }

        // The parser marked an HTML script at its start tag. An SVG script that the parser processes is
        // marked here, so a later insertion does not run it again.
        script.ScriptAlreadyStarted = true;
        if (ScriptElementType.StopsAfterStart(script, kind))
        {
            return;
        }

        switch (kind)
        {
            case ScriptElementKind.ImportMap:
                host.PrepareImportMap(script);
                return;
            case ScriptElementKind.Module when script.HasAttribute("async"):
                host.QueueAsyncScript(script);
                return;
            case ScriptElementKind.Module:
                host.QueueStreamedDeferredScript(this, script);
                return;
        }

        if (ScriptElementType.SourceAttribute(script) is null)
        {
            host.RunInlineScript(script);
        }
        else if (script.HasAttribute("async"))
        {
            host.QueueAsyncScript(script);
        }
        else if (script.HasAttribute("defer"))
        {
            host.QueueStreamedDeferredScript(this, script);
        }
        else
        {
            _blockingScript = script;
        }
    }

    // HTML "stream HTML", the invalid reference child steps.
    private void ReportInvalidReferenceChild(Node child)
    {
        if (_referenceChildReported || !ReferenceEquals(child, _init.ReferenceChild) || ReferenceEquals(child.ParentNode, _init.Target))
        {
            return;
        }

        _referenceChildReported = true;
        Abort();
        _init.ReferenceChildInvalid();
    }
}
