// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.Sanitization;
using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

/// <summary>HTML §13.2.6.1 "insertion location": a target parent and the
/// child that new nodes go in front of. A null child appends.</summary>
internal readonly record struct InsertionLocation(Node Parent, Node? Before);

public sealed partial class HtmlTreeBuilder
{
    // Set for a parser that inserts at adjusted insertion locations: the
    // fragment parser of the HTML insertion and streaming methods (HTML §8.5.2
    // and §8.5.3), which inserts into its target as it parses, and a document
    // parser that sanitizes.
    private readonly AdjustedInsertion? _adjusted;

    /// <summary>The state of a parser that inserts at adjusted insertion
    /// locations (HTML §13.2.6.1).</summary>
    internal sealed class AdjustedInsertion
    {
        /// <summary>HTML "parser sanitizer configuration".</summary>
        public required ParserSanitizer? Sanitizer { get; init; }

        public ShadowRoot? RegistryShadow { get; init; }

        /// <summary>True when a script of this parser runs when script inserts
        /// its fragment. False when the caller of <see cref="PumpFragment"/>
        /// decides: the element counts as already started.</summary>
        public required bool ScriptsRunWhenInserted { get; init; }

        /// <summary>HTML "invalid reference child steps". Receives a reference
        /// child that is no longer a child of its target parent.</summary>
        public required Action<Node>? InvalidReferenceChild { get; init; }

        /// <summary>HTML "insertion target redirection map".</summary>
        public Dictionary<Node, InsertionLocation> Redirects { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>HTML "fragment parser abort requested": the parser makes no
        /// more changes to the DOM.</summary>
        public bool Aborted { get; set; }
    }

    private HtmlTreeBuilder(HtmlTokenizer tokenizer, Element fragmentContext, Document fragmentDocument, AdjustedInsertion fragment)
        : this(tokenizer, fragmentContext, fragmentDocument, errorCounter: null,
            scriptingEnabled: DynamicMarkupInsertion.ScriptingEnabledFor(fragmentContext.OwnerDocument))
    {
        _adjusted = fragment;
    }

    private HtmlTreeBuilder(HtmlTokenizer tokenizer, Document document, AdjustedInsertion adjusted)
        : this(tokenizer, document, errorCounter: null, scriptingEnabled: false)
    {
        _adjusted = adjusted;
    }

    /// <summary>
    /// HTML §8.5 "parse HTML from a string" with a parser sanitizer
    /// configuration, for <c>Document.parseHTML()</c> and
    /// <c>Document.parseHTMLUnsafe()</c>: a new document that allows
    /// declarative shadow roots and has scripting disabled.
    /// </summary>
    /// <param name="html">The markup to parse.</param>
    /// <param name="sanitizer">The configuration that the parser sanitizes with as it parses.</param>
    public static Document ParseSanitized(string html, ParserSanitizer sanitizer)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(sanitizer);

        var tokenizer = new HtmlTokenizer();
        tokenizer.Feed(html);
        tokenizer.EndOfInput();
        var builder = new HtmlTreeBuilder(tokenizer, new Document { AllowDeclarativeShadowRoots = true },
            new AdjustedInsertion { Sanitizer = sanitizer, ScriptsRunWhenInserted = false, InvalidReferenceChild = null });
        tokenizer.CdataAllowed = builder.AdjustedCurrentNodeIsForeign;
        return builder.Run();
    }

    /// <summary>HTML §13.4 "initialize an HTML fragment parser": a parser in
    /// the context of <paramref name="context"/> that inserts the nodes of its
    /// root at <paramref name="location"/>.</summary>
    internal static HtmlTreeBuilder ForFragment(HtmlTokenizer tokenizer, Element context, InsertionLocation location,
        bool allowDeclarativeShadowRoots, AdjustedInsertion fragment)
    {
        if (context.Namespace == HtmlNs)
        {
            tokenizer.SetState(InitialTokenizerStateFor(context.LocalName, DynamicMarkupInsertion.ScriptingEnabledFor(context.OwnerDocument)));
        }

        var document = new Document
        {
            AllowDeclarativeShadowRoots = allowDeclarativeShadowRoots,
            IsFragmentParserDocument = true,
            Mode = context.OwnerDocument?.Mode ?? QuirksMode.NoQuirks,
        };
        var builder = new HtmlTreeBuilder(tokenizer, context, document, fragment);
        tokenizer.CdataAllowed = builder.AdjustedCurrentNodeIsForeign;

        var root = document.CreateElement("html");
        root.RegistryMode = CustomElementRegistries.ForParser(
            (Node?)fragment.RegistryShadow ?? location.Parent as ShadowRoot ?? (Node)context);
        document.AppendChild(root);
        builder._openElements.Push(root);
        fragment.Redirects[root] = location;
        if (context is { Namespace: HtmlNs, LocalName: "template" })
        {
            builder._templateInsertionModes.Push(InsertionMode.InTemplate);
        }

        builder._formElement = FindFormAncestor(context);
        builder.ResetInsertionModeAppropriately();
        return builder;
    }

