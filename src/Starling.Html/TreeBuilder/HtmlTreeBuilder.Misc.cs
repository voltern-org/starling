using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

public sealed partial class HtmlTreeBuilder
{
    // ------------------------------------------------------------- InTemplate

    private void HandleInTemplate(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken:
            case CommentToken:
            case ProcessingInstructionToken:
            case DoctypeToken:
                HandleInBody(token);
                return;
            case StartTagToken start when start.Name is "base" or "basefont" or "bgsound"
                or "link" or "meta" or "noframes" or "script" or "style" or "template" or "title":
            case EndTagToken { Name: "template" }:
                HandleInHead(token);
                return;
            case StartTagToken start when start.Name is "caption" or "colgroup" or "tbody"
                or "tfoot" or "thead":
                SwitchTemplateMode(InsertionMode.InTable);
                HandleToken(token);
                return;
            case StartTagToken { Name: "col" }:
                SwitchTemplateMode(InsertionMode.InColumnGroup);
                HandleToken(token);
                return;
            case StartTagToken { Name: "tr" }:
                SwitchTemplateMode(InsertionMode.InTableBody);
                HandleToken(token);
                return;
            case StartTagToken start when start.Name is "td" or "th":
                SwitchTemplateMode(InsertionMode.InRow);
                HandleToken(token);
                return;
            case StartTagToken:
                SwitchTemplateMode(InsertionMode.InBody);
                HandleToken(token);
                return;
            case EndTagToken:
                return; // parse error, ignore.
            case EndOfFileToken:
                if (!_openElements.ContainsNamed("template"))
                {
                    return; // stop parsing.
                }

                FinishContentPatch();
                _openElements.PopUntilNamed("template");
                _activeFormatting.ClearToLastMarker();
                if (_templateInsertionModes.Count > 0)
                {
                    _templateInsertionModes.Pop();
                }

                ResetInsertionModeAppropriately();
                HandleToken(token);
                return;
        }
    }

    private void SwitchTemplateMode(InsertionMode mode)
    {
        if (_templateInsertionModes.Count > 0)
        {
            _templateInsertionModes.Pop();
        }

        _templateInsertionModes.Push(mode);
        _mode = mode;
    }

    // ------------------------------------------------------------- InFrameset

    private void HandleInFrameset(HtmlToken token)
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
            case StartTagToken { Name: "frameset" } start:
                InsertHtmlElement(start);
                return;
            case EndTagToken { Name: "frameset" }:
                if (_openElements.Current is { Namespace: HtmlNs, LocalName: "html" })
                {
                    return;
                }

                _openElements.Pop();
                if (_fragmentContext is null && _openElements.Current is not { Namespace: HtmlNs, LocalName: "frameset" })
                {
                    _mode = InsertionMode.AfterFrameset;
                }

                return;
            case StartTagToken { Name: "frame" } start:
                InsertHtmlElement(start);
                _openElements.Pop();
                return;
            case StartTagToken { Name: "noframes" }:
                HandleInHead(token);
                return;
            case EndOfFileToken:
                return; // stop parsing.
        }
        // Anything else: parse error, ignore.
    }

    private void HandleAfterFrameset(HtmlToken token)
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
            case EndTagToken { Name: "html" }:
                _mode = InsertionMode.AfterAfterFrameset;
                return;
            case StartTagToken { Name: "noframes" }:
                HandleInHead(token);
                return;
            case EndOfFileToken:
                return;
        }
        // Anything else: parse error, ignore.
    }

    // ------------------------------------------------------------- AfterBody

    private void HandleAfterBody(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken c when IsWhitespaceChar(c.CodePoint):
                HandleInBody(token);
                return;
            case CommentToken comment:
                InsertComment(comment, overrideParent: _openElements[0]);
                return;
            case ProcessingInstructionToken instruction:
                InsertProcessingInstruction(instruction, overrideParent: _openElements[0]);
                return;
            case DoctypeToken: return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case EndTagToken { Name: "html" }:
                if (_fragmentContext is not null)
                {
                    return;
                }

                _mode = InsertionMode.AfterAfterBody;
                return;
            case EndOfFileToken:
                return;
        }
        _mode = InsertionMode.InBody;
        HandleInBody(token);
    }

    private void HandleAfterAfterBody(HtmlToken token)
    {
        switch (token)
        {
            case CommentToken comment: InsertComment(comment, overrideParent: _document); return;
            case ProcessingInstructionToken instruction: InsertProcessingInstruction(instruction, overrideParent: _document); return;
            case DoctypeToken: HandleInBody(token); return;
            case CharacterToken c when IsWhitespaceChar(c.CodePoint): HandleInBody(token); return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case EndOfFileToken: return;
        }
        _mode = InsertionMode.InBody;
        HandleInBody(token);
    }

    private void HandleAfterAfterFrameset(HtmlToken token)
    {
        switch (token)
        {
            case CommentToken comment: InsertComment(comment, overrideParent: _document); return;
            case ProcessingInstructionToken instruction: InsertProcessingInstruction(instruction, overrideParent: _document); return;
            case DoctypeToken: HandleInBody(token); return;
            case CharacterToken c when IsWhitespaceChar(c.CodePoint): HandleInBody(token); return;
            case StartTagToken { Name: "html" }: HandleInBody(token); return;
            case EndOfFileToken: return;
            case StartTagToken { Name: "noframes" }: HandleInHead(token); return;
        }
        // Anything else: parse error, ignore.
    }
}
