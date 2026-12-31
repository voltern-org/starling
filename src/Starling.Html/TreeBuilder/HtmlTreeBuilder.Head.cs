using Starling.Dom;
using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

public sealed partial class HtmlTreeBuilder
{
    private void ParseGenericText(StartTagToken token, TokenizerState state)
    {
        InsertHtmlElement(token);
        _tokenizer.SetState(state);
        _originalMode = _mode;
        _mode = InsertionMode.Text;
    }

    // --------------------------------------------------------------- Initial

    private void HandleInitial(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken c when IsWhitespaceChar(c.CodePoint):
                return;
            case CommentToken comment:
                InsertComment(comment, overrideParent: _document);
                return;
            case ProcessingInstructionToken instruction:
                InsertProcessingInstruction(instruction, overrideParent: _document);
                return;
            case DoctypeToken doctype:
                _document.AppendChild(_document.CreateDocumentType(
                    doctype.Name ?? "", doctype.PublicId ?? "", doctype.SystemId ?? ""));
                _document.Mode = _document.IsIframeSrcdocDocument ? QuirksMode.NoQuirks : DetermineQuirksMode(doctype);
                _mode = InsertionMode.BeforeHtml;
                return;
        }

        _document.Mode = _document.IsIframeSrcdocDocument ? QuirksMode.NoQuirks : QuirksMode.Quirks;
        _mode = InsertionMode.BeforeHtml;
        HandleBeforeHtml(token);
    }

    // ------------------------------------------------------------ BeforeHtml

    private void HandleBeforeHtml(HtmlToken token)
    {
        switch (token)
        {
            case DoctypeToken: return;
            case CommentToken comment: InsertComment(comment, overrideParent: _document); return;
            case ProcessingInstructionToken instruction: InsertProcessingInstruction(instruction, overrideParent: _document); return;
            case CharacterToken c when IsWhitespaceChar(c.CodePoint): return;
            case StartTagToken { Name: "html" } start:
                {
                    var html = CreateElementForToken(start, HtmlNs);
                    InsertDocumentElement(html);
                    _openElements.Push(html);
                    _mode = InsertionMode.BeforeHead;
                    return;
                }
            case EndTagToken end when end.Name is "head" or "body" or "html" or "br":
                break;
            case EndTagToken: return;
        }

        var implicitHtml = _document.CreateElement("html");
        InsertDocumentElement(implicitHtml);
        _openElements.Push(implicitHtml);
        _mode = InsertionMode.BeforeHead;
        HandleBeforeHead(token);
    }

    // ------------------------------------------------------------ BeforeHead

    private void HandleBeforeHead(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken c when IsWhitespaceChar(c.CodePoint): return;
            case CommentToken comment: InsertComment(comment); return;
            case ProcessingInstructionToken instruction: InsertProcessingInstruction(instruction); return;
            case DoctypeToken: return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case StartTagToken { Name: "head" } start:
                _headElement = InsertHtmlElement(start);
                _mode = InsertionMode.InHead;
                return;
            case EndTagToken end when end.Name is "head" or "body" or "html" or "br":
                break;
            case EndTagToken: return;
        }

        _headElement = InsertHtmlElement(Synthetic("head"));
        _mode = InsertionMode.InHead;
        HandleInHead(token);
    }

    // --------------------------------------------------------------- InHead

    private void HandleInHead(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken c when IsWhitespaceChar(c.CodePoint):
                InsertCharacter(c.CodePoint);
                return;
            case CommentToken comment: InsertComment(comment); return;
            case ProcessingInstructionToken instruction: InsertProcessingInstruction(instruction); return;
            case DoctypeToken: return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case StartTagToken start when start.Name is "base" or "basefont" or "bgsound" or "link" or "meta":
                InsertHtmlElement(start);
                _openElements.Pop();
                return;
            case StartTagToken start when start.Name == "title":
                ParseGenericText(start, TokenizerState.Rcdata);
                return;
            case StartTagToken start when start.Name == "noscript" && _scriptingEnabled:
                ParseGenericText(start, TokenizerState.Rawtext);
                return;
            case StartTagToken start when start.Name == "noscript":
                InsertHtmlElement(start);
                _mode = InsertionMode.InHeadNoscript;
                return;
            case StartTagToken start when start.Name is "noframes" or "style":
                ParseGenericText(start, TokenizerState.Rawtext);
                return;
            case StartTagToken start when start.Name == "script":
                ParseGenericText(start, TokenizerState.ScriptData);
                return;
            case StartTagToken start when start.Name == "template":
                // Content patching replaces the template insertion mode that these steps push.
                _activeFormatting.AddMarker();
                _framesetOk = false;
                _mode = InsertionMode.InTemplate;
                _templateInsertionModes.Push(InsertionMode.InTemplate);
                if (_adjusted is not null)
                {
                    InsertTemplateAtAdjustedLocation(start);
                }
                else if (!TryInsertDeclarativeShadowRoot(start) && !TryStartContentPatch(start))
                {
                    InsertHtmlElement(start);
                }

                return;
            case EndTagToken { Name: "template" }:
                HandleTemplateEndTag();
                return;
            case EndTagToken { Name: "head" }:
                _openElements.Pop();
                _mode = InsertionMode.AfterHead;
                return;
            case EndTagToken end when end.Name is "body" or "html" or "br":
                break;
            case StartTagToken { Name: "head" }: return;
            case EndTagToken: return;
        }

        _openElements.Pop();
        _mode = InsertionMode.AfterHead;
        HandleAfterHead(token);
    }

    // ----------------------------------------------------- InHeadNoscript

    private void HandleInHeadNoscript(HtmlToken token)
    {
        switch (token)
        {
            case DoctypeToken: return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case EndTagToken { Name: "noscript" }:
                _openElements.Pop();
                _mode = InsertionMode.InHead;
                return;
            case CharacterToken c when IsWhitespaceChar(c.CodePoint): HandleInHead(token); return;
            case CommentToken: HandleInHead(token); return;
            case ProcessingInstructionToken: HandleInHead(token); return;
            case StartTagToken start when start.Name is "basefont" or "bgsound" or "link"
                                                       or "meta" or "noframes" or "style":
                HandleInHead(token);
                return;
            case EndTagToken { Name: "br" }:
                break;
            case StartTagToken { Name: "head" or "noscript" }: return;
        }

        // Anything else: parse error, pop the noscript, reprocess in InHead.
        _openElements.Pop();
        _mode = InsertionMode.InHead;
        HandleInHead(token);
    }

    // -------------------------------------------------------------- AfterHead

    private void HandleAfterHead(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken c when IsWhitespaceChar(c.CodePoint):
                InsertCharacter(c.CodePoint);
                return;
            case CommentToken comment: InsertComment(comment); return;
            case ProcessingInstructionToken instruction: InsertProcessingInstruction(instruction); return;
            case DoctypeToken: return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case StartTagToken { Name: "body" } start when TryResumeExistingBody():
                MergeAttributesInto(_openElements.Current, start);
                return;
            case StartTagToken { Name: "body" } start:
                InsertHtmlElement(start);
                _framesetOk = false;
                _mode = InsertionMode.InBody;
                return;
            case StartTagToken { Name: "frameset" } start:
                InsertHtmlElement(start);
                _mode = InsertionMode.InFrameset;
                return;
            case StartTagToken start when start.Name is "base" or "basefont" or "bgsound"
                                                       or "link" or "meta" or "noframes"
                                                       or "script" or "style" or "template"
                                                       or "title":
                if (_headElement is not null)
                {
                    _openElements.Push(_headElement);
                }

                HandleInHead(token);
                if (_headElement is not null)
                {
                    _openElements.Remove(_headElement);
                }

                return;
            case EndTagToken { Name: "template" }:
                HandleInHead(token);
                return;
            case EndTagToken end when end.Name is "body" or "html" or "br":
                break;
            case StartTagToken { Name: "head" }: return;
            case EndTagToken: return;
        }

        if (!TryResumeExistingBody())
        {
            InsertHtmlElement(Synthetic("body"));
            _framesetOk = true;
            _mode = InsertionMode.InBody;
        }

        HandleInBody(token);
    }

    /// <summary>A parser resumed after a head script continues in the body
    /// the page parser already created, before its first child, instead of
    /// creating a second body.</summary>
    private bool TryResumeExistingBody()
    {
        if (_resumeAnchors is null || _document.Body is not { } body)
        {
            return false;
        }

        _openElements.Push(body);
        _framesetOk = false;
        _mode = InsertionMode.InBody;
        return true;
    }

    /// <summary>
    /// §13.2.6.4.4 "in head", a template start tag, steps 6 and 7: a template
    /// with a valid <c>shadowrootmode</c> attaches a shadow root to the
    /// adjusted current node and parses its contents into that root. The
    /// template element itself goes only on the stack of open elements.
    /// Returns false when the ordinary template steps apply.
    /// </summary>
    private bool TryInsertDeclarativeShadowRoot(StartTagToken start)
    {
        if (!_document.AllowDeclarativeShadowRoots
            || ShadowRootModeOf(start) is not { } mode
            || AdjustedCurrentNode is not { } host
            || ReferenceEquals(host, _openElements[0]))
        {
            return false;
        }

        var template = (HtmlTemplateElement)CreateElementForToken(start, HtmlNs);
        ShadowRoot? shadow = null;
        if (host.ShadowRoot is null)
        {
            try
            {
                shadow = host.AttachDeclarativeShadow(new ShadowRootInit
                {
                    Mode = mode,
                    DelegatesFocus = HasAttribute(start, "shadowrootdelegatesfocus"),
                    SlotAssignment = SlotAssignmentOf(AttributeValue(start, "shadowrootslotassignment")),
                    Clonable = HasAttribute(start, "shadowrootclonable"),
                    Serializable = HasAttribute(start, "shadowrootserializable"),
                    RegistryMode = HasAttribute(start, "shadowrootcustomelementregistry")
                        ? CustomElementRegistryMode.KeepNull : CustomElementRegistryMode.Global,
                });
            }
            catch (DomException)
            {
                // Step 7.f.2: report the exception, then insert the template
                // as an ordinary element.
            }
        }

        if (shadow is null)
        {
            InsertElementAtAppropriatePlace(template);
        }
        else
        {
            template.UseAsTemplateContents(shadow);
        }

        _openElements.Push(template);
        return true;
    }

    private static ShadowRootMode? ShadowRootModeOf(StartTagToken start)
    {
        foreach (var attribute in start.Attributes)
        {
            if (attribute.Name == "shadowrootmode")
            {
                return ShadowRootModeOf(attribute.Value);
            }
        }

        return null;
    }

    private static ShadowRootMode? ShadowRootModeOf(string? value)
    {
        if ("open".Equals(value, StringComparison.OrdinalIgnoreCase))
        {
            return ShadowRootMode.Open;
        }

        return "closed".Equals(value, StringComparison.OrdinalIgnoreCase) ? ShadowRootMode.Closed : null;
    }

    private static bool HasAttribute(StartTagToken start, string name) => AttributeValue(start, name) is not null;

    private static string? AttributeValue(StartTagToken start, string name)
    {
        foreach (var attribute in start.Attributes)
        {
            if (attribute.Name == name)
            {
                return attribute.Value;
            }
        }

        return null;
    }

    // The shadowrootslotassignment attribute: only its Manual state changes the default.
    private static SlotAssignmentMode SlotAssignmentOf(string? value) =>
        "manual".Equals(value, StringComparison.OrdinalIgnoreCase) ? SlotAssignmentMode.Manual : SlotAssignmentMode.Named;

    /// <summary>§13.2.6.4.4 — the "in head" / "in template" &lt;/template&gt;
    /// end-tag steps, shared by every mode that delegates template closing.</summary>
    private void HandleTemplateEndTag()
    {
        if (!_openElements.ContainsNamed("template"))
        {
            return; // parse error: ignore.
        }

        GenerateImpliedEndTagsThoroughly();
        FinishContentPatch();
        _openElements.PopUntilNamed("template");
        _activeFormatting.ClearToLastMarker();
        if (_templateInsertionModes.Count > 0)
        {
            _templateInsertionModes.Pop();
        }

        ResetInsertionModeAppropriately();
    }
}