    /// <summary>
    /// HTML §13.4 fragment parsing algorithm for the HTML insertion methods
    /// (HTML §8.5.2) and for a legacy method that sanitizes. Parses
    /// <paramref name="markup"/> in the context of
    /// <paramref name="contextElement"/> into a new fragment of
    /// <paramref name="ownerDocument"/>.
    /// </summary>
    /// <param name="markup">The markup to parse.</param>
    /// <param name="contextElement">The parser context element.</param>
    /// <param name="ownerDocument">The node document of the returned fragment.</param>
    /// <param name="sanitizer">The configuration that the parser sanitizes
    /// with as it parses. Null means no sanitization.</param>
    /// <param name="runScripts">True when the scripts of the fragment run
    /// when script inserts them into a document.</param>
    /// <param name="allowDeclarativeShadowRoots">False for a legacy method,
    /// where a declarative shadow root stays a template.</param>
    public static DocumentFragment ParseFragmentForInsertion(string markup, Element contextElement,
        Document ownerDocument, ParserSanitizer? sanitizer, bool runScripts, bool allowDeclarativeShadowRoots)
        => ParseFragmentForInsertion(markup, contextElement, ownerDocument, sanitizer, runScripts,
            allowDeclarativeShadowRoots, registryShadow: null);

    /// <summary>Uses the target shadow root's registry when its host
    /// supplies the parser context.</summary>
    public static DocumentFragment ParseFragmentForInsertion(string markup, Element contextElement,
        Document ownerDocument, ParserSanitizer? sanitizer, bool runScripts, bool allowDeclarativeShadowRoots, ShadowRoot? registryShadow)
    {
        ArgumentNullException.ThrowIfNull(markup);
        ArgumentNullException.ThrowIfNull(contextElement);
        ArgumentNullException.ThrowIfNull(ownerDocument);

        var tokenizer = new HtmlTokenizer();
        var result = ownerDocument.CreateDocumentFragment();
        var builder = ForFragment(tokenizer, contextElement, new InsertionLocation(result, null), allowDeclarativeShadowRoots,
            new AdjustedInsertion
            {
                Sanitizer = sanitizer,
                ScriptsRunWhenInserted = runScripts,
                InvalidReferenceChild = null,
                RegistryShadow = registryShadow,
            });
        tokenizer.Feed(markup);
        tokenizer.EndOfInput();
        while (builder.PumpFragment() is not null)
        {
        }

        CustomElementRegistries.QueueFragmentUpgrades(result);
        return result;
    }

