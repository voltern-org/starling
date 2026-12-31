// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

/// <summary>CSS Text 4 §2.1 character conversion and DOM offset tracking.</summary>
public static class TextTransforms
{
    internal static ReadOnlySpan<char> PrimaryLanguage(Element? element)
    {
        var language = element is null ? string.Empty : HtmlLanguage.Resolve(element);
        var separator = language.IndexOf('-');
        return separator < 0 ? language.AsSpan() : language.AsSpan(0, separator);
    }

    internal static TransformMode Mode(ComputedStyle? style)
    {
        var value = style?.Get(PropertyId.TextTransform);
        if (value is CssValueList list)
        {
            var mode = TransformMode.None;
            foreach (var keyword in list.Values)
            {
                if (keyword is CssKeyword part)
                {
                    mode |= CharacterTransform.Keyword(part.Name);
                }
            }
            return mode;
        }
        return value is CssKeyword { Name: not "none" } key ? CharacterTransform.Keyword(key.Name) : TransformMode.None;
    }

    internal static string ApplyToRun(string text, ComputedStyle? style, TextBox run, bool keepLength,
        List<int>? sourceIndex = null, int sourceOffset = 0)
    {
        var mode = Mode(style);
        if (!keepLength && text.AsSpan().ContainsAny('\n', '\r') &&
            WhiteSpaceMode.Resolve(style) is { CollapseSpaces: true, PreserveNewlines: false, DiscardSpaces: false })
        {
            mode |= TransformMode.SegmentBreaks | run.TransformContext;
        }
        if ((mode & TransformMode.FullWidth) != 0 && WhiteSpaceMode.Resolve(style) is { CollapseSpaces: true } spaces)
        {
            mode |= TransformMode.CollapseSpaces;
            if (spaces.PreserveNewlines)
            {
                mode |= TransformMode.PreserveBreaks;
            }
        }
        if ((mode & TransformMode.Case) != 0)
        {
            var element = run.TextNode?.ParentElement;
            for (var box = run.Parent; element is null && box is not null; box = box.Parent)
            {
                element = box.Element;
            }
            mode |= CharacterTransform.Language(element) | run.TransformContext;
            if (sourceOffset > 0 && sourceOffset <= run.Text.Length)
            {
                mode &= ~(TransformMode.InsideWord | TransformMode.CasedBefore);
                mode |= CharacterTransform.Context(run.Text.AsSpan(0, sourceOffset), before: true);
            }
            if (sourceOffset + text.Length < run.Text.Length)
            {
                mode &= ~TransformMode.CasedAfter;
                mode |= CharacterTransform.Context(run.Text.AsSpan(sourceOffset + text.Length), before: false);
            }
        }
        if ((mode & TransformMode.MathAuto) != 0 && run.Text.Length != 1)
        {
            mode &= ~TransformMode.MathAuto;
        }
        return CharacterTransform.Apply(text, mode | (keepLength ? TransformMode.FixedLength : TransformMode.Normalize), sourceIndex);
    }

    /// <summary>Converts text and optionally records the original UTF-16 offset of each output code unit.</summary>
    public static string Apply(string text, ComputedStyle? style, List<int>? sourceIndex = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        return CharacterTransform.Apply(text, Mode(style) | TransformMode.Normalize, sourceIndex);
    }

    /// <summary>Preserves the number of UTF-16 code units for editable text.</summary>
    public static string ApplyKeepingLength(string text, ComputedStyle? style)
    {
        ArgumentNullException.ThrowIfNull(text);
        return CharacterTransform.Apply(text, Mode(style) | TransformMode.FixedLength);
    }
}
