// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.Tokenizer;

/// <summary>
/// The processing instruction states of WHATWG HTML §13.2.5.72 to §13.2.5.76.
/// The temporary buffer holds the target until the target ends.
/// </summary>
public sealed partial class HtmlTokenizer
{
    private void DispatchProcessingInstructionState(TokenizerState state, int c)
    {
        switch (state)
        {
            case TokenizerState.ProcessingInstructionOpen: StepProcessingInstructionOpen(c); break;
            case TokenizerState.ProcessingInstructionTarget: StepProcessingInstructionTarget(c); break;
            case TokenizerState.AfterProcessingInstructionTarget: StepAfterProcessingInstructionTarget(c); break;
            case TokenizerState.ProcessingInstructionData: StepProcessingInstructionData(c); break;
            case TokenizerState.ProcessingInstructionQuestionable: StepProcessingInstructionQuestionable(c); break;
            default:
                throw new InvalidOperationException(
                    $"DispatchProcessingInstructionState invoked for unrelated state '{state}'.");
        }
    }

    // 13.2.5.72 Processing instruction open state
    private void StepProcessingInstructionOpen(int c)
    {
        if (IsAsciiAlpha(c) || c == '_')
        {
            Reconsume(c, TokenizerState.ProcessingInstructionTarget);
            return;
        }

        _errors.Report(HtmlParseError.InvalidFirstCharacterOfProcessingInstructionTarget, _line, _column);
        ConvertTemporaryBufferToComment();
        Reconsume(c, TokenizerState.BogusComment);
    }

    // 13.2.5.73 Processing instruction target state
    private void StepProcessingInstructionTarget(int c)
    {
        if (IsAsciiAlphanumeric(c) || c is '-' or '_')
        {
            _tempBuffer.Append((char)c);
            return;
        }

        if (!IsAsciiWhitespace(c) && c is not ('?' or '>'))
        {
            _errors.Report(HtmlParseError.InvalidProcessingInstructionTarget, _line, _column);
            ConvertTemporaryBufferToComment();
            Reconsume(c, TokenizerState.BogusComment);
            return;
        }

        var target = _tempBuffer.ToString();
        if (target.Equals("xml", StringComparison.OrdinalIgnoreCase)
            || target.Equals("xml-stylesheet", StringComparison.OrdinalIgnoreCase))
        {
            _errors.Report(HtmlParseError.DisallowedProcessingInstructionTarget, _line, _column);
            ConvertTemporaryBufferToComment();
            Reconsume(c, TokenizerState.BogusComment);
            return;
        }

        _tempBuffer.Clear();
        _processingInstructionTarget = target;
        _processingInstructionData.Clear();
        Reconsume(c, TokenizerState.AfterProcessingInstructionTarget);
    }

    // 13.2.5.74 After processing instruction target state
    private void StepAfterProcessingInstructionTarget(int c)
    {
        if (!IsAsciiWhitespace(c))
        {
            Reconsume(c, TokenizerState.ProcessingInstructionData);
        }
    }

    // 13.2.5.75 Processing instruction data state
    private void StepProcessingInstructionData(int c)
    {
        switch (c)
        {
            case '?':
                _state = TokenizerState.ProcessingInstructionQuestionable;
                return;
            case '>':
                EmitProcessingInstruction();
                return;
        }

        _processingInstructionData.Append((char)c);
    }

    // 13.2.5.76 Processing instruction questionable state
    private void StepProcessingInstructionQuestionable(int c)
    {
        if (c == '>')
        {
            EmitProcessingInstruction();
            return;
        }

        _processingInstructionData.Append('?');
        Reconsume(c, TokenizerState.ProcessingInstructionData);
    }

    private void EmitProcessingInstruction()
    {
        _state = TokenizerState.Data;
        var data = Dom.HtmlDocumentMembers.NormalizePlainText(_processingInstructionData.ToString());
        _emitted.Enqueue(new ProcessingInstructionToken(_processingInstructionTarget, data));
        _processingInstructionData.Clear();
    }

    // HTML §13.2.5 "convert the temporary buffer to a comment".
    private void ConvertTemporaryBufferToComment()
    {
        _commentData.Clear();
        _commentData.Append('?').Append(_tempBuffer);
        _tempBuffer.Clear();
    }
}