    /// <summary>HTML "run a fragment parser": processes tokens until the
    /// tokenizer needs more input, the parser is aborted, or the parser
    /// reaches the end tag of an HTML or SVG <c>script</c>. Returns that
    /// script, or null. Pending text is flushed.</summary>
    internal Element? PumpFragment()
    {
        var fragment = _adjusted ?? throw new InvalidOperationException("Not a fragment parser.");
        while (!IsFinished && !fragment.Aborted && _tokenizer.ReadToken() is { } token)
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

    /// <summary>HTML "abort a fragment parser": no script of the stack of open
    /// elements runs, and the parser inserts nothing more.</summary>
    internal void AbortFragment()
    {
        if (_adjusted is not { } fragment)
        {
            return;
        }

        fragment.Aborted = true;
        // Abort can interrupt an insertion. Keep the stack intact until
        // that call returns, but run the pop steps now, innermost first.
        for (var i = _openElements.Count - 1; i >= 0; i--)
        {
            if (_openElements[i] is { Namespace: HtmlNs, LocalName: "script" } script)
            {
                script.ScriptAlreadyStarted = true;
            }
            else
            {
                FinishStyle(_openElements[i]);
            }
        }
    }

    // HTML "adjusted insertion location".
    private (Node parent, Node? before) AdjustedInsertionLocation(Node parent, Node? before)
    {
        if (before is not null || !_adjusted!.Redirects.TryGetValue(parent, out var redirected))
        {
            return (parent, before);
        }

        if (redirected.Before is { } reference && !ReferenceEquals(reference.ParentNode, redirected.Parent))
        {
            _adjusted.InvalidReferenceChild?.Invoke(reference);
        }

        return (redirected.Parent, redirected.Before);
    }

    // True when a node for this location is not inserted: the parser is
    // aborted, or the reference child left its parent.
    private bool IsDroppedLocation(Node parent, Node? before) =>
        _adjusted is { Aborted: true } || (before is not null && !ReferenceEquals(before.ParentNode, parent));

    private static bool CanInsertParserElement(Element element, Node parent) =>
        element.ParentNode is null && parent is not Document { DocumentElement: not null }
        && !parent.IsHostIncludingInclusiveDescendantOf(element);

    private SanitizerAction SanitizerActionFor(Element element) =>
        _adjusted?.Sanitizer?.ActionFor(element.LocalName, element.Namespace) ?? SanitizerAction.Keep;

    // HTML "insert an element at the adjusted insertion location". An element
    // that the sanitizer removes stays out of the tree and keeps its children.
    // The children of a replaced element go where the element would have gone.
    private void InsertSanitizedElement(Element element, Node parent, Node? before, bool alreadySanitized)
    {
        if (!CanInsertParserElement(element, parent))
        {
            return;
        }

        if (!alreadySanitized)
        {
            switch (SanitizerActionFor(element))
            {
                case SanitizerAction.ReplaceWithChildren:
                    _adjusted!.Redirects[element] = new InsertionLocation(parent, before);
                    return;
                case SanitizerAction.Remove:
                    return;
            }
        }

        if (IsDroppedLocation(parent, before))
        {
            return;
        }

        // The reactions of an insertion into a connected target run before
        // the next script of the markup.
        using var reactions = new CustomElementReactionScope(parent);
        parent.InsertBefore(element, before);
    }

    // HTML §13.2.6.4.4 "in head", a template start tag, from the creation of
    // the element. The template insertion mode is already pushed.
    private void InsertTemplateAtAdjustedLocation(StartTagToken start)
    {
        var host = _openElements.Current;
        var hostIsRoot = ReferenceEquals(host, _openElements[0]);
        var (parent, before) = AppropriatePlaceForInserting();
        var template = (HtmlTemplateElement)CreateElementForToken(start, HtmlNs, parent, before);
        if (template.CustomElementState is CustomElementState.Custom or CustomElementState.Failed)
        {
            (parent, before) = AppropriatePlaceForInserting();
        }

        _openElements.Push(template);

        // A template that the sanitizer does not keep only goes on the stack,
        // and its contents are dropped with it.
        if (_adjusted is { Aborted: true } || SanitizerActionFor(template) != SanitizerAction.Keep)
        {
            return;
        }

        // The sanitizer has filtered the attributes, so the element decides.
        if (ShadowRootModeOf(template.GetAttribute("shadowrootmode")) is { } mode)
        {
            // A shadow root on a replaced host, which is never inserted, would be lost.
            if (_document.AllowDeclarativeShadowRoots && !hostIsRoot && _adjusted?.Redirects.ContainsKey(host) != true
                && TryAttachDeclarativeShadowRoot(host, mode, template) is { } shadow)
            {
                template.UseAsTemplateContents(shadow);
                return;
            }
        }
        else if (template.HasAttribute("for"))
        {
            if (before is not null && !ReferenceEquals(before.ParentNode, parent))
            {
                return;
            }

            if (PrepareContentPatching(ContentPatchScope(parent), template))
            {
                SwitchTemplateMode(ParserNamespace(template) == HtmlNs ? InsertionMode.InTemplate : InsertionMode.InBody);
                return;
            }
        }

        if (_adjusted is null)
        {
            InsertParserElement(template, parent, before);
        }
        else
        {
            InsertSanitizedElement(template, parent, before, alreadySanitized: true);
        }
    }

    // Null when the host has a shadow root or cannot have one.
    private static ShadowRoot? TryAttachDeclarativeShadowRoot(Element host, ShadowRootMode mode, HtmlTemplateElement template)
    {
        if (host.ShadowRoot is not null)
        {
            return null;
        }

        try
        {
            return host.AttachDeclarativeShadow(new ShadowRootInit
            {
                Mode = mode,
                DelegatesFocus = template.HasAttribute("shadowrootdelegatesfocus"),
                SlotAssignment = SlotAssignmentOf(template.GetAttribute("shadowrootslotassignment")),
                Clonable = template.HasAttribute("shadowrootclonable"),
                Serializable = template.HasAttribute("shadowrootserializable"),
                RegistryMode = template.HasAttribute("shadowrootcustomelementregistry")
                    ? CustomElementRegistryMode.KeepNull : CustomElementRegistryMode.Global,
            });
        }
        catch (DomException)
        {
            return null;
        }
    }

    // Adoption agency, after the inner loop: lastNode goes to the common ancestor.
    private void PlaceLastNodeOfAdoptionAgency(Element? lastNode, Node parent, Node? before, List<Element>? pendingRedirects)
    {
        if (pendingRedirects is not null)
        {
            foreach (var replaced in pendingRedirects)
            {
                _adjusted!.Redirects[replaced] = new InsertionLocation(parent, before);
            }
        }

        if (lastNode is null || IsDroppedLocation(parent, before))
        {
            return;
        }

        // Removal runs the DOM steps for ranges, observers and custom elements.
        // A callback may move the reference child or reattach the block.
        lastNode.ParentNode?.RemoveChild(lastNode);
        if (CanInsertParserElement(lastNode, parent) && !IsDroppedLocation(parent, before))
        {
            parent.InsertBefore(lastNode, before);
        }
    }

    // Adoption agency: the new formatting element takes furthestBlock's
    // children and goes where a child of furthestBlock goes.
    private void PlaceNewElementOfAdoptionAgency(Element newElement, Element furthestBlock)
    {
        var (parent, before) = _adjusted is null
            ? ((Node)furthestBlock, null)
            : AdjustedInsertionLocation(furthestBlock, before: null);
        switch (SanitizerActionFor(newElement))
        {
            case SanitizerAction.ReplaceWithChildren:
                _adjusted!.Redirects[newElement] = new InsertionLocation(parent, before);
                return;
            case SanitizerAction.Remove:
                if (!_adjusted!.Aborted)
                {
                    MoveChildren(furthestBlock, newElement);
                }

                return;
        }

        if (IsDroppedLocation(parent, before) || parent is Document { DocumentElement: not null })
        {
            return;
        }

        MoveChildren(furthestBlock, newElement);
        if (CanInsertParserElement(newElement, parent) && !IsDroppedLocation(parent, before))
        {
            parent.InsertBefore(newElement, before);
        }
    }

    // HTML "before html" insertion mode: the html element goes into the document.
    private void InsertDocumentElement(Element html)
    {
        if (_adjusted is null)
        {
            if (CanInsertParserElement(html, _document))
            {
                _document.AppendChild(html);
            }
            return;
        }

        InsertSanitizedElement(html, _document, before: null, alreadySanitized: false);
    }

    private void InsertSanitizedComment(CommentToken token, Node? overrideParent)
    {
        if (_adjusted!.Sanitizer is { AllowsComments: false })
        {
            return;
        }

        var (parent, before) = overrideParent is null
            ? AppropriatePlaceForInserting()
            : AdjustedInsertionLocation(overrideParent, before: null);
        if (IsDroppedLocation(parent, before))
        {
            return;
        }

        parent.InsertBefore(_document.CreateComment(token.Data), before);
    }

    private void InsertSanitizedProcessingInstruction(ProcessingInstructionToken token, Node? overrideParent)
    {
        if (_adjusted!.Sanitizer is { } sanitizer && !sanitizer.AllowsProcessingInstruction(token.Target))
        {
            return;
        }

        var (parent, before) = overrideParent is null
            ? AppropriatePlaceForInserting()
            : AdjustedInsertionLocation(overrideParent, before: null);
        if (IsDroppedLocation(parent, before))
        {
            return;
        }

        parent.InsertBefore(_document.CreateProcessingInstruction(token.Target, token.Data), before);
    }
}
